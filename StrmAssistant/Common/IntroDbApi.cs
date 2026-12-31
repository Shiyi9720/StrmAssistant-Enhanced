using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using StrmAssistant.Options;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Looks up already known intro/outro timestamps on the public IntroDb services. All of them
    /// index segments by IMDb id only, so an episode can be matched when its series carries an
    /// IMDb id; TMDB and TVDB ids are only used as a local fallback to find another copy of the
    /// same item that does have an IMDb id.
    ///
    /// introdb.app is asked first. When it has no usable data (not found, empty segments or a
    /// transport failure), theintrodb.org is asked as a second source. SkipDB.tv and TheOtherDB
    /// are optional further sources; each has its own switch and its own priority, so the
    /// configured order decides which of them is asked before the other. Results are merged per
    /// segment type with the earlier source taking precedence, so a title that only carries one
    /// of intro/credits on one service still gets what is available, and a segment reported by
    /// several services is only used once.
    ///
    /// Every source is indexed by a different id: the three original ones by IMDb id, TheOtherDB
    /// by TMDB id. A source is only asked when the item carries the id it needs.
    ///
    /// Results are cached on disk and feed the very same chapter marker store that the
    /// fingerprint based detection writes to, which means the caller can simply ask for markers
    /// before running fingerprint extraction. Every network or parsing problem degrades to "no
    /// data" so that a scheduled library scan never fails because of this service.
    /// </summary>
    public class IntroDbApi
    {
        private const string ApiBase = "https://api.introdb.app";
        private const string SecondaryApiBase = "https://api.theintrodb.org/v4";
        private const string StoreFileName = "StrmAssistant.IntroDb.json";
        private const string MarkerSuffix = ChapterApi.MarkerSuffix;
        private const string SkipDbCacheKeySuffix = "|skipdb";
        private const string TodbCacheKeySuffix = "|todb";

        private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(30);
        private static readonly SemaphoreSlim RequestGate = new SemaphoreSlim(1, 1);
        private static readonly Regex ImdbIdPattern = new Regex(@"^tt[0-9]{7,8}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static DateTime _lastRequestUtc = DateTime.MinValue;
        // Backoff is kept per source so that a failure of the primary does not stop the
        // fallback from being queried.

        private enum SegmentSource
        {
            Primary,
            Secondary,
            SkipDb,
            Todb
        }

        private readonly ILogger _logger;
        private readonly IHttpClient _httpClient;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemRepository _itemRepository;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly string _storePath;
        private readonly object _sync = new object();
        private readonly Dictionary<string, IntroDbCacheEntry> _cache =
            new Dictionary<string, IntroDbCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IntroDbMovieOutroEntry> _movieEntries =
            new Dictionary<string, IntroDbMovieOutroEntry>(StringComparer.OrdinalIgnoreCase);

        private bool _dirty;
        private DateTime _lastPersistUtc = DateTime.MinValue;

        public IntroDbApi(ILibraryManager libraryManager, IItemRepository itemRepository,
            IJsonSerializer jsonSerializer, IHttpClient httpClient)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _jsonSerializer = jsonSerializer;
            _httpClient = ProxyApi.Wrap(httpClient);
            _storePath = Path.Combine(Plugin.Instance.ApplicationPaths.PluginConfigurationsPath, StoreFileName);

            Load();
        }

        /// <summary>
        /// Applies IntroDb markers to every episode of a season that does not have a marker yet.
        /// Called right before fingerprint detection so that known timestamps skip the expensive
        /// audio analysis and unknown ones still go through it.
        /// </summary>
        public async Task ApplyToSeasonAsync(Season season, IEnumerable<Episode> episodes,
            CancellationToken cancellationToken)
        {
            try
            {
                var options = GetOptions();
                var skipDbOptions = GetSkipDbOptions();
                var todbOptions = GetTodbOptions();

                if ((!options.EnableIntroDb && !skipDbOptions.EnableSkipDb && !todbOptions.EnableTodb) ||
                    season is null || episodes is null) return;

                var imdbId = ResolveImdbId(season.Series);
                var tmdbId = ResolveTmdbId(season.Series);

                // TheOtherDB is keyed by TMDB id, so an item that only carries a TMDB id can still
                // be looked up when that source is enabled. With it off this is the unchanged
                // "no IMDb id, nothing to ask" exit.
                if (imdbId is null && (tmdbId is null || !todbOptions.EnableTodb)) return;

                // The final marker gate uses the threshold of whichever source family is
                // authoritative: IntroDb when it is enabled, otherwise SkipDb. TheOtherDB markers
                // carry no confidence at all, so its segments pass any threshold.
                var minimumConfidencePercent = options.EnableIntroDb
                    ? options.MinimumConfidencePercent
                    : skipDbOptions.EnableSkipDb
                        ? skipDbOptions.SkipDbConfidenceThreshold
                        : 0;

                var applied = 0;

                foreach (var episode in episodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (episode?.IndexNumber is null || episode.ParentIndexNumber is null) continue;
                    // IntroDb only accepts season numbers starting at 1, specials have no data.
                    if (episode.ParentIndexNumber < 1 || episode.IndexNumber < 1) continue;

                    var entry = await GetOrFetchAsync(
                            GetEpisodeCacheKey(imdbId, tmdbId, episode.ParentIndexNumber.Value,
                                episode.IndexNumber.Value, skipDbOptions.EnableSkipDb,
                                todbOptions.EnableTodb),
                            imdbId, tmdbId, episode.ParentIndexNumber, episode.IndexNumber, false,
                            GetDurationSeconds(episode), options.EnableIntroDb, skipDbOptions.EnableSkipDb,
                            todbOptions.EnableTodb, cancellationToken)
                        .ConfigureAwait(false);

                    if (entry is null || !entry.Found) continue;

                    if (ApplyMarkers(episode, entry, options, minimumConfidencePercent)) applied++;
                }

                if (applied > 0)
                {
                    _logger?.Info("IntroDb - Applied markers for " + applied + " episodes in " + season.Name +
                                  " - " + season.Path);
                }

                PersistIfNeeded();
            }
            catch (OperationCanceledException)
            {
                // expected: the caller owns cancellation; nothing to clean up here.
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroDb - Season lookup skipped: " + e.Message);
            }
        }

        /// <summary>
        /// Single episode variant, useful for callers that work item by item instead of season by
        /// season.
        /// </summary>
        public async Task<bool> ApplyToEpisodeAsync(Episode episode, CancellationToken cancellationToken)
        {
            try
            {
                var options = GetOptions();
                var skipDbOptions = GetSkipDbOptions();
                var todbOptions = GetTodbOptions();

                if ((!options.EnableIntroDb && !skipDbOptions.EnableSkipDb && !todbOptions.EnableTodb) ||
                    episode?.IndexNumber is null ||
                    episode.ParentIndexNumber is null || episode.ParentIndexNumber < 1) return false;

                var imdbId = ResolveImdbId(episode.Series);
                var tmdbId = ResolveTmdbId(episode.Series);

                if (imdbId is null && (tmdbId is null || !todbOptions.EnableTodb)) return false;

                var entry = await GetOrFetchAsync(
                        GetEpisodeCacheKey(imdbId, tmdbId, episode.ParentIndexNumber.Value,
                            episode.IndexNumber.Value, skipDbOptions.EnableSkipDb, todbOptions.EnableTodb),
                        imdbId, tmdbId, episode.ParentIndexNumber, episode.IndexNumber, false,
                        GetDurationSeconds(episode), options.EnableIntroDb, skipDbOptions.EnableSkipDb,
                        todbOptions.EnableTodb, cancellationToken)
                    .ConfigureAwait(false);

                var minimumConfidencePercent = options.EnableIntroDb
                    ? options.MinimumConfidencePercent
                    : skipDbOptions.EnableSkipDb
                        ? skipDbOptions.SkipDbConfidenceThreshold
                        : 0;

                var applied = entry != null && entry.Found &&
                              ApplyMarkers(episode, entry, options, minimumConfidencePercent);

                PersistIfNeeded();

                return applied;
            }
            catch (OperationCanceledException)
            {
                // expected: cancellation is reported to the caller as "not applied".
                return false;
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroDb - Episode lookup skipped: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Movie variant. Emby's intro skip only applies to episodes, so movie credits are not
        /// written as chapter markers. The resolved credits range is stored in the plugin's own
        /// JSON store instead and can be used by a future display surface.
        /// </summary>
        public async Task<bool> ApplyToMovieAsync(Movie movie, CancellationToken cancellationToken)
        {
            try
            {
                var options = GetOptions();
                var skipDbOptions = GetSkipDbOptions();
                var todbOptions = GetTodbOptions();

                if ((!options.EnableMovieIntroDb && !skipDbOptions.EnableSkipDb && !todbOptions.EnableTodb) ||
                    movie is null || movie.InternalId == 0) return false;

                var imdbId = ResolveImdbId(movie);
                var tmdbId = ResolveTmdbId(movie);

                if (imdbId is null && (tmdbId is null || !todbOptions.EnableTodb))
                {
                    _logger?.Debug("IntroDb - Movie skipped, no IMDb id: " + movie.Name);
                    return false;
                }

                var entry = await GetOrFetchAsync(
                        GetMovieCacheKey(imdbId, tmdbId, skipDbOptions.EnableSkipDb, todbOptions.EnableTodb),
                        imdbId, tmdbId, null, null, true, GetDurationSeconds(movie),
                        options.EnableMovieIntroDb, skipDbOptions.EnableSkipDb, todbOptions.EnableTodb,
                        cancellationToken)
                    .ConfigureAwait(false);

                PersistIfNeeded();

                if (entry is null || !entry.Found || !entry.HasOutro())
                {
                    _logger?.Debug("IntroDb - 没有影片片尾数据: " + (imdbId ?? "tmdb:" + tmdbId) + " - " +
                                   movie.Name);
                    return false;
                }

                var minimumConfidencePercent = options.EnableMovieIntroDb
                    ? options.MinimumConfidencePercent
                    : skipDbOptions.EnableSkipDb
                        ? skipDbOptions.SkipDbConfidenceThreshold
                        : 0;

                if (!PassesThreshold(entry.OutroConfidence, minimumConfidencePercent))
                {
                    _logger?.Debug("IntroDb - Movie credits below confidence threshold: " + imdbId + " - " +
                                   movie.Name);
                    return false;
                }

                var startTicks = ToTicks(entry.OutroStartMs);
                var endTicks = entry.OutroEndOpen ? movie.RunTimeTicks ?? 0 : ToTicks(entry.OutroEndMs);

                if (movie.RunTimeTicks.HasValue && endTicks > movie.RunTimeTicks.Value)
                {
                    endTicks = movie.RunTimeTicks.Value;
                }

                if (startTicks <= 0 || endTicks <= startTicks ||
                    TimeSpan.FromTicks(endTicks - startTicks) < TimeSpan.FromSeconds(5) ||
                    movie.RunTimeTicks.HasValue && startTicks >= movie.RunTimeTicks.Value)
                {
                    _logger?.Debug("IntroDb - Movie credits ignored, invalid range: " + imdbId + " - " +
                                   movie.Name);
                    return false;
                }

                var endMilliseconds = endTicks / TimeSpan.TicksPerMillisecond;

                var record = new IntroDbMovieOutroEntry
                {
                    ItemId = movie.InternalId,
                    ImdbId = imdbId ?? ("tmdb:" + tmdbId),
                    Name = movie.Name,
                    Path = movie.Path,
                    OutroStartMs = entry.OutroStartMs,
                    OutroEndMs = endMilliseconds > int.MaxValue ? int.MaxValue : (int) endMilliseconds,
                    OutroEndOpen = entry.OutroEndOpen,
                    OutroConfidence = entry.OutroConfidence,
                    UpdatedAtUtc = DateTime.UtcNow
                };

                lock (_sync)
                {
                    _movieEntries[movie.InternalId.ToString()] = record;
                    _dirty = true;
                }

                PersistIfNeeded(true);

                _logger?.Info("IntroDb - 已记录影片片尾: " + movie.Name + " (" +
                              (imdbId ?? "tmdb:" + tmdbId) + ") " +
                              TimeSpan.FromTicks(startTicks).ToString(@"hh\:mm\:ss\.fff") + " - " +
                              TimeSpan.FromTicks(endTicks).ToString(@"hh\:mm\:ss\.fff"));

                return true;
            }
            catch (OperationCanceledException)
            {
                // expected: cancellation is reported to the caller as "not applied".
                return false;
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroDb - Movie lookup skipped: " + e.Message);
                return false;
            }
        }

        private static IntroDbOptions GetOptions()
        {
            return Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions?.IntroDbOptions ?? new IntroDbOptions();
        }

        private static SkipDbOptions GetSkipDbOptions()
        {
            return Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions?.SkipDbOptions ?? new SkipDbOptions();
        }

        private static TodbOptions GetTodbOptions()
        {
            return Plugin.Instance?.GetPluginOptions()?.IntroSkipOptions?.TodbOptions ?? new TodbOptions();
        }

        // The SkipDb and Todb suffixes keep their results apart from the IntroDb-only cache keys.
        // A cache entry written before one of them was enabled therefore does not hide the new
        // source, and turning it back off falls back to the existing IntroDb entries. With both
        // sources off the key is byte for byte the one used before they existed, so an upgrade
        // keeps every cached entry.
        private static string GetEpisodeCacheKey(string imdbId, string tmdbId, int season, int episode,
            bool includeSkipDb, bool includeTodb)
        {
            var key = "tv|" + (imdbId ?? string.Empty) + "|" + season + "|" + episode;

            // TheOtherDB is keyed by TMDB id, so the id it was answered for is part of the key.
            if (includeTodb) key += "|" + (tmdbId ?? string.Empty);
            if (includeSkipDb) key += SkipDbCacheKeySuffix;
            if (includeTodb) key += TodbCacheKeySuffix;

            return key;
        }

        private static string GetMovieCacheKey(string imdbId, string tmdbId, bool includeSkipDb, bool includeTodb)
        {
            var key = "movie|" + (imdbId ?? string.Empty);

            if (includeTodb) key += "|" + (tmdbId ?? string.Empty);
            if (includeSkipDb) key += SkipDbCacheKeySuffix;
            if (includeTodb) key += TodbCacheKeySuffix;

            return key;
        }

        // Entries fetched with Todb enabled age out on the Todb cache window, those with SkipDb on
        // the SkipDb window; IntroDb-only entries keep the existing IntroDb cache window.
        private static int GetCacheExpiryDays(string cacheKey)
        {
            if (cacheKey != null && cacheKey.EndsWith(TodbCacheKeySuffix, StringComparison.Ordinal))
            {
                return GetTodbOptions().TodbCacheDays;
            }

            return cacheKey != null && cacheKey.EndsWith(SkipDbCacheKeySuffix, StringComparison.Ordinal)
                ? GetSkipDbOptions().SkipDbCacheDays
                : GetOptions().CacheExpiryDays;
        }

        private static long? GetDurationSeconds(BaseItem item)
        {
            var ticks = item?.RunTimeTicks;

            if (!ticks.HasValue || ticks.Value <= 0) return null;

            var seconds = ticks.Value / TimeSpan.TicksPerSecond;

            return seconds > 0 ? seconds : (long?) null;
        }

        /// <summary>
        /// Returns the recorded movie credits for an item, or null when no valid range was stored.
        /// </summary>
        public IntroDbMovieOutroEntry GetMovieOutro(long itemId)
        {
            lock (_sync)
            {
                return _movieEntries.TryGetValue(itemId.ToString(), out var entry) ? entry : null;
            }
        }

        private string ResolveImdbId(BaseItem item)
        {
            if (item is null) return null;

            var imdbId = NormalizeImdbId(item.GetProviderId(MetadataProviders.Imdb));
            if (imdbId != null) return imdbId;

            // IntroDb is IMDb-only. When an item was matched by TMDB or TVDB only, try to find a
            // local copy of the same item that already carries an IMDb id (for example a merged
            // multi-version entry) instead of calling any additional web service.
            foreach (var provider in new[] { MetadataProviders.Tmdb, MetadataProviders.Tvdb })
            {
                var providerId = item.GetProviderId(provider);
                if (string.IsNullOrEmpty(providerId)) continue;

                try
                {
                    var match = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        Recursive = true,
                        Limit = 5,
                        IncludeItemTypes = new[] { item.GetType().Name },
                        AnyProviderIdEquals = new[]
                        {
                            new KeyValuePair<string, string>(provider.ToString(), providerId)
                        }
                    }).FirstOrDefault(i => !string.IsNullOrEmpty(i.GetProviderId(MetadataProviders.Imdb)));

                    var resolved = NormalizeImdbId(match?.GetProviderId(MetadataProviders.Imdb));
                    if (resolved != null) return resolved;
                }
                catch (Exception e)
                {
                    _logger?.Debug("IntroDb - Provider id lookup failed: " + e.Message);
                }
            }

            return null;
        }

        /// <summary>
        /// The TMDB id TheOtherDB is indexed by, or null when the item has none. Unlike the IMDb
        /// lookup above this does not look for another local copy: TMDB is the id Emby itself
        /// matched the item with, so an item without one has no TMDB identity to borrow.
        /// </summary>
        private static string ResolveTmdbId(BaseItem item)
        {
            var tmdbId = item?.GetProviderId(MetadataProviders.Tmdb);

            if (string.IsNullOrWhiteSpace(tmdbId)) return null;

            tmdbId = tmdbId.Trim();

            // TheOtherDB documents the platform value as a string; a numeric TMDB id is what
            // Emby stores. Anything that is not a plain number is not a TMDB id.
            foreach (var c in tmdbId)
            {
                if (c < '0' || c > '9') return null;
            }

            return tmdbId;
        }

        private static string NormalizeImdbId(string imdbId)
        {
            if (string.IsNullOrWhiteSpace(imdbId)) return null;

            imdbId = imdbId.Trim();

            return ImdbIdPattern.IsMatch(imdbId) ? imdbId : null;
        }

        private async Task<IntroDbCacheEntry> GetOrFetchAsync(string cacheKey, string imdbId, string tmdbId,
            int? season, int? episode, bool isMovie, long? durationSeconds, bool useIntroDbSources,
            bool useSkipDbSources, bool useTodbSources, CancellationToken cancellationToken)
        {
            var cached = TryGetCached(cacheKey);
            if (cached != null) return cached;

            var entry = await RequestSegmentsAsync(imdbId, tmdbId, season, episode, isMovie, durationSeconds,
                    useIntroDbSources, useSkipDbSources, useTodbSources, cancellationToken)
                .ConfigureAwait(false);

            if (entry is null) return null;

            entry.FetchedAtUtc = DateTime.UtcNow;

            lock (_sync)
            {
                _cache[cacheKey] = entry;
                _dirty = true;
            }

            return entry;
        }

        private IntroDbCacheEntry TryGetCached(string cacheKey)
        {
            var expiry = TimeSpan.FromDays(GetCacheExpiryDays(cacheKey));

            lock (_sync)
            {
                if (!_cache.TryGetValue(cacheKey, out var entry) || entry is null) return null;

                if (DateTime.UtcNow - entry.FetchedAtUtc <= expiry) return entry;

                _cache.Remove(cacheKey);
                _dirty = true;

                return null;
            }
        }

        /// <summary>
        /// Asks the enabled sources in their configured order and returns the entry to use, or
        /// null when nothing may be cached.
        ///
        /// The ordering, the fallback and the negative-caching rules live in
        /// <see cref="IntroSourceChain"/> so that they can be verified without Emby; this method
        /// only supplies the per-source request and the merge.
        /// </summary>
        private async Task<IntroDbCacheEntry> RequestSegmentsAsync(string imdbId, string tmdbId, int? season,
            int? episode, bool isMovie, long? durationSeconds, bool useIntroDbSources, bool useSkipDbSources,
            bool useTodbSources, CancellationToken cancellationToken)
        {
            var skipDbOptions = GetSkipDbOptions();
            var todbOptions = GetTodbOptions();

            var order = IntroSourceChain.Order(useIntroDbSources, useSkipDbSources, useTodbSources,
                skipDbOptions.SkipDbPriority, todbOptions.TodbPriority);

            // A source whose id the item does not carry is not part of this lookup at all, so it
            // is dropped before the chain runs rather than counted as a failure.
            order = IntroSourceChain.Queryable(order, imdbId != null, tmdbId != null);

            if (order.Length == 0) return null;

            var result = await IntroSourceChain.RunAsync<IntroDbCacheEntry>(order,
                    source => RequestSourceAsync(ToSegmentSource(source), imdbId, tmdbId, season, episode,
                        isMovie, durationSeconds, cancellationToken),
                    entry => entry.HasAnySegment(),
                    MergeByPrecedence,
                    onFallback: (source, answer, isLast) => LogFallback(source, answer, isLast))
                .ConfigureAwait(false);

            return result.Found ? result.Entry : result.NegativeEntry;
        }

        /// <summary>
        /// Records why the chain moved on to the next source. A source that answered but had no
        /// usable segment, and one that could not be reached at all, are different situations and
        /// are logged differently so a scan can be read after the fact.
        /// </summary>
        private void LogFallback(IntroSegmentSource source, object answer, bool isLast)
        {
            var name = ToSegmentSource(source);

            if (isLast) return;

            if (answer is null)
            {
                _logger?.Debug("IntroDb - 数据源 " + name + " 无法访问，继续尝试下一个源");
            }
            else
            {
                _logger?.Debug("IntroDb - 数据源 " + name + " 没有可用片段，继续尝试下一个源");
            }
        }

        private static SegmentSource ToSegmentSource(IntroSegmentSource source)
        {
            switch (source)
            {
                case IntroSegmentSource.Primary: return SegmentSource.Primary;
                case IntroSegmentSource.Secondary: return SegmentSource.Secondary;
                case IntroSegmentSource.SkipDb: return SegmentSource.SkipDb;
                default: return SegmentSource.Todb;
            }
        }

        /// <summary>
        /// Merges any number of sources per segment type, with the earlier argument taking
        /// precedence. Used for the whole source chain; entries that failed to answer are null and
        /// simply contribute nothing.
        /// </summary>
        private static IntroDbCacheEntry MergeByPrecedence(params IntroDbCacheEntry[] sources)
        {
            var entry = new IntroDbCacheEntry { Found = true };

            var intro = FirstWithSegment(sources, source => source.HasIntro());
            if (intro != null) CopyIntroFields(entry, intro);

            var outro = FirstWithSegment(sources, source => source.HasOutro());
            if (outro != null)
            {
                entry.OutroStartMs = outro.OutroStartMs;
                entry.OutroEndMs = outro.OutroEndMs;
                entry.OutroEndOpen = outro.OutroEndOpen;
                entry.OutroConfidence = outro.OutroConfidence;
                entry.OutroSubmissionCount = outro.OutroSubmissionCount;
            }

            return entry;
        }

        private static IntroDbCacheEntry FirstWithSegment(IntroDbCacheEntry[] sources,
            Func<IntroDbCacheEntry, bool> hasSegment)
        {
            foreach (var source in sources)
            {
                if (source != null && hasSegment(source)) return source;
            }

            return null;
        }

        private async Task<IntroDbCacheEntry> RequestSourceAsync(SegmentSource source, string imdbId,
            string tmdbId, int? season, int? episode, bool isMovie, long? durationSeconds,
            CancellationToken cancellationToken)
        {
            if (DateTime.UtcNow < GetUnavailableUntil(source)) return null;

            await RequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                if (DateTime.UtcNow < GetUnavailableUntil(source)) return null;

                var elapsed = DateTime.UtcNow - _lastRequestUtc;
                if (elapsed < RequestInterval)
                {
                    await Task.Delay(RequestInterval - elapsed, cancellationToken).ConfigureAwait(false);
                }

                // TheOtherDB is the only source that takes its parameters in a JSON body and is
                // therefore the only one asked with POST; the three original sources are GET.
                var isTodb = source == SegmentSource.Todb;

                var options = new HttpRequestOptions
                {
                    Url = isTodb
                        ? TodbEndpoints.BuildMetadataUrl()
                        : BuildUrl(source, imdbId, season, episode, isMovie, durationSeconds),
                    CancellationToken = cancellationToken,
                    AcceptHeader = "application/json",
                    UserAgent = "StrmAssistant",
                    BufferContent = true,
                    TimeoutMs = 10000,
                    ThrowOnErrorResponse = false,
                    LogRequest = false,
                    LogResponse = false,
                    LogErrors = false
                };

                // Reading SkipDb is public; the key is only attached when the user supplied one
                // (the same header SkipDb uses for authenticated writes).
                if (source == SegmentSource.SkipDb)
                {
                    var apiKey = GetSkipDbOptions().SkipDbApiKey;

                    if (!string.IsNullOrWhiteSpace(apiKey))
                    {
                        var headers = options.RequestHeaders;

                        if (headers != null)
                        {
                            headers["X-API-Key"] = apiKey.Trim();
                        }
                    }
                }

                if (isTodb)
                {
                    var body = TodbEndpoints.BuildMetadataRequestBody(tmdbId, isMovie, season, episode);

                    if (body is null)
                    {
                        // No usable TMDB id; the source was already filtered out by the chain, so
                        // reaching here means the configuration changed mid-flight.
                        return null;
                    }

                    options.RequestContent = body.AsMemory();
                    options.RequestContentType = "application/json";

                    // Reading is public; the playback key only raises the rate limit and is sent
                    // as the bearer token the playback app itself uses.
                    var todbKey = GetTodbOptions().TodbApiKey;

                    if (!string.IsNullOrWhiteSpace(todbKey))
                    {
                        var headers = options.RequestHeaders;

                        if (headers != null)
                        {
                            headers["Authorization"] = "Bearer " + todbKey.Trim();
                        }
                    }
                }

                using var response = await _httpClient
                    .SendAsync(options, isTodb ? "POST" : "GET").ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Not an error: the database simply has no submission for this episode.
                    return new IntroDbCacheEntry { Found = false };
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    // A 422 is TheOtherDB rejecting the request shape (an unknown platform type or
                    // a page size above 30). That is a configuration problem rather than an
                    // outage, so it must not open the circuit breaker.
                    var isBadRequest = isTodb && (int)response.StatusCode == 422;

                    if (!isBadRequest && ((int) response.StatusCode >= 500 ||
                                          response.StatusCode == (HttpStatusCode) 429))
                    {
                        SetUnavailable(source);
                    }

                    _logger?.Debug("IntroDb - " + source + " returned " + (int)response.StatusCode + " for " +
                                   (isTodb ? tmdbId : imdbId) + " S" + season + "E" + episode);
                    // Do not cache failures, the service may be temporarily unavailable.
                    return null;
                }

                await using var contentStream = response.Content;

                var entry = source == SegmentSource.Primary
                    ? ParsePrimary(_jsonSerializer.DeserializeFromStream<IntroDbSegments>(contentStream))
                    : source == SegmentSource.Secondary
                        ? ParseSecondary(_jsonSerializer.DeserializeFromStream<TheIntroDbMedia>(contentStream))
                        : source == SegmentSource.SkipDb
                            ? ParseSkipDb(_jsonSerializer.DeserializeFromStream<SkipDbSegments>(contentStream))
                            : ParseTodb(_jsonSerializer.DeserializeFromStream<TodbMetadataResponse>(contentStream),
                                durationSeconds);

                SourceBackoff.ReportSuccess(BackoffKey(source));

                return entry;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A request timeout surfaces as a cancellation that is not owned by the caller.
                SetUnavailable(source);
                _logger?.Debug("IntroDb - " + source + " request timed out");
                return null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                SetUnavailable(source);
                _logger?.Debug("IntroDb - " + source + " request failed: " + e.Message);
                return null;
            }
            finally
            {
                _lastRequestUtc = DateTime.UtcNow;
                RequestGate.Release();
            }
        }

        private static string BuildUrl(SegmentSource source, string imdbId, int? season, int? episode, bool isMovie,
            long? durationSeconds)
        {
            var query = "imdb_id=" + Uri.EscapeDataString(imdbId);

            if (source == SegmentSource.Primary)
            {
                if (season.HasValue) query += "&season=" + season.Value;
                if (episode.HasValue) query += "&episode=" + episode.Value;
                if (isMovie) query += "&is_movie=true";

                return ApiBase + "/segments?" + query;
            }

            if (source == SegmentSource.SkipDb)
            {
                // Duration lets SkipDB shift timestamps between stream versions (smart match).
                // Leaving it out falls back to agnostic matching.
                var skipDbDuration = GetSkipDbOptions().SkipDbDurationMatching ? durationSeconds : null;

                return SkipDbEndpoints.BuildSegmentsUrl(imdbId, season, episode, isMovie, skipDbDuration);
            }

            // theintrodb.org serves movies and episodes from /media; a movie has no season or
            // episode parameters. details=true adds the per-segment confidence we filter on.
            if (!isMovie)
            {
                if (season.HasValue) query += "&season=" + season.Value;
                if (episode.HasValue) query += "&episode=" + episode.Value;
            }

            return SecondaryApiBase + "/media?" + query + "&details=true";
        }

        private static DateTime GetUnavailableUntil(SegmentSource source)
        {
            return SourceBackoff.UnavailableUntil(BackoffKey(source)) ?? DateTime.MinValue;
        }

        private static string BackoffKey(SegmentSource source)
        {
            return "introdb:" + source;
        }

        private static void SetUnavailable(SegmentSource source)
        {
            SourceBackoff.ReportFailure(BackoffKey(source));
        }

        private static IntroDbCacheEntry ParsePrimary(IntroDbSegments segments)
        {
            if (segments is null) return new IntroDbCacheEntry { Found = false };

            return new IntroDbCacheEntry
            {
                Found = true,
                IntroStartMs = segments.intro?.StartMilliseconds ?? 0,
                IntroEndMs = segments.intro?.EndMilliseconds ?? 0,
                IntroConfidence = segments.intro?.confidence ?? 0,
                IntroSubmissionCount = segments.intro?.submission_count ?? 0,
                OutroStartMs = segments.outro?.StartMilliseconds ?? 0,
                OutroEndMs = segments.outro?.EndMilliseconds ?? 0,
                OutroConfidence = segments.outro?.confidence ?? 0,
                OutroSubmissionCount = segments.outro?.submission_count ?? 0
            };
        }

        private static IntroDbCacheEntry ParseSecondary(TheIntroDbMedia media)
        {
            if (media is null) return new IntroDbCacheEntry { Found = false };

            // Both segment lists may hold several entries; a segment confirmed absent is sent as
            // 0/0 and is skipped here. Only one intro and one credits range fit the marker model.
            var intro = PickSegment(media.intro, true);
            var credits = PickSegment(media.credits, false);

            if (intro is null && credits is null) return new IntroDbCacheEntry { Found = false };

            var entry = new IntroDbCacheEntry { Found = true };

            if (intro != null)
            {
                entry.IntroStartMs = ToMilliseconds(intro.start_ms);
                entry.IntroEndMs = ToMilliseconds(intro.end_ms);
                entry.IntroConfidence = intro.confidence ?? 0;
                entry.IntroSubmissionCount = intro.submission_count ?? 0;
            }

            if (credits != null)
            {
                entry.OutroStartMs = ToMilliseconds(credits.start_ms);

                // A null end means "runs to the end of the media", which the marker writer
                // resolves against the item duration.
                entry.OutroEndOpen = !credits.end_ms.HasValue;
                entry.OutroEndMs = credits.end_ms.HasValue ? ToMilliseconds(credits.end_ms) : 0;
                entry.OutroConfidence = credits.confidence ?? 0;
                entry.OutroSubmissionCount = credits.submission_count ?? 0;
            }

            return entry;
        }

        private static IntroDbCacheEntry ParseSkipDb(SkipDbSegments segments)
        {
            if (segments is null) return new IntroDbCacheEntry { Found = false };

            var options = GetSkipDbOptions();
            var parsed = SkipDbParser.Parse(segments, options.SkipDbRejectOutOfRange);
            var threshold = Math.Max(0, Math.Min(100, options.SkipDbConfidenceThreshold));

            // SkipDb has its own confidence threshold so it can be tuned independently of
            // IntroDb. Segments below it are dropped here; a zero confidence means the field was
            // not provided and is kept (matching PassesThreshold).
            var entry = new IntroDbCacheEntry();

            if (parsed.HasIntro() && PassesThreshold(parsed.IntroConfidence, threshold))
            {
                entry.IntroStartMs = parsed.IntroStartMs;
                entry.IntroEndMs = parsed.IntroEndMs;
                entry.IntroConfidence = parsed.IntroConfidence;
            }

            if (parsed.HasOutro() && PassesThreshold(parsed.OutroConfidence, threshold))
            {
                entry.OutroStartMs = parsed.OutroStartMs;
                entry.OutroEndMs = parsed.OutroEndMs;
                entry.OutroEndOpen = parsed.OutroEndOpen;
                entry.OutroConfidence = parsed.OutroConfidence;
            }

            entry.Found = entry.HasAnySegment();

            return entry;
        }

        /// <summary>
        /// Normalises a TheOtherDB response. The service answers 200 with an empty item list when
        /// it has nothing, so an empty list is a confirmed "not found" rather than a failure and
        /// may be cached.
        /// </summary>
        private static IntroDbCacheEntry ParseTodb(TodbMetadataResponse response, long? durationSeconds)
        {
            var options = GetTodbOptions();

            // Without duration matching the parser keeps the order the service returned instead
            // of picking the version whose runtime is closest to the item.
            var parsed = TodbParser.Parse(response,
                options.TodbDurationMatching ? durationSeconds : null);

            var entry = new IntroDbCacheEntry();

            if (parsed.HasIntro())
            {
                entry.IntroStartMs = parsed.IntroStartMs;
                entry.IntroEndMs = parsed.IntroEndMs;
                entry.IntroConfidence = parsed.IntroConfidence;
            }

            if (parsed.HasOutro())
            {
                entry.OutroStartMs = parsed.OutroStartMs;
                entry.OutroEndMs = parsed.OutroEndMs;
                entry.OutroEndOpen = parsed.OutroEndOpen;
                entry.OutroConfidence = parsed.OutroConfidence;
            }

            entry.Found = entry.HasAnySegment();

            return entry;
        }

        private static TheIntroDbSegment PickSegment(TheIntroDbSegment[] segments, bool requireEnd)
        {
            if (segments is null) return null;

            foreach (var segment in segments)
            {
                if (segment is null) continue;

                var start = segment.start_ms ?? 0;

                if (start < 0) continue;

                if (!requireEnd)
                {
                    // Credits always carry a start; a missing end means "to the end of the media".
                    if (start > 0 && (!segment.end_ms.HasValue || segment.end_ms.Value > start))
                    {
                        return segment;
                    }
                }
                else if (segment.end_ms.HasValue && segment.end_ms.Value > start)
                {
                    return segment;
                }
            }

            return null;
        }

        private static int ToMilliseconds(long? value)
        {
            if (!value.HasValue || value.Value <= 0) return 0;

            return value.Value > int.MaxValue ? int.MaxValue : (int)value.Value;
        }

        /// <summary>Copies the intro fields of one entry onto another.</summary>
        private static void CopyIntroFields(IntroDbCacheEntry target, IntroDbCacheEntry source)
        {
            target.IntroStartMs = source.IntroStartMs;
            target.IntroEndMs = source.IntroEndMs;
            target.IntroConfidence = source.IntroConfidence;
            target.IntroSubmissionCount = source.IntroSubmissionCount;
        }

        /// <summary>Replaces the intro markers of one item with the given range.</summary>
        private static void WriteIntroMarkers(List<ChapterInfo> chapters, long introStartTicks, long introEndTicks)
        {
            var introStart = NewMarker(MarkerType.IntroStart, introStartTicks);
            var introEnd = NewMarker(MarkerType.IntroEnd, introEndTicks);

            chapters.RemoveAll(c => c.MarkerType == MarkerType.IntroStart ||
                                    c.MarkerType == MarkerType.IntroEnd);

            chapters.Add(introStart);
            chapters.Add(introEnd);
        }

        /// <summary>Builds a marker chapter of this plugin for the given type and position.</summary>
        private static ChapterInfo NewMarker(MarkerType markerType, long positionTicks)
        {
            return new ChapterInfo
            {
                Name = markerType + MarkerSuffix,
                MarkerType = markerType,
                StartPositionTicks = positionTicks
            };
        }

        /// <summary>Orders the chapters by position and writes them back.</summary>
        private void SaveChapters(BaseItem item, List<ChapterInfo> chapters)
        {
            chapters.Sort(CompareChapterPositions);
            _itemRepository.SaveChapters(item.InternalId, chapters);
        }

        /// <summary>Orders two chapters by their start position.</summary>
        private static int CompareChapterPositions(ChapterInfo left, ChapterInfo right)
        {
            return left.StartPositionTicks.CompareTo(right.StartPositionTicks);
        }

        private bool ApplyMarkers(BaseItem item, IntroDbCacheEntry entry, IntroDbOptions options,
            int minimumConfidencePercent)
        {
            var introSkipOptions = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            var changed = false;

            // Chapter marker writes must stay serialized, the fingerprint pipeline uses the very
            // same lock while it saves markers for a whole season.
            lock (ChapterApi.MarkerWriteLock)
            {
                var chapters = _itemRepository.GetChapters(item);

                if (options.WriteIntroMarkers &&
                    IsIntroAcceptable(item, introSkipOptions, entry, minimumConfidencePercent) &&
                    IntroMarkerHelper.TryNormalizeRange(item, introSkipOptions, ToTicks(entry.IntroStartMs),
                        ToTicks(entry.IntroEndMs), out var introStartTicks, out var introEndTicks))
                {
                    var canWrite = chapters
                        .Where(c => c.MarkerType == MarkerType.IntroStart || c.MarkerType == MarkerType.IntroEnd)
                        .All(IsMarkerAddedByIntroSkip);

                    if (canWrite)
                    {
                        WriteIntroMarkers(chapters, introStartTicks, introEndTicks);
                        changed = true;
                    }
                }

                if (options.WriteCreditsMarkers &&
                    IsCreditsAcceptable(item, introSkipOptions, entry, minimumConfidencePercent))
                {
                    var canWrite = chapters
                        .Where(c => c.MarkerType == MarkerType.CreditsStart)
                        .All(IsMarkerAddedByIntroSkip);

                    if (canWrite)
                    {
                        chapters.RemoveAll(c => c.MarkerType == MarkerType.CreditsStart);
                        chapters.Add(new ChapterInfo
                        {
                            Name = MarkerType.CreditsStart + MarkerSuffix,
                            MarkerType = MarkerType.CreditsStart,
                            StartPositionTicks = ToTicks(entry.OutroStartMs)
                        });
                        changed = true;
                    }
                }

                if (changed)
                {
                    SaveChapters(item, chapters);
                }
            }

            return changed;
        }

        private static bool IsIntroAcceptable(BaseItem item, IntroSkipOptions introSkipOptions,
            IntroDbCacheEntry entry, int minimumConfidencePercent)
        {
            if (!entry.HasIntro()) return false;
            if (!PassesThreshold(entry.IntroConfidence, minimumConfidencePercent)) return false;

            var start = ToTicks(entry.IntroStartMs);
            var end = ToTicks(entry.IntroEndMs);

            if (start < 0 || end <= start) return false;

            var duration = TimeSpan.FromTicks(end - start);

            var minSeconds = Math.Max(1, introSkipOptions.IntroMarkerMinDurationSeconds);
            var maxSeconds = Math.Max(1, Math.Min(introSkipOptions.MaxIntroDurationSeconds,
                introSkipOptions.IntroMarkerMaxDurationSeconds));

            if (duration < TimeSpan.FromSeconds(minSeconds)) return false;
            if (duration > TimeSpan.FromSeconds(maxSeconds)) return false;

            return item.RunTimeTicks is null || end <= item.RunTimeTicks.Value;
        }

        private static bool IsCreditsAcceptable(BaseItem item, IntroSkipOptions introSkipOptions,
            IntroDbCacheEntry entry, int minimumConfidencePercent)
        {
            if (!entry.HasOutro()) return false;
            if (!PassesThreshold(entry.OutroConfidence, minimumConfidencePercent)) return false;

            var start = ToTicks(entry.OutroStartMs);
            var end = ToTicks(entry.OutroEndMs);

            // An open-ended credits segment runs to the end of the media, so its end comes from
            // the item duration. Without a known duration the segment cannot be validated.
            if (entry.OutroEndOpen) end = item.RunTimeTicks ?? 0;

            if (start <= 0 || end <= start) return false;

            var duration = TimeSpan.FromTicks(end - start);

            if (duration < TimeSpan.FromSeconds(5)) return false;
            if (duration > TimeSpan.FromSeconds(introSkipOptions.MaxCreditsDurationSeconds)) return false;

            return item.RunTimeTicks is null || start < item.RunTimeTicks.Value - TimeSpan.FromSeconds(5).Ticks;
        }

        /// <summary>
        /// The shared confidence gate. A zero confidence means the field was not provided, so it is
        /// accepted rather than throwing away otherwise valid data.
        /// </summary>
        private static bool PassesThreshold(double confidence, int minimumConfidencePercent)
        {
            if (double.IsNaN(confidence) || confidence <= 0) return true;

            return confidence * 100 >= minimumConfidencePercent;
        }

        private static bool IsMarkerAddedByIntroSkip(ChapterInfo chapter)
        {
            return chapter.Name != null && chapter.Name.EndsWith(MarkerSuffix, StringComparison.Ordinal);
        }

        private static long ToTicks(int milliseconds)
        {
            return milliseconds * TimeSpan.TicksPerMillisecond;
        }

        private void PersistIfNeeded(bool force = false)
        {
            Dictionary<string, IntroDbCacheEntry> snapshot;
            Dictionary<string, IntroDbMovieOutroEntry> movieSnapshot;

            lock (_sync)
            {
                if (!_dirty || (!force && DateTime.UtcNow - _lastPersistUtc < PersistInterval)) return;

                // Drop entries past their expiry before writing, so a long-lived library does not
                // grow the store without bound.
                PruneExpiredLocked();

                snapshot = new Dictionary<string, IntroDbCacheEntry>(_cache, StringComparer.OrdinalIgnoreCase);
                movieSnapshot =
                    new Dictionary<string, IntroDbMovieOutroEntry>(_movieEntries, StringComparer.OrdinalIgnoreCase);
                _dirty = false;
                _lastPersistUtc = DateTime.UtcNow;
            }

            var tempPath = _storePath + ".tmp";

            try
            {
                // Write to a temp file and swap it in: a crash mid-write must not leave a
                // truncated store behind for the next load to discard.
                _jsonSerializer.SerializeToFile(new IntroDbCacheStore
                {
                    Entries = snapshot,
                    MovieOutros = movieSnapshot
                }, tempPath);

                if (File.Exists(_storePath))
                {
                    File.Replace(tempPath, _storePath, null);
                }
                else
                {
                    File.Move(tempPath, _storePath);
                }
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroDb - Failed to save cache: " + e.Message);

                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // Best effort cleanup of the leftover temp file.
                }

                lock (_sync)
                {
                    _dirty = true;
                }
            }
        }

        /// <summary>
        /// Removes cache entries whose fetch time is older than the configured expiry. Called with
        /// <see cref="_sync"/> held.
        /// </summary>
        private void PruneExpiredLocked()
        {
            var now = DateTime.UtcNow;
            var expired = new List<string>();

            foreach (var pair in _cache)
            {
                if (pair.Value is null) continue;
                if (now - pair.Value.FetchedAtUtc > TimeSpan.FromDays(GetCacheExpiryDays(pair.Key)))
                    expired.Add(pair.Key);
            }

            for (var i = 0; i < expired.Count; i++)
            {
                _cache.Remove(expired[i]);
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_storePath)) return;

                var store = _jsonSerializer.DeserializeFromFile<IntroDbCacheStore>(_storePath);
                if (store is null) return;

                lock (_sync)
                {
                    if (store.Entries != null)
                    {
                        foreach (var pair in store.Entries)
                        {
                            if (pair.Value is null) continue;
                            if (DateTime.UtcNow - pair.Value.FetchedAtUtc >
                                TimeSpan.FromDays(GetCacheExpiryDays(pair.Key))) continue;

                            _cache[pair.Key] = pair.Value;
                        }
                    }

                    if (store.MovieOutros != null)
                    {
                        foreach (var pair in store.MovieOutros)
                        {
                            if (!string.IsNullOrEmpty(pair.Key) && pair.Value != null)
                            {
                                _movieEntries[pair.Key] = pair.Value;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroDb - Failed to load cache: " + e.Message);

                // The store may be a truncated write from an earlier crash. Copy it aside before the
                // next persist overwrites it, so the entries can still be recovered.
                try
                {
                    var backupPath = _storePath + ".corrupt";

                    if (File.Exists(_storePath) && !File.Exists(backupPath))
                    {
                        File.Copy(_storePath, backupPath, overwrite: false);
                        _logger?.Info("IntroDb - Backed up unreadable cache to " + backupPath);
                    }
                }
                catch (Exception)
                {
                    // Preserving the file is best effort; the in-memory cache just starts empty.
                }
            }
        }

        // The IntroDb API uses snake_case field names. Matching them exactly keeps the DTO
        // deserializable without depending on any serializer naming convention.
        public class IntroDbSegments
        {
            public string imdb_id { get; set; }
            public string media_type { get; set; }
            public bool is_movie { get; set; }
            public int? season { get; set; }
            public int? episode { get; set; }
            public IntroDbSegment intro { get; set; }
            public IntroDbSegment recap { get; set; }
            public IntroDbSegment outro { get; set; }
            public IntroDbSegment post_credits { get; set; }
            public bool no_intro { get; set; }
            public bool no_recap { get; set; }
            public bool no_outro { get; set; }
        }

        public class IntroDbSegment
        {
            public int start_ms { get; set; }
            public int end_ms { get; set; }
            public double start_sec { get; set; }
            public double end_sec { get; set; }
            public double confidence { get; set; }
            public int submission_count { get; set; }

            public int StartMilliseconds =>
                start_ms > 0 ? start_ms : (int) Math.Round(Math.Max(0, start_sec) * 1000);

            public int EndMilliseconds =>
                end_ms > 0 ? end_ms : (int) Math.Round(Math.Max(0, end_sec) * 1000);
        }

        public class IntroDbCacheStore
        {
            public Dictionary<string, IntroDbCacheEntry> Entries { get; set; } =
                new Dictionary<string, IntroDbCacheEntry>(StringComparer.OrdinalIgnoreCase);

            // Item level movie credits are kept beside the query cache so that they survive the
            // cache expiry and do not depend on any Emby field that movies do not support.
            public Dictionary<string, IntroDbMovieOutroEntry> MovieOutros { get; set; } =
                new Dictionary<string, IntroDbMovieOutroEntry>(StringComparer.OrdinalIgnoreCase);
        }

        public class IntroDbMovieOutroEntry
        {
            public long ItemId { get; set; }
            public string ImdbId { get; set; }
            public string Name { get; set; }
            public string Path { get; set; }
            public int OutroStartMs { get; set; }
            public int OutroEndMs { get; set; }
            public bool OutroEndOpen { get; set; }
            public double OutroConfidence { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
        }

        // theintrodb.org (v4 /media) returns one object per title with an array per segment type;
        // each array may be absent, and a segment may omit its start or end timestamp. A segment
        // confirmed absent is sent as 0/0 and is discarded when picking the range.
        public class TheIntroDbMedia
        {
            public long? tvdb_id { get; set; }
            public long? tmdb_id { get; set; }
            public string imdb_id { get; set; }
            public string type { get; set; }
            public int? season { get; set; }
            public int? episode { get; set; }
            public string title { get; set; }
            public TheIntroDbSegment[] intro { get; set; }
            public TheIntroDbSegment[] recap { get; set; }
            public TheIntroDbSegment[] credits { get; set; }
            public TheIntroDbSegment[] preview { get; set; }
        }

        public class TheIntroDbSegment
        {
            public long? start_ms { get; set; }
            public long? end_ms { get; set; }
            public double? confidence { get; set; }
            public int? submission_count { get; set; }
        }

        public class IntroDbCacheEntry
        {
            public DateTime FetchedAtUtc { get; set; }
            public bool Found { get; set; }
            public int IntroStartMs { get; set; }
            public int IntroEndMs { get; set; }
            public double IntroConfidence { get; set; }
            public int IntroSubmissionCount { get; set; }
            public int OutroStartMs { get; set; }
            public int OutroEndMs { get; set; }
            // The second source may report credits that run to the end of the media (no end
            // timestamp). Such a segment has no end until it is resolved against the item.
            public bool OutroEndOpen { get; set; }
            public double OutroConfidence { get; set; }
            public int OutroSubmissionCount { get; set; }

            public bool HasIntro()
            {
                return IntroEndMs > IntroStartMs;
            }

            public bool HasOutro()
            {
                return OutroEndOpen ? OutroStartMs > 0 : OutroEndMs > OutroStartMs;
            }

            public bool HasAnySegment()
            {
                return HasIntro() || HasOutro();
            }
        }
    }
}
