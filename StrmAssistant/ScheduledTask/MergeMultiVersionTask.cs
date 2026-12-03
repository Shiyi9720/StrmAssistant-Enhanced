// The merge task: groups alternate versions of one movie (and split series) into one item.
// Entry points: the scheduled task list, the post-scan hook below, and Plugin's post-refresh
// trigger. Behaviour (progress weights, cancellation, log lines) is described at each step.

using System;
using System.Collections.Generic;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

using StrmAssistant.Properties;

using static StrmAssistant.Options.ExperienceEnhanceOptions;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Post-scan hook. A library scan of a movie or TV library runs the merge right away, but
    /// only while merging is enabled in the plugin options.
    /// </summary>
    public class TriggerMergeMovieTask : ILibraryPostScanTask
    {
        private readonly MergeMultiVersionTask _task;

        public TriggerMergeMovieTask(MergeMultiVersionTask task)
        {
            _task = task;
        }

        public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var mergeEnabled = Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.MergeMultiVersion;

            if (!mergeEnabled)
            {
                return Task.CompletedTask;
            }

            return _task.Execute(cancellationToken, progress);
        }
    }

    /// <summary>
    /// Groups alternate versions of the same movie (and split series) into one Emby item. Runs
    /// after library scans, from the scheduled task list, and from the plugin's settings page.
    /// </summary>
    public class MergeMultiVersionTask : IScheduledTask, IConfigurableScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;

        /// <summary>
        /// Library the running scan belongs to; set by <see cref="Plugin"/> before the task is
        /// started from a post-scan trigger. Cleared as soon as Execute() reads it.
        /// </summary>
        public static readonly AsyncLocal<CollectionFolder> CurrentScanLibrary = new AsyncLocal<CollectionFolder>();

        private static readonly string[] KnownProviderKeys =
        {
            "tmdb",
            "imdb",
            "tvdb"
        };

        private static readonly HashSet<string> ProviderIdCheckKeys =
            new HashSet<string>(KnownProviderKeys, StringComparer.OrdinalIgnoreCase);

        public MergeMultiVersionTask(ILibraryManager libraryManager, IProviderManager providerManager)
        {
            _providerManager = providerManager;
            _libraryManager = libraryManager;
        }

        private static ILogger Log => Plugin.Instance?.Logger;

        /// <summary>
        /// Builds the library query used by every lookup in this task. The flags are assigned one
        /// by one (rather than in an initializer) so each caller reads as a short recipe.
        /// </summary>
        private static InternalItemsQuery QueryUnder(long[] parents, Type[] kinds)
        {
            var query = new InternalItemsQuery();
            query.Recursive = true;
            query.ParentIds = parents;
            query.HasAnyProviderId = QueryProviderIds();

            var names = new string[kinds.Length];
            for (var i = 0; i < kinds.Length; i++)
            {
                names[i] = kinds[i].Name;
            }

            query.IncludeItemTypes = names;
            return query;
        }

        /// <summary>
        /// Provider ids that qualify an item for duplicate detection. Built per query so the
        /// query object never shares a mutable array between callers.
        /// </summary>
        private static string[] QueryProviderIds()
        {
            var providers = new[]
            {
                MetadataProviders.Tmdb,
                MetadataProviders.Imdb,
                MetadataProviders.Tvdb
            };

            var names = new string[providers.Length];
            for (var i = 0; i < providers.Length; i++)
            {
                names[i] = providers[i].ToString();
            }

            return names;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Log?.Info("MergeMultiVersion - Scheduled Task Execute");

            var scanLibrary = CurrentScanLibrary.Value;
            CurrentScanLibrary.Value = null;

            var ledger = new ProgressLedger(progress);

            var seriesParents = PrepareMergeSeries();
            var movieParents = PrepareMergeMovies(scanLibrary);

            var mergeSeries = WeighStage(seriesParents, scanLibrary, "tvshows") > 0;
            var mergeMovies = WeighStage(movieParents, scanLibrary, "movies") > 0;

            if (mergeSeries)
            {
                // Two stages of 40% and two of 10%: with movies following, each series stage takes
                // half its nominal weight; on its own, the full weight.
                var weigh = 2.0;

                if (mergeMovies)
                {
                    weigh = 1.0;
                }

                var duplicateSeries = FindDuplicateSeries(seriesParents);
                ledger.Add(5.0 * weigh);

                if (duplicateSeries.Count == 0)
                {
                    ledger.Add(35.0 * weigh);
                }
                else
                {
                    var perSeries = Share(35.0 * weigh, duplicateSeries.Count);

                    foreach (var series in duplicateSeries)
                    {
                        EnsureNotCancelled(cancellationToken);

                        var touched = scanLibrary is null || !OnlyInScannedLibrary(series, scanLibrary);

                        if (touched)
                        {
                            await RefreshSeriesAsync(series, cancellationToken).ConfigureAwait(false);
                        }

                        ledger.Add(perSeries);
                        AnnounceMerged("Series", series);
                    }
                }

                var inconsistentSeries = FindInconsistentSeries(seriesParents);
                ledger.Add(5.0 * weigh);

                if (inconsistentSeries.Count == 0)
                {
                    ledger.Add(5.0 * weigh);
                }
                else
                {
                    var perSeries = Share(5.0 * weigh, inconsistentSeries.Count);

                    foreach (var series in inconsistentSeries)
                    {
                        EnsureNotCancelled(cancellationToken);

                        await RefreshSeriesAsync(series, cancellationToken).ConfigureAwait(false);

                        ledger.Add(perSeries);
                        AnnounceMerged("Series", series);
                    }
                }
            }

            if (mergeMovies)
            {
                var share = (mergeSeries ? 50.0 : 100.0) / movieParents.Length;

                for (var index = 0; index < movieParents.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ExecuteMergeMovies(movieParents[index], ledger.ForGroup(share), cancellationToken);
                }
            }

            progress.Report(100);
            Log?.Info("MergeMultiVersion - Scheduled Task Complete");
        }

        /// <summary>
        /// Writes one "MergeMultiVersion - &lt;topic&gt;: &lt;value&gt;" line; every option and library
        /// line of this task goes through here.
        /// </summary>
        private static MergeSeriesScopeOption SeriesPreference()
        {
            return Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.MergeSeriesPreference;
        }

        private static MergeMoviesScopeOption MoviesPreference()
        {
            return Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.MergeMoviesPreference;
        }

        private static int MergeGroupLimit()
        {
            return Plugin.Instance.GetPluginOptions().GeneralOptions.MaxMultiVersionMergeCount;
        }

        private static void Announce(string topic, object value)
        {
            Log?.Info("MergeMultiVersion - " + topic + ": " + value);
        }

        private static void EnsureNotCancelled(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private static void AnnounceMerged(string kind, BaseItem item)
        {
            Log?.Info("MergeMultiVersion - " + kind + " merged: " + item.Name + " - " + item.Path);
        }

        private static double Share(double amount, int count)
        {
            return count == 0 ? amount : amount / count;
        }

        private static string LibraryNames(IEnumerable<CollectionFolder> libraries)
        {
            return string.Join(", ", libraries.Select(l => l.Name));
        }

        /// <summary>
        /// Zero when this stage has nothing to do: no parents, or the running scan targets a
        /// library of a different type. The value is only used as a yes/no.
        /// </summary>
        private static int WeighStage(Array parents, CollectionFolder scanLibrary, string kind)
        {
            if (parents.Length == 0)
            {
                return 0;
            }

            if (scanLibrary != null && scanLibrary.CollectionType != null)
            {
                var libraryType = scanLibrary.CollectionType;

                if (libraryType != kind)
                {
                    return 0;
                }
            }

            return 1;
        }

        private bool OnlyInScannedLibrary(BaseItem item, CollectionFolder scanLibrary)
        {
            return !_libraryManager.GetCollectionFolders(item)
                .Any(folder => folder.InternalId != scanLibrary.InternalId);
        }

        private Task RefreshSeriesAsync(BaseItem series, CancellationToken cancellationToken)
        {
            var refreshOptions = Plugin.MetadataApi.GetMetadataValidationRefreshOptions();
            return _providerManager.RefreshFullItem(series, refreshOptions, cancellationToken);
        }

        private static string Localized(string resourceName)
        {
            var culture = Plugin.Instance.DefaultUICulture;
            return Resources.ResourceManager.GetString(resourceName, culture);
        }

        public string Category => Localized("PluginOptions_EditorTitle_Strm_Assistant");

        public string Key
        {
            get { return "MergeMultiVersionTask"; }
        }

        public string Description =>
            Localized("MergeMovieTask_Description_Merge_movies_per_library_or_across_libraries_per_preference");

        public string Name
        {
            get { return "Merge Multi Versions"; }
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }

        public bool IsHidden
        {
            get { return false; }
        }

        public bool IsEnabled
        {
            get { return true; }
        }

        public bool IsLogged
        {
            get { return true; }
        }

        private long[] PrepareMergeSeries()
        {
            var preference = SeriesPreference();
            Announce("Merge Series Preference", preference);

            if (!Plugin.Instance.IsModSupported || preference != MergeSeriesScopeOption.GlobalScope)
            {
                return Array.Empty<long>();
            }

            var grouping = new List<CollectionFolder>();

            foreach (var library in Plugin.LibraryApi.GetSeriesLibraries())
            {
                if (library.GetLibraryOptions().EnableAutomaticSeriesGrouping)
                {
                    grouping.Add(library);
                }
            }

            if (grouping.Count == 0)
            {
                return Array.Empty<long>();
            }

            Announce("Series Libraries", LibraryNames(grouping));

            return grouping.Select(l => l.InternalId).ToArray();
        }

        private List<BaseItem> FindDuplicateSeries(long[] parents)
        {
            var query = QueryUnder(parents, new[] { typeof(Series) });

            var found = new List<BaseItem>();
            var claimed = new HashSet<long>();

            var shared = _libraryManager.GetItemList(query)
                .SelectMany(item => item.ProviderIds, (item, pair) => new { pair, item })
                .Where(entry => ProviderIdCheckKeys.Contains(entry.pair.Key))
                .GroupBy(entry => (entry.pair.Key, entry.pair.Value));

            foreach (var providerGroup in shared)
            {
                if (providerGroup.Select(entry => entry.item.PresentationUniqueKey).Distinct().Count() <= 1)
                {
                    continue;
                }

                foreach (var entry in providerGroup)
                {
                    if (claimed.Add(entry.item.InternalId))
                    {
                        found.Add(entry.item);
                    }
                }
            }

            return found;
        }

        private List<Series> FindInconsistentSeries(long[] parents)
        {
            var query = QueryUnder(parents, new[] { typeof(Season), typeof(Episode) });
            query.GroupBySeriesPresentationUniqueKey = true;

            var found = new List<Series>();
            var claimed = new HashSet<long>();
            var scanned = _libraryManager.GetItemList(query).ToList();

            foreach (var entry in scanned)
            {
                Series owner;

                switch (entry)
                {
                    case Season season:
                        owner = season.Series;
                        break;
                    case Episode episode:
                        owner = episode.Series;
                        break;
                    default:
                        owner = null;
                        break;
                }

                if (owner is null || entry.SeriesPresentationUniqueKey == owner.PresentationUniqueKey)
                {
                    continue;
                }

                if (claimed.Add(owner.InternalId))
                {
                    found.Add(owner);
                }
            }

            // The query result can be large on a big TV library; it is not used after the scan.
            scanned.Clear();
            scanned.TrimExcess();

            return found;
        }

        private long[][] PrepareMergeMovies(CollectionFolder scanLibrary)
        {
            var preference = MoviesPreference();
            Announce("Merge Movies Preference", preference);

            if (preference == MergeMoviesScopeOption.LibraryScope && scanLibrary != null)
            {
                Log?.Info("MergeMultiVersion - Movies Libraries: " + scanLibrary.Name);
                return new[] { new[] { scanLibrary.InternalId } };
            }

            var libraries = Plugin.LibraryApi.GetMovieLibraries();

            if (!libraries.Any())
            {
                return Array.Empty<long[]>();
            }

            Announce("Movies Libraries", LibraryNames(libraries));

            var perLibrary = preference != MergeMoviesScopeOption.GlobalScope;
            var groups = new List<long[]>(libraries.Count);

            if (perLibrary)
            {
                foreach (var library in libraries)
                {
                    groups.Add(new[] { library.InternalId });
                }
            }
            else
            {
                var all = new long[libraries.Count];

                for (var i = 0; i < libraries.Count; i++)
                {
                    all[i] = libraries[i].InternalId;
                }

                groups.Add(all);
            }

            return groups.ToArray();
        }

        private void ExecuteMergeMovies(long[] parents, IProgress<double> groupProgress,
            CancellationToken cancellationToken)
        {
            var query = QueryUnder(parents, new[] { typeof(Movie) });

            var candidates = _libraryManager.GetItemList(query).ToList();
            var libraryMovies = new List<Movie>(candidates.Count);

            foreach (var candidate in candidates)
            {
                if (candidate is Movie movie)
                {
                    libraryMovies.Add(movie);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var duplicateGroups = CollectDuplicateGroups(libraryMovies);
            libraryMovies.Clear();
            libraryMovies.TrimExcess();

            if (duplicateGroups.Count == 0)
            {
                return;
            }

            var parentsOf = BuildVersionForest(duplicateGroups);
            var membersByRoot = new Dictionary<long, List<Movie>>();
            var seenPerRoot = new Dictionary<long, HashSet<long>>();

            foreach (var hit in duplicateGroups.SelectMany(group => group))
            {
                var root = FindRoot(hit.Movie.InternalId, parentsOf);

                if (!membersByRoot.TryGetValue(root, out var members))
                {
                    members = new List<Movie>();
                    membersByRoot[root] = members;
                    seenPerRoot[root] = new HashSet<long>();
                }

                if (seenPerRoot[root].Add(hit.Movie.InternalId))
                {
                    members.Add(hit.Movie);
                }
            }

            var rootOf = new Dictionary<long, long>();

            long RootFor(long id)
            {
                if (!rootOf.TryGetValue(id, out var root))
                {
                    root = FindRoot(id, parentsOf);
                    rootOf[id] = root;
                }

                return root;
            }

            var mergeGroups = new List<List<long>>();

            foreach (var id in parentsOf.Values)
            {
                var root = RootFor(id);
                var slot = mergeGroups.Find(g => RootFor(g[0]) == root);

                if (slot is null)
                {
                    mergeGroups.Add(new List<long> { id });
                }
                else
                {
                    slot.Add(id);
                }
            }

            var total = mergeGroups.Count;
            var maxMergeCount = MergeGroupLimit();
            var finished = 0;

            var remaining = new Queue<List<long>>(mergeGroups);

            while (remaining.Count > 0)
            {
                var group = remaining.Dequeue();

                // Honour cancellation between merge groups so a library scan triggered merge can
                // still be stopped before the remaining groups are processed.
                cancellationToken.ThrowIfCancellationRequested();

                var batch = new List<BaseItem>();
                var distinct = new HashSet<long>();

                foreach (var rootId in group)
                {
                    if (!membersByRoot.TryGetValue(rootId, out var members))
                    {
                        continue;
                    }

                    foreach (var movie in members)
                    {
                        if (distinct.Add(movie.InternalId))
                        {
                            batch.Add(movie);
                        }
                    }
                }

                if (batch.Count > maxMergeCount)
                {
                    Log?.Info(
                        $"MergeMultiVersion - Skipped group with {batch.Count} items (limit {maxMergeCount})");
                }
                else
                {
                    _libraryManager.MergeItems(batch.ToArray());

                    foreach (var item in batch)
                    {
                        Log?.Info($"MergeMultiVersion - Movie merged: {item.Name} - {item.Path}");
                    }

                    Log?.Info(
                        $"MergeMultiVersion - Merged group {finished + 1} of {total} with {batch.Count} items");
                }

                finished++;
                groupProgress?.Report((double)finished / total * 100);
            }

            groupProgress?.Report(100);
        }

        private static List<List<ProviderHit>> CollectDuplicateGroups(List<Movie> libraryMovies)
        {
            var duplicates = new List<List<ProviderHit>>();
            var buckets = new Dictionary<(string Key, string Value), List<ProviderHit>>();

            foreach (var movie in libraryMovies)
            {
                foreach (var pair in movie.ProviderIds)
                {
                    if (!ProviderIdCheckKeys.Contains(pair.Key))
                    {
                        continue;
                    }

                    var bucket = (pair.Key, pair.Value);

                    if (!buckets.TryGetValue(bucket, out var hits))
                    {
                        hits = new List<ProviderHit>();
                        buckets[bucket] = hits;
                    }

                    hits.Add(new ProviderHit(pair.Key, pair.Value, movie));
                }
            }

            foreach (var bucket in buckets.Values)
            {
                var alternateLinks = CountAlternateLinks(bucket);

                // A single item plus its own alternate versions is not a duplicate.
                if (bucket.Count != 1 + alternateLinks / bucket.Count)
                {
                    duplicates.Add(bucket);
                }
            }

            return duplicates;
        }

        private static int CountAlternateLinks(List<ProviderHit> bucket)
        {
            var links = 0;

            foreach (var hit in bucket)
            {
                var alternates = hit.Movie.GetAlternateVersionIds();

                foreach (var peer in bucket)
                {
                    if (alternates.Contains(peer.Movie.InternalId))
                    {
                        links++;
                    }
                }
            }

            return links;
        }

        /// <summary>
        /// Union-find over the movie ids of every duplicate group, so a movie that appears under
        /// two provider ids (or in two libraries) lands in a single set of versions.
        /// </summary>
        private static Dictionary<long, long> BuildVersionForest(List<List<ProviderHit>> duplicateGroups)
        {
            var parentsOf = new Dictionary<long, long>();

            void Register(long id)
            {
                if (!parentsOf.ContainsKey(id))
                {
                    parentsOf[id] = id;
                }
            }

            foreach (var group in duplicateGroups)
            {
                var first = group[0].Movie.InternalId;
                Register(first);
                var anchor = FindRoot(first, parentsOf);

                foreach (var hit in group)
                {
                    var other = hit.Movie.InternalId;
                    Register(other);

                    if (other == anchor)
                    {
                        continue;
                    }

                    var otherRoot = FindRoot(other, parentsOf);

                    if (otherRoot != anchor)
                    {
                        parentsOf[otherRoot] = anchor;
                    }
                }
            }

            return parentsOf;
        }

        private static long FindRoot(long id, Dictionary<long, long> parentsOf)
        {
            var current = id;

            while (parentsOf[current] != current)
            {
                current = parentsOf[current];
            }

            var root = current;
            current = id;

            while (parentsOf[current] != root)
            {
                var next = parentsOf[current];
                parentsOf[current] = root;
                current = next;
            }

            return root;
        }

        /// <summary>
        /// One entry of a provider id hit: which provider, which id, and the movie that carries it.
        /// </summary>
        private sealed class ProviderHit
        {
            public ProviderHit(string key, string value, Movie movie)
            {
                Key = key;
                Value = value;
                Movie = movie;
            }

            public string Key { get; }

            public string Value { get; }

            public Movie Movie { get; }
        }

        /// <summary>
        /// Serialises the progress bar arithmetic. The main thread advances the bar between
        /// stages while <see cref="Progress{T}"/> callbacks may add their share from a pool
        /// thread; every read-modify-write of the accumulator happens under one lock so two
        /// reports can never interleave and send the percentage backwards.
        /// </summary>
        private sealed class ProgressLedger
        {
            private readonly object _gate = new object();
            private readonly IProgress<double> _target;
            private double _total;

            public ProgressLedger(IProgress<double> target)
            {
                _target = target;
            }

            public void Add(double amount)
            {
                _total += amount;
                _target.Report(_total);
            }

            public IProgress<double> ForGroup(double share)
            {
                return new Progress<double>(percent =>
                {
                    lock (_gate)
                    {
                        _total += percent * share / 100;
                        _target.Report(_total);
                    }
                });
            }
        }
    }
}