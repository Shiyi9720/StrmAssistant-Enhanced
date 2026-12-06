using System;
using MediaBrowser.Controller.Entities;
using System.Collections.Generic;
using System.Collections.Concurrent;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Entities.TV;
using System.Linq;
using MediaBrowser.Model.Logging;
using System.Threading;
using MediaBrowser.Controller.Library;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using StrmAssistant.Common;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Querying;

namespace StrmAssistant.IntroSkip
{
    public class PlaySessionMonitor
    {
        private const string UpdateFailureLogKey = "PlaySessionMonitor IntroUpdate";

        private static readonly TimeSpan MarkerUpdateInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan UpdateFailureLogInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan AbandonedSessionAge = TimeSpan.FromHours(2);
        private static readonly TimeSpan StaleMarkerAge = TimeSpan.FromHours(1);
        private static readonly TimeSpan StaleCleanupPeriod = TimeSpan.FromMinutes(30);
        private static readonly char[] ScopeListSeparators = { ',', ';' };
        private static readonly char[] DescriptionSeparators = { ',' };

        private readonly ILogger _logger;
        private readonly IUserDataManager _userDataManager;
        private readonly ILibraryManager _libraryManager;
        private readonly ISessionManager _sessionManager;
        private readonly IUserManager _userManager;

        private readonly ConcurrentDictionary<string, PlaySessionData> _playSessionData;
        private readonly ConcurrentDictionary<Episode, Task> _ongoingIntroUpdates;
        private readonly ConcurrentDictionary<Episode, Task> _ongoingCreditsUpdates;
        private readonly ConcurrentDictionary<Episode, DateTime> _lastIntroUpdateTimes;
        private readonly ConcurrentDictionary<Episode, DateTime> _lastCreditsUpdateTimes;
        private readonly object _introLock;
        private readonly object _creditsLock;

        // Replaced wholesale on refresh and read concurrently; volatile for visibility.
        public static User[] UsersInScope;
        public static volatile List<string> LibraryPathsInScope;
        public static HashSet<string> ClientsInScope;

        private Timer _staleCleanupTimer;

        public PlaySessionMonitor(ILibraryManager libraryManager, IUserManager userManager,
            IUserDataManager userDataManager, ISessionManager sessionManager)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _sessionManager = sessionManager;
            _logger = Plugin.Instance.Logger;

            _playSessionData = new ConcurrentDictionary<string, PlaySessionData>();
            _ongoingIntroUpdates = new ConcurrentDictionary<Episode, Task>();
            _ongoingCreditsUpdates = new ConcurrentDictionary<Episode, Task>();
            _lastIntroUpdateTimes = new ConcurrentDictionary<Episode, DateTime>();
            _lastCreditsUpdateTimes = new ConcurrentDictionary<Episode, DateTime>();
            _introLock = new object();
            _creditsLock = new object();

            UpdateLibraryPathsInScope();
            UpdateClientInScope();
            UpdateUsersInScope();
        }

        public void UpdateLibraryPathsInScope()
        {
            LibraryPathsInScope = LibraryScopeResolver.ResolveScopePaths(_libraryManager,
                Plugin.Instance.GetPluginOptions().IntroSkipOptions.LibraryScope, AcceptsTvLibrary);
        }

        private static bool AcceptsTvLibrary(VirtualFolderInfo folder)
        {
            if (folder.CollectionType is null) return true;

            return folder.CollectionType == CollectionType.TvShows.ToString();
        }

        public void UpdateUsersInScope()
        {
            // Emby 的用户 Id 是 GUID 字符串，不是数字；这里按字符串比较，
            // 并且绝不因为配置里出现非数字内容而抛异常（否则插件整个起不来）。
            var options = Plugin.Instance.GetPluginOptions();
            var scopeIds = SplitUserScope(options.IntroSkipOptions.UserScope);

            if (scopeIds.Length == 0)
            {
                UsersInScope = Array.Empty<User>();
                return;
            }

            var enabledUsers = _userManager.GetUserList(new UserQuery { IsDisabled = false });
            UsersInScope = PickUsersById(enabledUsers, scopeIds);
        }

        private static string[] SplitUserScope(string rawScope)
        {
            if (rawScope is null) return Array.Empty<string>();

            var parts = rawScope.Split(ScopeListSeparators, StringSplitOptions.RemoveEmptyEntries);
            var ids = new List<string>(parts.Length);

            foreach (var part in parts)
            {
                var candidate = part.Trim();
                if (candidate.Length > 0)
                {
                    ids.Add(candidate);
                }
            }

            return ids.ToArray();
        }

        private static User[] PickUsersById(User[] candidates, string[] scopeIds)
        {
            var picked = new List<User>();

            foreach (var candidate in candidates)
            {
                if (MatchesAnyUserId(candidate, scopeIds))
                {
                    picked.Add(candidate);
                }
            }

            return picked.ToArray();
        }

        private static bool MatchesAnyUserId(User user, string[] scopeIds)
        {
            var publicId = user.Id.ToString();
            var internalId = user.InternalId.ToString();

            foreach (var scopeId in scopeIds)
            {
                if (string.Equals(scopeId, publicId, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(scopeId, internalId, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        public void UpdateClientInScope()
        {
            var introOptions = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            var entries = introOptions.ClientScope.Split(ScopeListSeparators,
                StringSplitOptions.RemoveEmptyEntries);
            var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                clients.Add(entry.Trim());
            }

            ClientsInScope = clients;
        }

        public void Initialize()
        {
            Dispose();

            var sessionEvents = _sessionManager;
            sessionEvents.PlaybackStart += OnPlaybackStart;
            sessionEvents.PlaybackProgress += OnPlaybackProgress;
            sessionEvents.PlaybackStopped += OnPlaybackStopped;

            _staleCleanupTimer = new Timer(_ => PruneStaleEntries(), null, StaleCleanupPeriod,
                StaleCleanupPeriod);

            var introOptions = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            if (!introOptions.EnableIntroSkip) return;

            // The worker is owned by QueueManager so it can be supervised/restarted after
            // repeated batch failures; it starts only once and survives re-initialisation.
            if (QueueManager.IntroSkipProcessTask is null)
            {
                QueueManager.IntroSkipItemQueue.Clear();
            }

            QueueManager.EnsureIntroSkipProcessTaskStarted();
        }

        private void OnPlaybackStart(object origin, PlaybackProgressEventArgs e)
        {
            if (!IsStartableEpisode(e)) return;

            var introOptions = Plugin.Instance.GetPluginOptions().IntroSkipOptions;

            _logger?.Info("IntroSkip - Client Name: " + e.ClientName);
            _logger?.Info("IntroSkip - Allowed Clients: " + introOptions.ClientScope);

            var libraryScopeText = DescribeScope(introOptions.LibraryScope,
                id => introOptions.LibraryList.FirstOrDefault(choice => choice.Value == id)?.Name);
            _logger?.Info("IntroSkip - LibraryScope is set to {0}",
                string.IsNullOrEmpty(libraryScopeText) ? "ALL" : libraryScopeText);

            var userScopeText = DescribeScope(introOptions.UserScope,
                id => introOptions.UserList.FirstOrDefault(choice => choice.Value == id)?.Name);
            _logger?.Info("IntroSkip - UserScope is set to {0}",
                string.IsNullOrEmpty(userScopeText) ? "ALL" : userScopeText);

            ForgetPlaySession(e.PlaySessionId);
            var sessionData = GetPlaySessionData(e);
            if (sessionData is null)
            {
                _logger?.Info("IntroSkip - No detection as not in scope");
                return;
            }

            var startPositionTicks = e.PlaybackPositionTicks.Value;
            sessionData.PlaybackStartTicks = startPositionTicks;
            sessionData.PreviousPositionTicks = startPositionTicks;
            sessionData.PreviousEventTime = DateTime.UtcNow;

            if (sessionData.NoDetectionButReset)
            {
                _logger?.Info("IntroSkip - No detection but allows pause to reset");
                return;
            }

            if (sessionData.IntroStart.HasValue && sessionData.CreditsStart.HasValue)
            {
                _logger?.Info("IntroSkip - Intro marker and Credits marker already exist");
                return;
            }

            _logger?.Info("Playback start time: " + FormatPlaybackPosition(sessionData.PlaybackStartTicks));
            _logger?.Info("IntroSkip - Detection Started");
            _logger?.Info("IntroSkip - Intro marker is " + MarkerAvailability(sessionData.IntroStart));
            _logger?.Info("IntroSkip - Credits marker is " + MarkerAvailability(sessionData.CreditsStart));
        }

        private static bool IsStartableEpisode(PlaybackProgressEventArgs e)
        {
            var item = e.Item;
            if (!(item is Episode episode)) return false;
            if (!e.PlaybackPositionTicks.HasValue) return false;
            if (!episode.IndexNumber.HasValue) return false;

            return episode.ParentIndexNumber > 0;
        }

        private static string DescribeScope(string rawScope, Func<string, string> resolveName)
        {
            if (rawScope is null) return string.Empty;

            var ids = rawScope.Split(DescriptionSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length == 0) return string.Empty;

            var names = new List<string>(ids.Length);
            foreach (var id in ids)
            {
                names.Add(resolveName(id));
            }

            return string.Join(", ", names);
        }

        private static string MarkerAvailability(long? markerTicks)
        {
            return markerTicks.HasValue ? "available" : "not available";
        }

        private static string FormatPlaybackPosition(long ticks)
        {
            return new TimeSpan(ticks).ToString(@"hh\:mm\:ss\.fff");
        }

        private void OnPlaybackProgress(object origin, PlaybackProgressEventArgs e)
        {
            if (!WorthTracking(e)) return;

            var episode = (Episode)e.Item;
            var sessionData = GetPlaySessionData(e);
            if (sessionData is null) return;

            var (currentPositionTicks, currentEventTime) = ReadProgressPoint(e);
            var introStart = sessionData.IntroStart;
            var introEnd = sessionData.IntroEnd;
            var creditsStart = sessionData.CreditsStart;

            switch (e.EventName)
            {
                case ProgressEvent.TimeUpdate:
                    if (!sessionData.NoDetectionButReset && !introEnd.HasValue)
                    {
                        TrackPositionMovement(episode, e.Session, sessionData, currentPositionTicks,
                            currentEventTime);
                    }

                    return;

                case ProgressEvent.Pause:
                    sessionData.LastPauseEventTime = currentEventTime;
                    return;

                case ProgressEvent.PlaybackRateChange:
                    sessionData.LastPlaybackRateChangeEventTime = currentEventTime;
                    return;

                default:
                    HandleResumeAfterPause(episode, e.Session, sessionData, currentPositionTicks,
                        currentEventTime, introStart, introEnd, creditsStart);
                    return;
            }
        }

        /// <summary>The playback position and wall-clock time of one progress event.</summary>
        private static (long PositionTicks, DateTime EventTime) ReadProgressPoint(PlaybackProgressEventArgs e)
        {
            return (e.PlaybackPositionTicks.Value, DateTime.UtcNow);
        }

        /// <summary>
        /// The pre-filter for playback progress notifications: only episodes whose position is
        /// known and non-zero reach the tracking logic.
        /// </summary>
        private static bool WorthTracking(PlaybackProgressEventArgs e)
        {
            if (!(e.Item is Episode)) return false;
            if (!IsTrackedProgressEvent(e.EventName)) return false;
            if (!e.PlaybackPositionTicks.HasValue) return false;

            return e.PlaybackPositionTicks.Value != 0;
        }

        private static bool IsTrackedProgressEvent(ProgressEvent eventName)
        {
            switch (eventName)
            {
                case ProgressEvent.TimeUpdate:
                case ProgressEvent.Unpause:
                case ProgressEvent.PlaybackRateChange:
                case ProgressEvent.Pause:
                    return true;
                default:
                    return false;
            }
        }

        private void TrackPositionMovement(Episode episode, SessionInfo sessionInfo, PlaySessionData sessionData,
            long currentPositionTicks, DateTime currentEventTime)
        {
            var wallClockGap = PlaybackGapSeconds(sessionData, currentEventTime);
            var seekDistance = PositionTravelledSeconds(sessionData, currentPositionTicks);
            var jumpAmountSeconds = Math.Abs(seekDistance) - wallClockGap;
            var introLimitNotReached = currentPositionTicks < sessionData.MaxIntroDurationTicks;

            if (jumpAmountSeconds > 5 && introLimitNotReached)
            {
                LogPositionJump(sessionInfo, seekDistance, jumpAmountSeconds);
                RememberFirstJump(sessionData, seekDistance);

                var jumpTargetText = FormatPlaybackPosition(currentPositionTicks);
                sessionData.LastJumpPositionTicks = currentPositionTicks;
                _logger?.Info("Last jump to time: " + jumpTargetText);
            }

            if (currentPositionTicks >= sessionData.MaxIntroDurationTicks &&
                sessionData.LastJumpPositionTicks.HasValue)
            {
                UpdateIntroTask(episode, sessionInfo, sessionData,
                    IntroRefreshStartTicks(sessionData), sessionData.LastJumpPositionTicks.Value);
            }

            sessionData.PreviousPositionTicks = currentPositionTicks;
            sessionData.PreviousEventTime = currentEventTime;
        }

        /// <summary>Seconds of wall-clock time between the previous and current event.</summary>
        private static double PlaybackGapSeconds(PlaySessionData sessionData, DateTime currentEventTime)
        {
            return (currentEventTime - sessionData.PreviousEventTime).TotalSeconds;
        }

        /// <summary>
        /// Signed distance the playhead travelled since the previous event, in seconds.
        /// </summary>
        private static double PositionTravelledSeconds(PlaySessionData sessionData, long currentPositionTicks)
        {
            return TimeSpan.FromTicks(currentPositionTicks - sessionData.PreviousPositionTicks).TotalSeconds;
        }

        private void LogPositionJump(SessionInfo sessionInfo, double positionDeltaSeconds,
            double jumpAmountSeconds)
        {
            var template = positionDeltaSeconds > 0
                ? "Fast-forward {0} seconds by {1}."
                : "Rewind {0} seconds by {1}.";

            _logger?.Info(template, jumpAmountSeconds, sessionInfo.UserName);
        }

        private void RememberFirstJump(PlaySessionData sessionData, double positionDeltaSeconds)
        {
            if (sessionData.FirstJumpPositionTicks.HasValue) return;
            if (TimeSpan.FromTicks(sessionData.PlaybackStartTicks).TotalSeconds >= 5) return;
            if (positionDeltaSeconds <= 0) return;

            var firstJumpTicks = sessionData.PreviousPositionTicks;
            sessionData.FirstJumpPositionTicks = firstJumpTicks;

            if (firstJumpTicks <= sessionData.MinOpeningPlotDurationTicks) return;

            _logger?.Info("First jump start time: " + FormatPlaybackPosition(firstJumpTicks));
            sessionData.AddMaxIntroDurationTicks(firstJumpTicks);

            var extendedIntroLimit = new TimeSpan(sessionData.MaxIntroDurationTicks);
            _logger?.Info("MaxIntroDurationSeconds is extended to: {0} ({1})",
                extendedIntroLimit.TotalSeconds, FormatPlaybackPosition(sessionData.MaxIntroDurationTicks));
        }

        private static long IntroRefreshStartTicks(PlaySessionData sessionData)
        {
            var firstJumpTicks = sessionData.FirstJumpPositionTicks;

            if (firstJumpTicks.HasValue &&
                firstJumpTicks.Value > sessionData.MinOpeningPlotDurationTicks)
            {
                return firstJumpTicks.Value;
            }

            return 0;
        }

        private void HandleResumeAfterPause(Episode episode, SessionInfo sessionInfo,
            PlaySessionData sessionData, long currentPositionTicks, DateTime currentEventTime,
            long? introStart, long? introEnd, long? creditsStart)
        {
            var pausedSince = sessionData.LastPauseEventTime;
            if (!pausedSince.HasValue) return;

            var pausedMilliseconds = (currentEventTime - pausedSince.Value).TotalMilliseconds;
            var quickResumeLimit = sessionData.LastPlaybackRateChangeEventTime.HasValue ? 1500d : 500d;

            if (pausedMilliseconds < quickResumeLimit)
            {
                sessionData.LastPauseEventTime = null;
                return;
            }

            var insideResumeWindow = pausedMilliseconds > 500 && pausedMilliseconds < 5000;

            if (!insideResumeWindow) return;

            if (!sessionData.NoDetectionButReset)
            {
                if (ShouldRefreshIntro(sessionData, currentPositionTicks, introStart, introEnd))
                {
                    UpdateIntroTask(episode, sessionInfo, sessionData, introStart.Value,
                        currentPositionTicks);
                }
            }
            else if (ShouldResetIntro(sessionData, currentPositionTicks, introEnd))
            {
                UpdateIntroTask(episode, sessionInfo, sessionData, 0, currentPositionTicks);
            }

            if (ShouldUpdateCredits(episode, sessionData, currentPositionTicks, creditsStart))
            {
                var runTimeTicks = episode.RunTimeTicks.Value;
                UpdateCreditsTask(episode, sessionInfo, sessionData,
                    runTimeTicks - currentPositionTicks);
            }
        }

        private static double DistanceFromTicksInMilliseconds(long firstTicks, long secondTicks)
        {
            return Math.Abs(TimeSpan.FromTicks(firstTicks - secondTicks).TotalMilliseconds);
        }

        private static bool ShouldRefreshIntro(PlaySessionData sessionData, long currentPositionTicks,
            long? introStart, long? introEnd)
        {
            if (!introStart.HasValue) return false;
            if (introStart.Value >= currentPositionTicks) return false;
            if (!introEnd.HasValue) return false;
            if (currentPositionTicks >= Math.Max(sessionData.MaxIntroDurationTicks, introEnd.Value))
                return false;

            var distanceFromIntroEnd =
                DistanceFromTicksInMilliseconds(currentPositionTicks, introEnd.Value);
            var requiredDistance = sessionData.LastPlaybackRateChangeEventTime.HasValue ? 500d : 0d;

            return distanceFromIntroEnd > requiredDistance;
        }

        private static bool ShouldResetIntro(PlaySessionData sessionData, long currentPositionTicks,
            long? introEnd)
        {
            if (currentPositionTicks >= sessionData.MaxIntroDurationTicks) return false;
            if (!introEnd.HasValue) return true;

            var distanceFromIntroEnd =
                DistanceFromTicksInMilliseconds(currentPositionTicks, introEnd.Value);
            var requiredDistance = sessionData.LastPlaybackRateChangeEventTime.HasValue ? 500d : 0d;

            return distanceFromIntroEnd > requiredDistance;
        }

        private static bool ShouldUpdateCredits(Episode episode, PlaySessionData sessionData,
            long currentPositionTicks, long? creditsStart)
        {
            var runTimeTicks = episode.RunTimeTicks;
            if (!runTimeTicks.HasValue) return false;
            if (currentPositionTicks <= runTimeTicks.Value - sessionData.MaxCreditsDurationTicks)
                return false;
            if (!creditsStart.HasValue && !sessionData.NoDetectionButReset) return false;

            return runTimeTicks.Value > currentPositionTicks;
        }

        private void OnPlaybackStopped(object origin, PlaybackStopEventArgs e)
        {
            var item = e.Item;
            if (!(item is Episode episode)) return;
            if (!e.PlaybackPositionTicks.HasValue) return;
            if (!episode.RunTimeTicks.HasValue) return;

            AutoMarkPreviousEpisodesPlayed(episode, e);

            var sessionData = GetPlaySessionData(e);
            if (sessionData is null) return;

            if (!sessionData.CreditsStart.HasValue)
            {
                TryUpdateCreditsOnStop(episode, e.Session, sessionData, e.PlaybackPositionTicks.Value);
            }

            ForgetPlaySession(e.PlaySessionId);
            DropEpisodeUpdateTimestamps(episode);
        }

        private void TryUpdateCreditsOnStop(Episode episode, SessionInfo sessionInfo,
            PlaySessionData sessionData, long stopPositionTicks)
        {
            var runTimeTicks = episode.RunTimeTicks.Value;

            if (stopPositionTicks <= runTimeTicks - sessionData.MaxCreditsDurationTicks) return;
            if (runTimeTicks <= stopPositionTicks) return;

            UpdateCreditsTask(episode, sessionInfo, sessionData, runTimeTicks - stopPositionTicks);
        }

        private void AutoMarkPreviousEpisodesPlayed(Episode episode, PlaybackStopEventArgs e)
        {
            if (!Plugin.Instance.GetPluginOptions().ExperienceEnhanceOptions.AutoMarkPreviousEpisodesPlayed)
                return;
            if (!episode.IndexNumber.HasValue) return;
            if (!(episode.ParentIndexNumber > 0)) return;
            if (episode.Season is null) return;

            var positionTicks = e.PlaybackPositionTicks.GetValueOrDefault();
            var runTimeTicks = episode.RunTimeTicks.GetValueOrDefault();

            if (runTimeTicks <= 0) return;
            if (positionTicks * 10 < runTimeTicks * 9) return;

            var userId = e.Session.UserInternalId;
            var currentIndex = episode.IndexNumber.Value;
            var seriesName = episode.SeriesName;
            var seasonName = episode.Season.Name;
            var episodeName = episode.Name;

            Task.Run(() =>
            {
                try
                {
                    MarkEarlierEpisodesPlayed(userId, episode, currentIndex, seriesName, seasonName,
                        episodeName);
                }
                catch (Exception ex)
                {
                    _logger?.Error("AutoMarkPreviousEpisodes - Failed: " + ex.Message + Environment.NewLine +
                                   ex.StackTrace);
                }
            });
        }

        private void MarkEarlierEpisodesPlayed(long userId, Episode episode, int currentIndex,
            string seriesName, string seasonName, string episodeName)
        {
            var user = _userManager.GetUserById(userId);
            if (user is null) return;

            var earlierEpisodes = FindEarlierEpisodes(episode, currentIndex);
            var marked = 0;

            foreach (var earlierEpisode in earlierEpisodes)
            {
                if (TryMarkEpisodePlayed(user, earlierEpisode))
                {
                    marked++;
                }
            }

            if (marked > 0)
            {
                _logger?.Info(
                    $"AutoMarkPreviousEpisodes - {seriesName} - {seasonName} - Marked {marked} previous episode(s) as played before {episodeName}");
            }
        }

        private static List<Episode> FindEarlierEpisodes(Episode episode, int currentIndex)
        {
            var query = new InternalItemsQuery();
            query.MediaTypes = new[] { MediaType.Video };
            query.IncludeItemTypes = new[] { nameof(Episode) };
            query.HasPath = true;
            query.OrderBy = new[] { (ItemSortBy.IndexNumber, SortOrder.Ascending) };

            var earlierEpisodes = new List<Episode>();
            var seasonItems = episode.Season.GetEpisodes(query).Items;

            foreach (var previous in seasonItems.OfType<Episode>())
            {
                if (!previous.IndexNumber.HasValue) continue;
                if (previous.IndexNumber.Value >= currentIndex) continue;

                earlierEpisodes.Add(previous);
            }

            return earlierEpisodes;
        }

        private bool TryMarkEpisodePlayed(User user, Episode episode)
        {
            var userData = _userDataManager.GetUserData(user, episode);

            if (userData is null) return false;
            if (userData.Played) return false;
            if (userData.PlaybackPositionTicks <= 0) return false;

            userData.Played = true;
            userData.PlayCount = Math.Max(1, userData.PlayCount);
            userData.PlaybackPositionTicks = 0;
            userData.LastPlayedDate = DateTimeOffset.UtcNow;
            _userDataManager.SaveUserData(user, episode, userData, UserDataSaveReason.TogglePlayed,
                CancellationToken.None);

            return true;
        }

        private void ForgetPlaySession(string playSessionId)
        {
            _playSessionData.TryRemove(playSessionId, out _);
        }

        private void DropEpisodeUpdateTimestamps(Episode episode)
        {
            _lastIntroUpdateTimes.TryRemove(episode, out var removedIntroTimestamp);
            _lastCreditsUpdateTimes.TryRemove(episode, out var removedCreditsTimestamp);
        }

        private bool IsInDetectionScope(PlaybackProgressEventArgs e)
        {
            if (!IsLibraryInScope(e.Item)) return false;
            if (!IsUserInScope(e.Session.UserInternalId)) return false;

            return IsClientInScope(e.ClientName);
        }

        private PlaySessionData GetPlaySessionData(PlaybackProgressEventArgs e)
        {
            if (!IsInDetectionScope(e)) return null;

            var playSessionId = e.PlaySessionId;

            // Atomic get-or-add: a ContainsKey-then-index pair races with a concurrent event for
            // the same session and would replace the session's accumulated state.
            var playSessionData =
                _playSessionData.GetOrAdd(playSessionId, id => new PlaySessionData(e.Item));

            playSessionData.LastActivityTime = DateTime.UtcNow;

            return playSessionData;
        }

        /// <summary>
        /// Removes the state of sessions that stopped reporting without a PlaybackStopped event.
        /// Called by <see cref="_staleCleanupTimer"/>; entries removed here are exactly the ones the
        /// normal PlaybackStopped path would have removed.
        /// </summary>
        private void PruneStaleEntries()
        {
            try
            {
                var now = DateTime.UtcNow;

                PruneAbandonedPlaySessions(now);
                PruneOldMarkerTimestamps(_lastIntroUpdateTimes, now);
                PruneOldMarkerTimestamps(_lastCreditsUpdateTimes, now);
            }
            catch (Exception e)
            {
                _logger?.Debug("IntroSkip - Stale session cleanup failed: " + e.Message);
            }
        }

        private void PruneAbandonedPlaySessions(DateTime now)
        {
            var cutoff = now - AbandonedSessionAge;

            foreach (var entry in _playSessionData)
            {
                if (entry.Value.LastActivityTime <= cutoff)
                {
                    _playSessionData.TryRemove(entry.Key, out _);
                }
            }
        }

        private static void PruneOldMarkerTimestamps(
            ConcurrentDictionary<Episode, DateTime> updateTimes, DateTime now)
        {
            var cutoff = now - StaleMarkerAge;

            foreach (var entry in updateTimes)
            {
                if (entry.Value <= cutoff)
                {
                    updateTimes.TryRemove(entry.Key, out _);
                }
            }
        }

        public bool IsLibraryInScope(BaseItem item)
        {
            return LibraryScopeResolver.IsPathInScope(item.Path, LibraryPathsInScope);
        }

        public bool IsUserInScope(long userInternalId)
        {
            var hasScopedUsers = UsersInScope.Any();
            if (!hasScopedUsers)
                return true;

            foreach (var user in UsersInScope)
            {
                if (user.InternalId == userInternalId)
                    return true;
            }

            return false;
        }

        public bool IsClientInScope(string clientName)
        {
            foreach (var client in ClientsInScope)
            {
                if (clientName.Contains(client, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private void UpdateIntroTask(Episode episode, SessionInfo sessionInfo, PlaySessionData monitoredSession,
            long introStartTicks, long introEndTicks)
        {
            ScheduleMarkerUpdate(episode, _introLock, _ongoingIntroUpdates, _lastIntroUpdateTimes, () =>
            {
                try
                {
                    ApplyIntroUpdate(episode, sessionInfo, monitoredSession, introStartTicks,
                        introEndTicks);
                }
                catch (Exception ex)
                {
                    ReportMarkerUpdateFailure(ex);
                }
            });
        }

        private static void ApplyIntroUpdate(Episode episode, SessionInfo sessionInfo,
            PlaySessionData monitoredSession, long introStartTicks, long introEndTicks)
        {
            Plugin.ChapterApi.UpdateIntro(episode, sessionInfo, introStartTicks, introEndTicks);

            PersistIntroBounds(monitoredSession, episode);
        }

        /// <summary>Syncs the freshly written chapter markers back into the session state.</summary>
        private static void PersistIntroBounds(PlaySessionData monitoredSession, Episode episode)
        {
            monitoredSession.IntroStart = Plugin.ChapterApi.GetIntroStart(episode);
            monitoredSession.IntroEnd = Plugin.ChapterApi.GetIntroEnd(episode);
        }

        private void UpdateCreditsTask(Episode episode, SessionInfo sessionInfo, PlaySessionData monitoredSession,
            long creditsDurationTicks)
        {
            ScheduleMarkerUpdate(episode, _creditsLock, _ongoingCreditsUpdates, _lastCreditsUpdateTimes, () =>
            {
                try
                {
                    ApplyCreditsUpdate(episode, sessionInfo, monitoredSession, creditsDurationTicks);
                }
                catch (Exception ex)
                {
                    ReportMarkerUpdateFailure(ex);
                }
            });
        }

        private static void ApplyCreditsUpdate(Episode episode, SessionInfo sessionInfo,
            PlaySessionData monitoredSession, long creditsDurationTicks)
        {
            Plugin.ChapterApi.UpdateCredits(episode, sessionInfo, creditsDurationTicks);

            PersistCreditsBounds(monitoredSession, episode);
        }

        /// <summary>Syncs the freshly written credits marker back into the session state.</summary>
        private static void PersistCreditsBounds(PlaySessionData monitoredSession, Episode episode)
        {
            monitoredSession.CreditsStart = Plugin.ChapterApi.GetCreditsStart(episode);
        }

        private static void ScheduleMarkerUpdate(Episode episode, object syncRoot,
            ConcurrentDictionary<Episode, Task> runningUpdates,
            ConcurrentDictionary<Episode, DateTime> lastUpdateTimes, Action updateAction)
        {
            var now = DateTime.UtcNow;

            lock (syncRoot)
            {
                if (MarkerUpdateBlocked(episode, runningUpdates, lastUpdateTimes, now)) return;

                LaunchMarkerTask(episode, runningUpdates, lastUpdateTimes, updateAction, now);
            }
        }

        /// <summary>
        /// True when a marker write for this episode must not start right now: one is already in
        /// flight, or the last one finished too recently.
        /// </summary>
        private static bool MarkerUpdateBlocked(Episode episode,
            ConcurrentDictionary<Episode, Task> runningUpdates,
            ConcurrentDictionary<Episode, DateTime> lastUpdateTimes, DateTime now)
        {
            if (runningUpdates.ContainsKey(episode)) return true;

            if (lastUpdateTimes.TryGetValue(episode, out var lastUpdateTime) &&
                now - lastUpdateTime < MarkerUpdateInterval)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Starts the update as a tracked background task and unregisters it on completion. The
        /// caller holds the lock, so TryAdd is the registration point.
        /// </summary>
        private static void LaunchMarkerTask(Episode episode,
            ConcurrentDictionary<Episode, Task> runningUpdates,
            ConcurrentDictionary<Episode, DateTime> lastUpdateTimes, Action updateAction, DateTime now)
        {
            var task = new Task(updateAction);

            if (!runningUpdates.TryAdd(episode, task)) return;

            task.ContinueWith(t => runningUpdates.TryRemove(episode, out var ignoredUpdate),
                TaskContinuationOptions.ExecuteSynchronously);
            lastUpdateTimes[episode] = now;
            task.Start();
        }

        private void ReportMarkerUpdateFailure(Exception ex)
        {
            // Playback-driven background update; expected to fail now and then.
            if (!LogLimiter.ShouldLog(UpdateFailureLogKey, UpdateFailureLogInterval)) return;

            _logger?.Warn("IntroUpdate - Update failed: " + ex.Message + Environment.NewLine + ex.StackTrace);
        }

        public void Dispose()
        {
            var sessionEvents = _sessionManager;
            sessionEvents.PlaybackStart -= OnPlaybackStart;
            sessionEvents.PlaybackProgress -= OnPlaybackProgress;
            sessionEvents.PlaybackStopped -= OnPlaybackStopped;

            _staleCleanupTimer?.Dispose();
            _staleCleanupTimer = null;

            // Stop through the restart handshake (P1-7): a bare token cancel here loses the
            // worker when the feature is turned on again while the old task is still winding
            // down. See QueueManager.StopIntroSkipWorker.
            QueueManager.StopIntroSkipWorker();
        }
    }
}
