using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using StrmAssistant.Options;
using StrmAssistant.Properties;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Common.LanguageUtility;

namespace StrmAssistant.ScheduledTask
{
    public class RefreshPersonTask : IScheduledTask
    {
        private const int MainCastPerItemLimit = 10;
        private const int MainCastMinimumAppearances = 2;

        private ILogger _logger => Plugin.Instance?.Logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;

        private static readonly HashSet<string> ProviderIdCheckKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tmdb", "imdb", "tvdb" };

        public RefreshPersonTask(ILibraryManager libraryManager, IProviderManager providerManager,
            IFileSystem fileSystem)
        {
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger?.Info("RefreshPerson - Scheduled Task Execute");
            await Task.Yield();
            progress.Report(0);

            var options = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions;
            var refreshPersonMode = options.GetEffectiveRefreshPersonMode();
            var isFullRefresh = refreshPersonMode == RefreshPersonModeOption.Manual;
            var refreshScope = options.RefreshPersonScope;
            var skipLockedPeople = options.RefreshPersonSkipLockedPeople;
            var skipMissingTmdbId = options.RefreshPersonSkipMissingTmdbId;
            var skipRecentlyRefreshed = options.RefreshPersonSkipRecentlyRefreshed;
            var recentRefreshDays = Math.Max(1, options.RefreshPersonRecentRefreshDays);
            var maxConcurrentCount = Math.Max(1, Math.Min(4, options.RefreshPersonMaxConcurrentCount));
            var requestIntervalMs = Math.Max(0, Math.Min(10000, options.RefreshPersonRequestIntervalMs));
            var requireChineseLanguage = options.RefreshPersonRequireChineseLanguage;
            var enhancedMode = options.RefreshPersonEnhancedMode;

            _logger?.Info("Refresh Person Mode: " + refreshPersonMode);
            _logger?.Info("Refresh Person Scope: " + refreshScope);
            _logger?.Info("Refresh Person Max Concurrent Count: " + maxConcurrentCount);
            _logger?.Info("Refresh Person Request Interval (ms): " + requestIntervalMs);
            _logger?.Info("Refresh Person Skip Locked People: " + skipLockedPeople);
            _logger?.Info("Refresh Person Skip Missing TMDB Id: " + skipMissingTmdbId);
            _logger?.Info("Refresh Person Skip Recently Refreshed: " + skipRecentlyRefreshed + " (" +
                          recentRefreshDays + " days)");
            _logger?.Info("Refresh Person Require Chinese Server Language: " + requireChineseLanguage);
            _logger?.Info("Refresh Person Enhanced Mode: " + enhancedMode);

            if (refreshPersonMode == RefreshPersonModeOption.Off)
            {
                progress.Report(100.0);
                _logger?.Info("RefreshPerson - Scheduled Task Disabled");
                return;
            }

            var serverPreferredMetadataLanguage = Plugin.MetadataApi.GetServerPreferredMetadataLanguage();
            _logger?.Info("Server Preferred Metadata Language: " + serverPreferredMetadataLanguage);
            var isServerPreferZh = IsChineseLanguageCode(serverPreferredMetadataLanguage);

            if (requireChineseLanguage && !isServerPreferZh)
            {
                if (refreshPersonMode == RefreshPersonModeOption.Auto)
                {
                    progress.Report(100.0);
                    _ = Plugin.NotificationApi.SendMessageToAdmins(
                        $"[{Resources.PluginOptions_EditorTitle_Strm_Assistant}] {Resources.ServerPreferredMetadataLanguageIsNotZh}",
                        10000);
                    _logger?.Warn("Server Preferred Metadata Language is not set to Chinese.");
                    _logger?.Warn("RefreshPerson - Scheduled Task Aborted");
                    return;
                }

                _logger?.Warn(
                    "Server Preferred Metadata Language is not set to Chinese. Manual mode continues.");
            }

            var cutoff = DateTimeOffset.UtcNow.AddDays(-recentRefreshDays);
            var requestRateLimiter = new RequestRateLimiter(requestIntervalMs);
            var metadataCache = enhancedMode
                ? new ConcurrentDictionary<string, Lazy<Task<MetadataResult<Person>>>>(
                    StringComparer.Ordinal)
                : null;
            var mainCastLookup = refreshScope == RefreshPersonScopeOption.MainCast
                ? BuildMainCastLookup(cancellationToken)
                : null;

            var personItems = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { nameof(Person) }
                }, cancellationToken)
                .Cast<Person>()
                .ToList();
            _logger?.Info("RefreshPerson - Number of Persons Before: " + personItems.Count);

            // Enhanced mode merges rows per TMDB id instead of deleting them: a duplicate row can
            // be linked to episodes from a different season, so deleting it loses that credit.
            // The legacy mode keeps the old delete-duplicates behaviour untouched.
            var duplicatePersonItems = new List<Person>();

            if (!enhancedMode)
            {
                duplicatePersonItems = FindDuplicatePersons(personItems);
            }

            if (duplicatePersonItems.Count > 0)
            {
                foreach (var dupItem in duplicatePersonItems)
                {
                    _logger?.Info($"RefreshPerson - Duplicate Person: {dupItem.Name}");
                    foreach (var relatedItem in GetRelatedItems(dupItem))
                    {
                        _logger?.Info(
                            $"RefreshPerson - Deleting duplicate person {dupItem.Name} related to {relatedItem.Path}");
                    }
                }

                try
                {
                    _libraryManager.DeleteItems(duplicatePersonItems.Select(i => i.InternalId).ToArray());
                }
                catch (Exception e)
                {
                    _logger?.Error("RefreshPerson - Failed to delete duplicate persons: " + e.Message);
                }
            }
            _logger?.Info("RefreshPerson - Number of Duplicate Persons Deleted: " + duplicatePersonItems.Count);

            var deletedIds = new HashSet<long>(duplicatePersonItems.Select(i => i.InternalId));
            var candidates = personItems
                .Where(item => !deletedIds.Contains(item.InternalId))
                .ToList();

            double total = candidates.Count;
            var current = 0;
            var processedCount = 0;
            var succeededCount = 0;
            var skippedCount = 0;
            var failedCount = 0;
            var cancelledCount = 0;
            var failedNoIdCount = 0;
            var failedRequestCount = 0;
            var failedNoChineseDataCount = 0;
            var skippedLockedCount = 0;
            var skippedNoTmdbIdCount = 0;
            var skippedRecentCount = 0;
            var skippedScopeCount = 0;
            var skippedLockedFieldCount = 0;

            void ReportProgress()
            {
                var currentCount = Interlocked.Increment(ref current);
                if (total > 0)
                {
                    progress.Report(Math.Min(100.0, currentCount / total * 100));
                }
            }

            IsRunning = true;

            using var concurrencySemaphore = new SemaphoreSlim(maxConcurrentCount, maxConcurrentCount);
            var tasks = new List<Task>();

            try
            {
                foreach (var personItem in candidates)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        _logger?.Info("RefreshPerson - Scheduled Task Cancelled");
                        break;
                    }

                    var taskItem = personItem;
                    string skipReason;
                    bool metadataRefreshSkip;
                    bool imageRefreshSkip;

                    if (skipLockedPeople && taskItem.IsLocked)
                    {
                        skipReason = "Locked";
                        metadataRefreshSkip = true;
                        imageRefreshSkip = true;
                    }
                    else if (skipMissingTmdbId && !taskItem.HasProviderId(MetadataProviders.Tmdb))
                    {
                        skipReason = "NoTmdbId";
                        metadataRefreshSkip = true;
                        imageRefreshSkip = true;
                    }
                    else if (refreshScope == RefreshPersonScopeOption.MissingChineseName &&
                             IsChinese(taskItem.Name))
                    {
                        skipReason = "Scope";
                        metadataRefreshSkip = true;
                        imageRefreshSkip = true;
                    }
                    else if (refreshScope == RefreshPersonScopeOption.MainCast &&
                             !mainCastLookup.IsMainCast(taskItem))
                    {
                        skipReason = "Scope";
                        metadataRefreshSkip = true;
                        imageRefreshSkip = true;
                    }
                    else
                    {
                        skipReason = null;

                        if (refreshScope == RefreshPersonScopeOption.FollowRefreshMode)
                        {
                            metadataRefreshSkip = BothMetadataFieldsLocked(taskItem) ||
                                                  (!isFullRefresh && skipRecentlyRefreshed &&
                                                   IsChinese(taskItem.Name) && IsChinese(taskItem.Overview) &&
                                                   taskItem.DateLastSaved >= cutoff);
                        }
                        else
                        {
                            metadataRefreshSkip = BothMetadataFieldsLocked(taskItem);

                            if (refreshScope == RefreshPersonScopeOption.MissingChineseName &&
                                taskItem.IsFieldLocked(MetadataFields.Name))
                            {
                                metadataRefreshSkip = true;
                            }

                            if (skipRecentlyRefreshed && !isFullRefresh &&
                                GetLastTouched(taskItem) >= cutoff)
                            {
                                skipReason = "RecentlyRefreshed";
                                metadataRefreshSkip = true;
                                imageRefreshSkip = true;
                            }
                        }

                        imageRefreshSkip = skipReason != null ||
                                           taskItem.HasImage(ImageType.Primary) ||
                                           (!isFullRefresh && skipRecentlyRefreshed &&
                                            taskItem.DateLastRefreshed >= cutoff);

                        if (skipReason == null && metadataRefreshSkip && imageRefreshSkip)
                        {
                            skipReason = "LockedField";
                        }
                    }

                    if (skipReason != null)
                    {
                        Interlocked.Increment(ref skippedCount);
                        switch (skipReason)
                        {
                            case "Locked":
                                Interlocked.Increment(ref skippedLockedCount);
                                break;
                            case "NoTmdbId":
                                Interlocked.Increment(ref skippedNoTmdbIdCount);
                                break;
                            case "RecentlyRefreshed":
                                Interlocked.Increment(ref skippedRecentCount);
                                break;
                            case "Scope":
                                Interlocked.Increment(ref skippedScopeCount);
                                break;
                            case "LockedField":
                                Interlocked.Increment(ref skippedLockedFieldCount);
                                break;
                        }

                        ReportProgress();
                        _logger?.Debug("RefreshPerson - Skipped (" + skipReason + "): " + taskItem.Name);
                        continue;
                    }

                    try
                    {
                        await concurrencySemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger?.Info("RefreshPerson - Scheduled Task Cancelled");
                        break;
                    }

                    var task = Task.Run(async () =>
                    {
                        var didWork = false;
                        var wasCancelled = false;
                        var failureReason = RefreshFailureReason.None;

                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var hasTmdbId = taskItem.HasProviderId(MetadataProviders.Tmdb);

                            if (enhancedMode)
                            {
                                var tmdbId = taskItem.ProviderIds != null &&
                                             taskItem.ProviderIds.TryGetValue("Tmdb", out var providerTmdb)
                                    ? providerTmdb
                                    : null;
                                var groupKey = PersonRefreshRules.GroupKey(tmdbId, taskItem.InternalId);

                                if (!metadataRefreshSkip)
                                {
                                    MetadataResult<Person> result = null;

                                    try
                                    {
                                        // One TMDB request per actor: every Person row with the same
                                        // TMDB id shares the same Lazy<Task<>>.
                                        var lazy = metadataCache.GetOrAdd(groupKey, _ =>
                                            new Lazy<Task<MetadataResult<Person>>>(() =>
                                                FetchPersonMetadataAsync(taskItem,
                                                    serverPreferredMetadataLanguage, requestRateLimiter,
                                                    cancellationToken),
                                                LazyThreadSafetyMode.ExecutionAndPublication));
                                        result = await lazy.Value.ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception e)
                                    {
                                        failureReason = RefreshFailureReason.RequestFailed;
                                        _logger?.ErrorException(
                                            "RefreshPerson - Request Failed: " + taskItem.Name, e);
                                    }

                                    if (failureReason == RefreshFailureReason.None)
                                    {
                                        if (result?.Item != null)
                                        {
                                            var applied = ApplyEnhancedPersonMetadata(taskItem, result.Item);

                                            if (applied.NoChineseData)
                                            {
                                                failureReason = RefreshFailureReason.NoChineseData;
                                                _logger?.Debug(
                                                    "RefreshPerson - No Chinese Data: " + taskItem.Name);
                                            }
                                            else if (applied.Applied)
                                            {
                                                SaveRefreshedItem(taskItem);
                                                didWork = true;
                                            }
                                        }
                                        else
                                        {
                                            failureReason = hasTmdbId
                                                ? RefreshFailureReason.RequestFailed
                                                : RefreshFailureReason.NoId;
                                        }
                                    }
                                }

                                // Only fetch an avatar when the person has none; unlike the legacy
                                // path this never runs a full RefreshMetadata over the overview.
                                if (!imageRefreshSkip &&
                                    await EnsurePersonAvatarAsync(taskItem, cancellationToken)
                                        .ConfigureAwait(false))
                                {
                                    didWork = true;
                                }
                            }
                            else
                            {
                                var refreshOptions = Plugin.MetadataApi.GetMetadataFullRefreshOptions();

                                if (!metadataRefreshSkip)
                                {
                                    MetadataResult<Person> result = null;

                                    try
                                    {
                                        await requestRateLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                                        result = await Plugin.MetadataApi
                                            .GetPersonMetadataFromMovieDb(taskItem,
                                                serverPreferredMetadataLanguage,
                                                refreshOptions.DirectoryService, cancellationToken)
                                            .ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception e)
                                    {
                                        failureReason = RefreshFailureReason.RequestFailed;
                                        _logger?.ErrorException("RefreshPerson - Request Failed: " + taskItem.Name, e);
                                    }

                                    if (failureReason == RefreshFailureReason.None)
                                    {
                                        if (result?.Item != null)
                                        {
                                            var newName = result.Item.Name;
                                            var newOverview = result.Item.Overview;
                                            var hasChineseName = IsChinese(newName);
                                            var hasChineseOverview = IsChinese(newOverview);

                                            if (!hasChineseName && !hasChineseOverview)
                                            {
                                                failureReason = RefreshFailureReason.NoChineseData;
                                                _logger?.Debug("RefreshPerson - No Chinese Data: " + taskItem.Name);
                                            }
                                            else
                                            {
                                                var metadataApplied = false;

                                                if (CanWriteField(taskItem, MetadataFields.Name, newName))
                                                {
                                                    taskItem.Name =
                                                        Plugin.MetadataApi.ProcessPersonInfo(newName, true);
                                                    metadataApplied = true;
                                                }

                                                if (CanWriteField(taskItem, MetadataFields.Overview, newOverview))
                                                {
                                                    taskItem.Overview =
                                                        Plugin.MetadataApi.ProcessPersonInfo(newOverview, false);
                                                    metadataApplied = true;
                                                }

                                                if (metadataApplied)
                                                {
                                                    SaveRefreshedItem(taskItem);
                                                    didWork = true;
                                                }
                                            }
                                        }
                                        else
                                        {
                                            failureReason = hasTmdbId
                                                ? RefreshFailureReason.RequestFailed
                                                : RefreshFailureReason.NoId;
                                        }
                                    }
                                }

                                if (!imageRefreshSkip)
                                {
                                    await requestRateLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                                    await taskItem.RefreshMetadata(refreshOptions, cancellationToken)
                                        .ConfigureAwait(false);
                                    didWork = true;
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                            {
                                wasCancelled = true;
                                _logger?.Info("RefreshPerson - Scheduled Task Cancelled");
                            }
                            else
                            {
                                failureReason = RefreshFailureReason.RequestFailed;
                                _logger?.Warn("RefreshPerson - Item timed out: " + taskItem.Name);
                            }
                        }
                        catch (Exception e)
                        {
                            failureReason = RefreshFailureReason.RequestFailed;
                            _logger?.ErrorException("RefreshPerson - Item Failed: " + taskItem.Name, e);
                        }
                        finally
                        {
                            Interlocked.Increment(ref processedCount);

                            if (didWork)
                            {
                                Interlocked.Increment(ref succeededCount);
                            }
                            else if (wasCancelled)
                            {
                                Interlocked.Increment(ref cancelledCount);
                            }
                            else
                            {
                                Interlocked.Increment(ref failedCount);

                                switch (failureReason)
                                {
                                    case RefreshFailureReason.NoId:
                                        Interlocked.Increment(ref failedNoIdCount);
                                        _logger?.Info("RefreshPerson - Item Failed (No TMDB Id): " +
                                                      taskItem.Name);
                                        break;
                                    case RefreshFailureReason.RequestFailed:
                                        Interlocked.Increment(ref failedRequestCount);
                                        _logger?.Info("RefreshPerson - Item Failed (Request Failed): " +
                                                      taskItem.Name);
                                        break;
                                    case RefreshFailureReason.NoChineseData:
                                        Interlocked.Increment(ref failedNoChineseDataCount);
                                        _logger?.Info("RefreshPerson - Item Failed (No Chinese Data): " +
                                                      taskItem.Name);
                                        break;
                                }
                            }

                            concurrencySemaphore.Release();
                            ReportProgress();
                            _logger?.Info("RefreshPerson - Task " + Volatile.Read(ref current) + "/" + total +
                                          " - " + taskItem.Name);
                        }
                    });

                    tasks.Add(task);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                IsRunning = false;
            }

            progress.Report(100.0);
            _logger?.Info(
                "RefreshPerson - Statistics: " +
                $"Total={total}, Processed={processedCount}, Succeeded={succeededCount}, " +
                $"Skipped={skippedCount}, Failed={failedCount}, Cancelled={cancelledCount}");
            _logger?.Info(
                "RefreshPerson - Failure Reasons: " +
                $"NoId={failedNoIdCount}, RequestFailed={failedRequestCount}, " +
                $"NoChineseData={failedNoChineseDataCount}");
            _logger?.Info(
                "RefreshPerson - Skip Details: " +
                $"Locked={skippedLockedCount}, NoTmdbId={skippedNoTmdbIdCount}, " +
                $"RecentlyRefreshed={skippedRecentCount}, Scope={skippedScopeCount}, " +
                $"LockedField={skippedLockedFieldCount}");
            _logger?.Info("RefreshPerson - Outcome: " +
                          ScheduledTaskFailurePolicy.Summary(succeededCount, failedCount, skippedCount));

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("RefreshPerson", succeededCount, failedCount,
                    skippedCount);
            }

            _logger?.Info("RefreshPerson - Scheduled Task Complete");
        }

        private async Task<MetadataResult<Person>> FetchPersonMetadataAsync(Person person, string language,
            RequestRateLimiter rateLimiter, CancellationToken cancellationToken)
        {
            await rateLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);

            var refreshOptions = Plugin.MetadataApi.GetMetadataFullRefreshOptions();

            return await Plugin.MetadataApi.GetPersonMetadataFromMovieDb(person, language,
                refreshOptions.DirectoryService, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes only the fields that need changing. An existing Chinese overview is kept, and
        /// birth/death dates are filled in. Returns whether anything changed and whether the
        /// provider simply had no Chinese data.
        /// </summary>
        private static EnhancedPersonResult ApplyEnhancedPersonMetadata(Person person, Person fetched)
        {
            var newName = fetched.Name;
            var newOverview = fetched.Overview;
            var birthDate = fetched.PremiereDate;
            var deathDate = fetched.EndDate;

            var hasChineseName = IsChinese(newName);
            var hasChineseOverview = IsChinese(newOverview);

            if (!hasChineseName && !hasChineseOverview && !birthDate.HasValue && !deathDate.HasValue)
            {
                return new EnhancedPersonResult { NoChineseData = true };
            }

            var applied = false;

            if (PersonRefreshRules.ShouldApplyName(newName, person.Name,
                    person.IsFieldLocked(MetadataFields.Name), hasChineseName))
            {
                person.Name = Plugin.MetadataApi.ProcessPersonInfo(newName, true);
                applied = true;
            }

            if (PersonRefreshRules.ShouldApplyOverview(newOverview, person.Overview,
                    person.IsFieldLocked(MetadataFields.Overview), hasChineseOverview, IsChinese))
            {
                person.Overview = Plugin.MetadataApi.ProcessPersonInfo(newOverview, false);
                applied = true;
            }

            if (PersonRefreshRules.ShouldApplyDate(birthDate, person.PremiereDate))
            {
                person.PremiereDate = birthDate;
                applied = true;
            }

            if (PersonRefreshRules.ShouldApplyDate(deathDate, person.EndDate))
            {
                person.EndDate = deathDate;
                applied = true;
            }

            return new EnhancedPersonResult { Applied = applied };
        }

        /// <summary>
        /// Downloads one headshot for a person that has none, so the people list does not have to
        /// fetch it from TMDB on first render. Failures are per-person and never fail the run.
        /// </summary>
        private async Task<bool> EnsurePersonAvatarAsync(Person person, CancellationToken cancellationToken)
        {
            if (person.HasImage(ImageType.Primary)) return false;
            if (_providerManager is null || _fileSystem is null) return false;

            try
            {
                var libraryOptions = _libraryManager.GetLibraryOptions(person);
                var directoryService = new DirectoryService(_logger, _fileSystem);
                var images = await _providerManager.GetAvailableRemoteImages(person, libraryOptions,
                        new RemoteImageQuery
                        {
                            ImageType = ImageType.Primary,
                            IncludeAllLanguages = true
                        }, directoryService, cancellationToken)
                    .ConfigureAwait(false);

                var image = images?.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item?.Url));

                if (image is null) return false;

                await _providerManager.SaveImage(person, libraryOptions, image.Url,
                        ImageType.Primary, null, Array.Empty<long>(), directoryService, false,
                        cancellationToken)
                    .ConfigureAwait(false);

                _logger?.Info("RefreshPerson - Avatar saved: " + person.Name);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger?.Debug("RefreshPerson - Avatar failed for " + person.Name + ": " + e.Message);
                return false;
            }
        }

        private struct EnhancedPersonResult
        {
            public bool Applied;
            public bool NoChineseData;
        }

        private static DateTimeOffset GetLastTouched(BaseItem item)
        {
            return item.DateLastSaved > item.DateLastRefreshed
                ? item.DateLastSaved
                : item.DateLastRefreshed;
        }

        private MainCastLookup BuildMainCastLookup(CancellationToken cancellationToken)
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                IncludeItemTypes = RelatedItemTypes()
            }, cancellationToken);

            var appearances = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var mainCastKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!item.SupportsPeople) continue;

                List<PersonInfo> people;
                try
                {
                    people = _libraryManager.GetItemPeople(item);
                }
                catch (Exception e)
                {
                    _logger?.Debug("RefreshPerson - Main cast lookup failed for " + item.Name + ": " + e.Message);
                    continue;
                }

                if (people == null) continue;

                var actorIndex = 0;
                foreach (var person in people)
                {
                    if (person == null || person.Type != PersonType.Actor ||
                        string.IsNullOrWhiteSpace(person.Name))
                    {
                        continue;
                    }

                    var key = GetPersonKey(person.Id, person.Name);
                    appearances.TryGetValue(key, out var count);
                    appearances[key] = count + 1;

                    if (actorIndex < MainCastPerItemLimit)
                    {
                        mainCastKeys.Add(key);
                    }

                    actorIndex++;
                }
            }

            foreach (var pair in appearances)
            {
                if (pair.Value >= MainCastMinimumAppearances)
                {
                    mainCastKeys.Add(pair.Key);
                }
            }

            var lookup = new MainCastLookup();
            foreach (var key in mainCastKeys)
            {
                if (key.StartsWith("id:", StringComparison.Ordinal))
                {
                    if (long.TryParse(key.Substring(3), out var id)) lookup.Ids.Add(id);
                }
                else if (key.StartsWith("name:", StringComparison.Ordinal))
                {
                    lookup.Names.Add(key.Substring(5));
                }
            }

            _logger?.Info("RefreshPerson - Main Cast Persons: " + mainCastKeys.Count + " from " + items.Length +
                          " items");

            return lookup;
        }

        private static string GetPersonKey(long id, string name)
        {
            return id != 0
                ? "id:" + id
                : "name:" + (name ?? string.Empty).Trim();
        }

        private sealed class MainCastLookup
        {
            public HashSet<long> Ids { get; } = new HashSet<long>();
            public HashSet<string> Names { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public bool IsMainCast(Person person)
            {
                if (person == null) return false;
                if (person.InternalId != 0 && Ids.Contains(person.InternalId)) return true;

                return !string.IsNullOrWhiteSpace(person.Name) && Names.Contains(person.Name.Trim());
            }
        }

        private sealed class RequestRateLimiter
        {
            private readonly int _intervalMs;
            private readonly object _sync = new object();
            private DateTimeOffset _nextSlotUtc = DateTimeOffset.MinValue;

            public RequestRateLimiter(int intervalMs)
            {
                _intervalMs = intervalMs;
            }

            public async Task WaitAsync(CancellationToken cancellationToken)
            {
                if (_intervalMs <= 0) return;

                int delayMs;
                lock (_sync)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (_nextSlotUtc < now) _nextSlotUtc = now;

                    delayMs = (int)Math.Ceiling((_nextSlotUtc - now).TotalMilliseconds);
                    _nextSlotUtc = _nextSlotUtc.AddMilliseconds(_intervalMs);
                }

                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>True when both fields the person refresh would write are locked.</summary>
        private static bool BothMetadataFieldsLocked(BaseItem taskItem)
        {
            return taskItem.IsFieldLocked(MetadataFields.Name) &&
                   taskItem.IsFieldLocked(MetadataFields.Overview);
        }

        private enum RefreshFailureReason
        {
            None,
            NoId,
            RequestFailed,
            NoChineseData
        }

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Key => "RefreshPersonTask";

        public string Description =>
            LocalizedText.Get("RefreshPersonTask_Description_Refreshes_and_repairs_Chinese_actors");

        public string Name => LocalizedText.Get("RefreshPersonTask_Name_Refresh_Chinese_Actor");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }

        /// <summary>
        /// The item types that share a person: a duplicate person row is referenced by them.
        /// </summary>
        private static string[] RelatedItemTypes()
        {
            return new[] { nameof(Movie), nameof(Series), nameof(Episode), nameof(Video), nameof(Trailer) };
        }

        private IEnumerable<BaseItem> GetRelatedItems(BaseItem person)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                PersonIds = new[] { person.InternalId },
                Recursive = true,
                IncludeItemTypes = RelatedItemTypes()
            });
        }

        /// <summary>
        /// True when the field is not locked by the user and the new value carries something.
        /// </summary>
        private static bool CanWriteField(BaseItem item, MetadataFields field, string newValue)
        {
            return !item.IsFieldLocked(field) && !string.IsNullOrEmpty(newValue);
        }

        private void SaveRefreshedItem(BaseItem item)
        {
            _libraryManager.UpdateItems(
                new List<BaseItem> { item }, null,
                ItemUpdateType.MetadataDownload, true, false, null,
                CancellationToken.None);
        }

        /// <summary>
        /// Collects the persons that share the same provider id: the rows are duplicates of each
        /// other and only one of them survives.
        /// </summary>
        private static List<Person> FindDuplicatePersons(List<Person> personItems)
        {
            // Same order as the previous GroupBy based implementation: the provider id groups are
            // visited in the order they first appear, and inside a group the persons keep the
            // order they have in the library listing.
            var groupOrder = new List<(string Key, string Value)>();
            var groups = new Dictionary<(string Key, string Value), List<Person>>();

            foreach (var person in personItems)
            {
                if (person.IsLocked || person.ProviderIds == null)
                {
                    continue;
                }

                foreach (var providerId in person.ProviderIds)
                {
                    if (!ProviderIdCheckKeys.Contains(providerId.Key))
                    {
                        continue;
                    }

                    var key = (providerId.Key, providerId.Value);

                    if (!groups.TryGetValue(key, out var members))
                    {
                        members = new List<Person>();
                        groups[key] = members;
                        groupOrder.Add(key);
                    }

                    members.Add(person);
                }
            }

            var duplicates = new List<Person>();
            var seen = new HashSet<long>();

            foreach (var key in groupOrder)
            {
                var members = groups[key];

                if (members.Count <= 1)
                {
                    continue;
                }

                foreach (var person in members)
                {
                    if (seen.Add(person.InternalId))
                    {
                        duplicates.Add(person);
                    }
                }
            }

            return duplicates;
        }

        public static bool IsRunning { get; private set; }
    }
}
