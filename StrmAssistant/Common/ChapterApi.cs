using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using StrmAssistant.IntroSkip;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Reads and writes the chapter markers the plugin uses to skip intros and to jump to the
    /// credits of an episode.
    /// </summary>
    public class ChapterApi
    {
        internal static readonly MarkerType[] IntroMarkerTypes = { MarkerType.IntroStart, MarkerType.IntroEnd };

        private static readonly MarkerType[] SkippableMarkerTypes =
        {
            MarkerType.IntroStart, MarkerType.IntroEnd, MarkerType.CreditsStart
        };

        private readonly ILogger _logger;

        private readonly ILibraryManager _libraryManager;

        private readonly IItemRepository _itemRepository;

        internal const string MarkerSuffix = "#SA";

        // Shared by every code path that writes chapter markers, so that fingerprint detection
        // and IntroDb lookups never write the same season at the time.

        internal static readonly object MarkerWriteLock = new object();

        public ChapterApi(ILibraryManager libraryManager, IItemRepository itemRepository)
        {
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _logger = Plugin.Instance.Logger;
        }

        /// <summary>True when the plugin currently holds the chapter marker write lock.</summary>
        internal static bool HoldsMarkerWriteLock
        {
            get { return Monitor.IsEntered(MarkerWriteLock); }
        }

        /// <summary>
        /// Scales Emby's built-in chapter image and BIF extraction timeout by the
        /// user configured <see cref="Options.MediaInfoExtractOptions.ImageExtractionTimeoutMultiplier"/>.
        /// </summary>

        public static int ApplyImageExtractionTimeoutMultiplier(int defaultTimeoutMs)
        {
            if (defaultTimeoutMs <= 0)
            {
                return defaultTimeoutMs;
            }

            var multiplier = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions
                .ImageExtractionTimeoutMultiplier;

            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier))
            {
                multiplier = 1.0;
            }

            multiplier = Math.Max(1.0, Math.Min(10.0, multiplier));

            var scaled = defaultTimeoutMs * multiplier;

            return scaled >= int.MaxValue ? int.MaxValue : (int)Math.Round(scaled);
        }

        public bool HasIntro(BaseItem item)
        {
            return GetMarkerChapters(item, MarkerType.IntroStart).Any();
        }

        private IEnumerable<ChapterInfo> GetMarkerChapters(BaseItem item, MarkerType markerType)
        {
            return _itemRepository.GetChapters(item.InternalId, new[] { markerType }, CancellationToken.None);
        }

        /// <summary>Replaces the intro markers of one episode with the given range.</summary>

        public long? GetIntroStart(BaseItem item)
        {
            foreach (var chapter in GetMarkerChapters(item, MarkerType.IntroStart))
            {
                return chapter.StartPositionTicks;
            }

            return null;
        }

        public long? GetIntroEnd(BaseItem item)
        {
            foreach (var chapter in GetMarkerChapters(item, MarkerType.IntroEnd))
            {
                return chapter.StartPositionTicks;
            }

            return null;
        }

        public bool HasCredits(BaseItem item)
        {
            return GetMarkerChapters(item, MarkerType.CreditsStart).Any();
        }

        public long? GetCreditsStart(BaseItem item)
        {
            foreach (var chapter in GetMarkerChapters(item, MarkerType.CreditsStart))
            {
                return chapter.StartPositionTicks;
            }

            return null;
        }

        public void UpdateIntro(Episode item, SessionInfo session, long introStartPositionTicks,
            long introEndPositionTicks)
        {
            if (introStartPositionTicks > introEndPositionTicks)
            {
                return;
            }

            foreach (var episode in FetchEpisodes(item, MarkerType.IntroEnd))
            {
                WriteIntroMarkers(episode, introStartPositionTicks, introEndPositionTicks);
            }

            _logger?.Info("Intro marker updated by " + DescribeSession(session) + " for " +
                         DescribeEpisodeLocation(item));
            var introStartTime = FormatPosition(introStartPositionTicks);
            _logger?.Info("Intro start time: " + introStartTime);
            var introEndTime = FormatPosition(introEndPositionTicks);
            _logger?.Info("Intro end time: " + introEndTime);
            _ = Plugin.NotificationApi.IntroUpdateSendNotification(item, session, introStartTime, introEndTime);
        }

        /// <summary>The name of the user who triggered the marker change.</summary>
        private static string DescribeSession(SessionInfo session)
        {
            return session.UserName;
        }

        /// <summary>The series, season and season path the episode belongs to.</summary>
        private static string DescribeEpisodeLocation(Episode item)
        {
            return item.FindSeriesName() + " - " + item.FindSeasonName() + " - " + item.Season.Path;
        }

        private void WriteIntroMarkers(BaseItem episode, long introStartPositionTicks, long introEndPositionTicks)
        {
            var chapters = _itemRepository.GetChapters(episode);

            chapters.RemoveAll(c => IntroMarkerTypes.Contains(c.MarkerType));

            chapters.Add(new ChapterInfo
            {
                Name = MarkerType.IntroStart + MarkerSuffix,
                MarkerType = MarkerType.IntroStart,
                StartPositionTicks = introStartPositionTicks
            });
            chapters.Add(new ChapterInfo
            {
                Name = MarkerType.IntroEnd + MarkerSuffix,
                MarkerType = MarkerType.IntroEnd,
                StartPositionTicks = introEndPositionTicks
            });

            SortByPosition(chapters);

            _itemRepository.SaveChapters(episode.InternalId, chapters);
        }

        /// <summary>Places the credits marker of one episode at the given distance to its end.</summary>

        internal static void SortByPosition(List<ChapterInfo> chapters)
        {
            chapters.Sort((c1, c2) => c1.StartPositionTicks.CompareTo(c2.StartPositionTicks));
        }

        /// <summary>All episodes of a season, ordered by their episode number.</summary>

        public void UpdateCredits(Episode item, SessionInfo session, long creditsDurationTicks)
        {
            foreach (var episode in FetchEpisodes(item, MarkerType.CreditsStart))
            {
                WriteCreditsMarker(episode, creditsDurationTicks);
            }

            _logger?.Info("Credits marker updated by " + DescribeSession(session) + " for " +
                         DescribeEpisodeLocation(item));
            var creditsDuration = FormatPosition(creditsDurationTicks);
            _logger?.Info("Credits duration: " + creditsDuration);
            _ = Plugin.NotificationApi.CreditsUpdateSendNotification(item, session, creditsDuration);
        }

        private void WriteCreditsMarker(BaseItem episode, long creditsDurationTicks)
        {
            if (!episode.RunTimeTicks.HasValue) return;

            var creditsStartTicks = episode.RunTimeTicks.Value - creditsDurationTicks;
            if (creditsStartTicks <= 0) return;

            var chapters = _itemRepository.GetChapters(episode);

            chapters.RemoveAll(c => c.MarkerType == MarkerType.CreditsStart);

            chapters.Add(new ChapterInfo
            {
                Name = MarkerType.CreditsStart + MarkerSuffix,
                MarkerType = MarkerType.CreditsStart,
                StartPositionTicks = creditsStartTicks
            });

            SortByPosition(chapters);

            _itemRepository.SaveChapters(episode.InternalId, chapters);
        }

        /// <summary>
        /// True when the episode still misses the marker of the given type. Markers that were
        /// written by this plugin may be replaced, markers of Emby itself may not.
        /// </summary>

        public List<BaseItem> FetchEpisodes(Episode item, MarkerType markerType)
        {
            var episodesInSeason = GetEpisodesInSeason(item.Season);

            var ordered = new List<BaseItem>();

            foreach (var episode in episodesInSeason)
            {
                if (episode.IndexNumber < item.IndexNumber)
                {
                    if (NeedsMarker(episode, markerType, false))
                    {
                        ordered.Add(episode);
                    }

                    continue;
                }

                if (episode.IndexNumber > item.IndexNumber)
                {
                    if (NeedsMarker(episode, markerType, true))
                    {
                        ordered.Add(episode);
                    }

                    continue;
                }

                if (episode.IndexNumber == item.IndexNumber)
                {
                    ordered.Add(episode);
                }
            }

            return ordered;
        }

        private bool NeedsMarker(BaseItem episode, MarkerType markerType, bool keepForeignMarkers)
        {
            if (!Plugin.LibraryApi.HasMediaInfo(episode))
            {
                QueueManager.TryEnqueueMediaInfo(episode);
                return false;
            }

            var chapters = _itemRepository.GetChapters(episode);

            if (markerType == MarkerType.IntroEnd)
            {
                var hasIntroStart = HasMarker(chapters, MarkerType.IntroStart, keepForeignMarkers);
                var hasIntroEnd = HasMarker(chapters, MarkerType.IntroEnd, keepForeignMarkers);

                return !hasIntroStart || !hasIntroEnd;
            }

            if (markerType == MarkerType.CreditsStart)
            {
                return !HasMarker(chapters, MarkerType.CreditsStart, keepForeignMarkers);
            }

            return false;
        }

        private static bool HasMarker(IEnumerable<ChapterInfo> chapters, MarkerType markerType, bool keepForeignMarkers)
        {
            if (!keepForeignMarkers)
            {
                return chapters.Any(c => c.MarkerType == markerType);
            }

            return chapters.Any(c => c.MarkerType == markerType && !MarkerPolicy.Replaceable(c));
        }

        /// <summary>
        /// The rules that decide whether an existing marker may be replaced by this plugin.
        /// Markers written by the plugin itself always may; foreign ones only when the user
        /// asked for a full reset.
        /// </summary>
        private static class MarkerPolicy
        {
            internal static bool WrittenByIntroSkip(ChapterInfo chapter)
            {
                return chapter.Name.EndsWith(MarkerSuffix);
            }

            internal static bool Replaceable(ChapterInfo chapter)
            {
                if (WrittenByIntroSkip(chapter))
                {
                    return true;
                }

                return IsIntroSkipPreferenceSelected(IntroSkipPreference.ResetAndOverwrite);
            }

            internal static bool Replaceable(ChapterInfo chapter, bool ignore)
            {
                if (ignore)
                {
                    return true;
                }

                return WrittenByIntroSkip(chapter);
            }
        }

        public void RemoveSeasonIntroCreditsMarkers(Episode item, SessionInfo session)
        {
            foreach (var episode in GetEpisodesInSeason(item.Season, item.IndexNumber))
            {
                RemoveIntroCreditsMarkers(episode);
            }

            _logger?.Info("Intro and Credits markers are cleared by " + DescribeSession(session) + " since " + item.Name +
                         " in " + DescribeEpisodeLocation(item));
        }

        public void RemoveIntroCreditsMarkers(BaseItem item)
        {
            var chapters = GetAllChapters(item);

            chapters.RemoveAll(c => SkippableMarkerTypes.Contains(c.MarkerType));

            _itemRepository.SaveChapters(item.InternalId, chapters);
        }

        public List<BaseItem> FetchClearTaskItems(List<BaseItem> clearItems)
        {
            var clearAll = !clearItems.Any();

            var candidates = clearAll ? FetchScopedEpisodes() : FetchEpisodesOfSelection(clearItems);

            var items = new List<BaseItem>();

            foreach (var item in candidates)
            {
                if (HasRemovableMarker(item, clearAll))
                {
                    items.Add(item);
                    continue;
                }

                var detectionFailure = _itemRepository.GetIntroDetectionFailureResult(item.InternalId);

                if (!string.IsNullOrEmpty(detectionFailure))
                {
                    items.Add(item);
                }
            }

            _logger?.Info("IntroSkipClear - Number of items: " + items.Count);

            return items;
        }

        private List<BaseItem> FetchScopedEpisodes()
        {
            var currentScope = Plugin.Instance.GetPluginOptions().IntroSkipOptions.LibraryScope;
            var validLibraryIds = GetValidLibraryIds(currentScope, out var scopeMalformed);

            // A corrupt scope must not silently clear markers across every library.
            if (scopeMalformed) return new List<BaseItem>();

            var libraries = _libraryManager.GetVirtualFolders()
                .Where(f => IsLibraryInScope(f, validLibraryIds))
                .ToList();

            var libraryNames = string.Join(", ", libraries.Select(l => l.Name));
            var scopeText = validLibraryIds.Any() ? libraryNames : "ALL";

            _logger?.Info("IntroSkipClear - LibraryScope: " + scopeText);

            var query = NewEpisodeQuery();
            query.PathStartsWithAny = PlaySessionMonitor.LibraryPathsInScope.ToArray();

            return _libraryManager.GetItemList(query).ToList();
        }

        /// <summary>Every episode of the series and seasons the user picked.</summary>

        private List<BaseItem> FetchEpisodesOfSelection(List<BaseItem> clearItems)
        {
            var results = new List<BaseItem>();
            var query = NewEpisodeQuery();

            foreach (var item in clearItems)
            {
                switch (item)
                {
                    case Series series:
                        query.SeriesPresentationUniqueKey = series.PresentationUniqueKey;
                        query.ParentWithPresentationUniqueKey = null;

                        results.AddRange(_libraryManager.GetItemList(query));

                        _logger?.Info(
                            "IntroSkipClear - " + series.Name + " (" + series.InternalId + ") - " +
                            series.ContainingFolderPath);
                        break;

                    case Season season:
                        query.ParentWithPresentationUniqueKey = season.PresentationUniqueKey;
                        query.SeriesPresentationUniqueKey = null;

                        results.AddRange(_libraryManager.GetItemList(query));

                        _logger?.Info(
                            $"IntroSkipClear - {season.SeriesName} - {season.Name} ({season.InternalId}) - {season.ContainingFolderPath}");
                        break;
                }
            }

            return DedupeById(results);
        }

        /// <summary>Keeps the first occurrence of every internal id.</summary>
        private static List<BaseItem> DedupeById(IEnumerable<BaseItem> items)
        {
            var seen = new HashSet<long>();
            var deduped = new List<BaseItem>();

            foreach (var item in items)
            {
                if (seen.Add(item.InternalId)) deduped.Add(item);
            }

            return deduped;
        }

        /// <summary>The first chapter that carries the given marker type, or null.</summary>
        private static ChapterInfo FindMarker(IEnumerable<ChapterInfo> chapters, MarkerType markerType)
        {
            foreach (var chapter in chapters)
            {
                if (chapter.MarkerType == markerType) return chapter;
            }

            return null;
        }

        /// <summary>True when the item carries a marker the clear run is allowed to remove.</summary>

        private bool HasRemovableMarker(BaseItem item, bool clearAll)
        {
            var chapters = _itemRepository.GetChapters(item);

            if (chapters == null || !chapters.Any()) return false;

            return chapters.Any(c =>
                SkippableMarkerTypes.Contains(c.MarkerType) && MarkerPolicy.Replaceable(c, !clearAll));
        }

        /// <summary>True when the episode carries an intro or credits marker of this plugin.</summary>

        public bool SeasonHasIntroCredits(Episode item)
        {
            var hasEpisodeNumber = item.IndexNumber.HasValue;
            var belongsToSeason = item.ParentIndexNumber > 0;

            if (!hasEpisodeNumber || !belongsToSeason)
            {
                return false;
            }

            return GetEpisodesInSeason(item.Season).Any(HasIntroOrCreditsMarker);
        }

        private bool HasIntroOrCreditsMarker(BaseItem episode)
        {
            var chapters = _itemRepository.GetChapters(episode);

            if (chapters == null || !chapters.Any()) return false;

            return HasIntroMarkers(chapters) || HasCreditsMarker(chapters);
        }

        private static bool HasIntroMarkers(IEnumerable<ChapterInfo> chapters)
        {
            var hasIntroStart = chapters.Any(c => c.MarkerType == MarkerType.IntroStart && MarkerPolicy.WrittenByIntroSkip(c));
            var hasIntroEnd = chapters.Any(c => c.MarkerType == MarkerType.IntroEnd && MarkerPolicy.WrittenByIntroSkip(c));

            return hasIntroStart && hasIntroEnd;
        }

        private static bool HasCreditsMarker(IEnumerable<ChapterInfo> chapters)
        {
            return chapters.Any(c => c.MarkerType == MarkerType.CreditsStart && MarkerPolicy.WrittenByIntroSkip(c));
        }

        /// <summary>Copies the intro markers of one episode to the episodes of the same season.</summary>

        public List<Episode> SeasonHasIntroCredits(List<Episode> episodes)
        {
            var episodesInScope = episodes.Where(Plugin.PlaySessionMonitor.IsLibraryInScope).ToList();

            // Built once: the query result below can hold every episode of every season in scope,
            // so re-projecting episodesInScope into a list for each of them was quadratic.
            var groupedByParent = LoadPeerEpisodesByParent(DistinctParentIds(episodesInScope),
                ToIdSet(episodesInScope));

            var resultEpisodes = new List<Episode>();

            foreach (var parent in groupedByParent)
            {
                if (!parent.Any(HasIntroOrCreditsMarker)) continue;

                resultEpisodes.AddRange(episodesInScope.Where(e => e.ParentId == parent.Key));
            }

            return resultEpisodes;
        }

        public void PopulateIntroCredits(List<Episode> incomingEpisodes)
        {
            var incomingIds = incomingEpisodes.Select(e => e.InternalId).ToArray();

            var episodes = _libraryManager.GetItemList(new InternalItemsQuery { ItemIds = incomingIds });

            var groupedByParent = LoadPeerEpisodesByParent(DistinctParentIds(episodes), ToIdSet(episodes));

            foreach (var parent in groupedByParent)
            {
                var lastMarkers = FindLastMarkers(parent);

                if (lastMarkers.Intro != null)
                {
                    CopyIntroMarkers(lastMarkers.Intro, episodes, parent.Key);
                }

                if (lastMarkers.Credits?.RunTimeTicks != null)
                {
                    CopyCreditsMarker(lastMarkers.Credits, episodes, parent.Key);
                }
            }
        }

        /// <summary>Renders a position as the hh:mm:ss.fff text the log messages use.</summary>
        private static string FormatPosition(long positionTicks)
        {
            return new TimeSpan(positionTicks).ToString(@"hh\:mm\:ss\.fff");
        }

        /// <summary>All chapters of one item, whatever marker type they carry.</summary>
        private List<ChapterInfo> GetAllChapters(BaseItem item)
        {
            return _itemRepository.GetChapters(item);
        }

        /// <summary>The internal ids of the given items, for quick lookups.</summary>
        /// <summary>Parent ids of the given items, one entry per parent, in first-seen order.</summary>
        private static long[] DistinctParentIds(IEnumerable<BaseItem> items)
        {
            var parentIds = new List<long>();
            var seen = new HashSet<long>();

            foreach (var item in items)
            {
                if (seen.Add(item.ParentId)) parentIds.Add(item.ParentId);
            }

            return parentIds.ToArray();
        }

        /// <summary>
        /// The episodes of the given seasons that are not in the excluded set, grouped by season.
        /// </summary>
        private IEnumerable<IGrouping<long, Episode>> LoadPeerEpisodesByParent(long[] parentIds,
            HashSet<long> excludedIds)
        {
            return _libraryManager.GetItemList(NewEpisodeQueryOfParents(parentIds))
                .OfType<Episode>()
                .Where(episode => !excludedIds.Contains(episode.InternalId))
                .GroupBy(episode => episode.ParentId);
        }

        private static HashSet<long> ToIdSet(IEnumerable<BaseItem> items)
        {
            var ids = new HashSet<long>();

            foreach (var item in items)
            {
                ids.Add(item.InternalId);
            }

            return ids;
        }

        /// <summary>The given episodes, newest first.</summary>
        private static IEnumerable<Episode> ReverseEpisodes(IEnumerable<Episode> episodes)
        {
            var reversed = new List<Episode>(episodes);
            reversed.Reverse();

            return reversed;
        }

        /// <summary>True when the virtual folder is a tv library the scope covers.</summary>
        private static bool IsLibraryInScope(VirtualFolderInfo folder, ICollection<string> validLibraryIds)
        {
            var isTvLibrary = folder.CollectionType == CollectionType.TvShows.ToString() || folder.CollectionType is null;

            return isTvLibrary && (!validLibraryIds.Any() || validLibraryIds.Contains(folder.Id));
        }

        /// <summary>The last episode of a season that carries intro and credits markers.</summary>
        private (Episode Intro, Episode Credits) FindLastMarkers(IEnumerable<Episode> parent)
        {
            Episode intro = null;
            Episode credits = null;

            foreach (var episode in ReverseEpisodes(parent))
            {
                var chapters = GetAllChapters(episode);

                if (intro == null && HasIntroMarkers(chapters))
                {
                    intro = episode;
                }

                if (credits == null && episode.RunTimeTicks.HasValue && HasCreditsMarker(chapters))
                {
                    credits = episode;
                }

                if (intro != null && credits != null)
                {
                    break;
                }
            }

            return (intro, credits);
        }

        /// <summary>The chapters of one item that carry the given marker type.</summary>

        private void CopyIntroMarkers(Episode source, BaseItem[] episodes, long parentId)
        {
            var introChapters = _itemRepository.GetChapters(source);
            var introStart = FindMarker(introChapters, MarkerType.IntroStart);
            var introEnd = FindMarker(introChapters, MarkerType.IntroEnd);

            if (introStart == null || introEnd == null) return;

            foreach (var episode in episodes)
            {
                if (episode.ParentId != parentId || !episode.IndexNumber.HasValue) continue;

                var chapters = _itemRepository.GetChapters(episode);

                chapters.Add(introStart);
                chapters.Add(introEnd);

                SortByPosition(chapters);

                _itemRepository.SaveChapters(episode.InternalId, chapters);
                _logger?.Info("Intro marker updated for " + episode.Path);
            }
        }

        /// <summary>Copies the credits marker of one episode to the episodes of the same season.</summary>

        private void CopyCreditsMarker(Episode source, BaseItem[] episodes, long parentId)
        {
            var sourceChapters = _itemRepository.GetChapters(source);

            ChapterInfo sourceCreditsStart = null;

            foreach (var chapter in sourceChapters)
            {
                if (chapter.MarkerType == MarkerType.CreditsStart)
                {
                    sourceCreditsStart = chapter;
                    break;
                }
            }

            if (sourceCreditsStart == null) return;

            var creditsDurationTicks = source.RunTimeTicks.Value - sourceCreditsStart.StartPositionTicks;
            if (creditsDurationTicks <= 0) return;

            foreach (var episode in episodes.Where(e => e.ParentId == parentId && e.IndexNumber.HasValue))
            {
                if (!episode.RunTimeTicks.HasValue) continue;

                var creditsStartTicks = episode.RunTimeTicks.Value - creditsDurationTicks;
                if (creditsStartTicks <= 0) continue;

                var chapters = _itemRepository.GetChapters(episode);
                chapters.Add(new ChapterInfo
                {
                    Name = MarkerType.CreditsStart + MarkerSuffix,
                    MarkerType = MarkerType.CreditsStart,
                    StartPositionTicks = creditsStartTicks
                });

                SortByPosition(chapters);

                _itemRepository.SaveChapters(episode.InternalId, chapters);
                _logger?.Info("Credits marker updated for " + episode.Path);
            }
        }

        private static BaseItem[] GetEpisodesInSeason(Season season, int? minIndexNumber = null)
        {
            var query = NewEpisodeQuery();
            query.MinIndexNumber = minIndexNumber ?? 1;
            query.OrderBy = new (string, SortOrder)[] { (ItemSortBy.IndexNumber, SortOrder.Ascending) };

            return season.GetEpisodes(query).Items;
        }

        /// <summary>A query that matches every episode that has a file behind it.</summary>

        private static InternalItemsQuery NewEpisodeQuery()
        {
            var query = new InternalItemsQuery();

            query.IncludeItemTypes = new[] { nameof(Episode) };
            query.HasPath = true;
            query.MediaTypes = new[] { MediaType.Video };

            return query;
        }

        /// <summary>A query that matches every episode of the given seasons.</summary>

        private static InternalItemsQuery NewEpisodeQueryOfParents(long[] parentIds)
        {
            var query = NewEpisodeQuery();
            query.ParentIds = parentIds;
            query.HasIndexNumber = true;

            return query;
        }

        /// <summary>Every episode of the libraries the intro skip scope covers.</summary>
    }
}
