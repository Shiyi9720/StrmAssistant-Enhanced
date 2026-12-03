using System;
using MediaBrowser.Controller.Entities.TV;
using System.Collections.Concurrent;
using MediaBrowser.Controller.Providers;
using System.Collections.Generic;
using MediaBrowser.Model.IO;
using System.Linq;
using MediaBrowser.Model.Logging;
using System.Threading;
using MediaBrowser.Model.Tasks;
using System.Threading.Tasks;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using StrmAssistant.Common;
using StrmAssistant.Properties;

namespace StrmAssistant.ScheduledTask
{
    public class ExtractIntroFingerprintTask : IScheduledTask
    {
        private readonly IFileSystem _fileSystem;
        private readonly ITaskManager _taskManager;

        private ILogger Log => Plugin.Instance?.Logger;

        public ExtractIntroFingerprintTask(IFileSystem fileSystem, ITaskManager taskManager)
        {
            _taskManager = taskManager;
            _fileSystem = fileSystem;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            try
            {
                await RunAsync(cancellationToken, progress).ConfigureAwait(false);
            }
            finally
            {
                // Emby treats a normal return as a completed run, so the "running" flag has to
                // be cleared on cancellation and failure paths as well.
                IsRunning = false;
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Log?.Info("IntroFingerprintExtract - Scheduled Task Execute");

            if (!Plugin.Instance.GetPluginOptions().IntroSkipOptions.UnlockIntroSkip)
            {
                progress.Report(100.0);
                AnnounceIntroSkipDisabled();
                Log?.Warn("Built-in Intro Detection Enhanced is not enabled.");
                Log?.Warn("IntroFingerprintExtract - Scheduled Task Aborted");
                return;
            }

            var concurrency = Plugin.Instance.GetPluginOptions().GeneralOptions.IntroDetectionMaxConcurrentCount;
            Log?.Info("Intro Detection Max Concurrent Count: " + concurrency);
            var cooldownSeconds = CooldownSecondsFor(concurrency);
            if (cooldownSeconds.HasValue)
            {
                Log?.Info("Cooldown Duration Seconds: " + cooldownSeconds.Value);
            }

            var persistMode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;
            Log?.Info("Persist MediaInfo Mode: " + persistMode);
            var persistMediaInfo = PersistMediaInfoEnabled(persistMode);
            var mediaInfoRestoreMode = RestoreModeEnabled(persistMode);

            var fetched = Plugin.FingerprintApi.FetchIntroTaskItems();
            var episodes = new List<Episode>(fetched.Pre.Count + fetched.Post.Count);
            episodes.AddRange(fetched.Pre);
            episodes.AddRange(fetched.Post);

            var seasons = episodes.GroupBy(episode => episode.Season).ToList();
            var seasonTasks = new List<Task>(seasons.Count);
            var run = new IntroRunState(seasons.Count, episodes.Count, mediaInfoRestoreMode);

            Log?.Info($"IntroFingerprintExtract - Number of seasons: {run.TotalSeasons}");
            Log?.Info($"IntroFingerprintExtract - Number of episodes: {run.TotalEpisodes}");

            if (run.TotalEpisodes > 0)
            {
                IsRunning = true;
            }

            var directoryService = new DirectoryService(Log, _fileSystem);
            var episodeIndex = 0;
            var seasonIndex = 0;

            foreach (var seasonGroup in seasons)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                    Log?.Info("IntroFingerprintExtract - Distribution Summary - " +
                              run.Distribution.ToLogMessage());
                    return;
                }

                var seasonState = new SeasonState(seasonGroup.Key)
                {
                    Skipped = mediaInfoRestoreMode
                };

                foreach (var episode in seasonGroup)
                {
                    if (!await TryAcquireAsync(QueueManager.FingerprintSemaphore, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        QueueManager.FingerprintSemaphore.Release();
                        Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                        return;
                    }

                    var episodeTaskIndex = ++episodeIndex;
                    seasonState.Tasks.Add(Task.Run(
                        () => ProcessEpisodeAsync(episode, episodeTaskIndex, persistMediaInfo, mediaInfoRestoreMode,
                            cooldownSeconds, directoryService, run, seasonState, cancellationToken, progress),
                        cancellationToken));
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                    return;
                }

                var season = seasonState.Season;
                var seasonProgress = CreateSeasonProgress(run, season, progress);

                var seasonTaskIndex = ++seasonIndex;
                seasonTasks.Add(Task.Run(
                    () => ProcessSeasonAsync(seasonState, mediaInfoRestoreMode, seasonProgress, run,
                        seasonTaskIndex, cancellationToken),
                    cancellationToken));
            }

            await AwaitSeasonTasksAsync(seasonTasks).ConfigureAwait(false);

            progress.Report(100.0);

            var episodeSucceeded = run.EpisodesDone - run.EpisodeSkips - run.EpisodeFailures;
            var seasonSucceeded = run.SeasonsDone - run.SeasonSkips - run.SeasonFailures;

            Log?.Info("IntroFingerprintExtract - Episodes: " +
                      ScheduledTaskFailurePolicy.Summary(episodeSucceeded, run.EpisodeFailures, run.EpisodeSkips));
            Log?.Info("IntroFingerprintExtract - Seasons: " +
                      ScheduledTaskFailurePolicy.Summary(seasonSucceeded, run.SeasonFailures, run.SeasonSkips));
            Log?.Info($"IntroFingerprintExtract - Number of seasons skipped: {run.SeasonSkips}");
            Log?.Info($"IntroFingerprintExtract - Number of episodes skipped: {run.EpisodeSkips}");
            Log?.Info("IntroFingerprintExtract - Distribution Summary - " + run.Distribution.ToLogMessage());

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("IntroFingerprintExtract episodes",
                    episodeSucceeded, run.EpisodeFailures, run.EpisodeSkips);
                ScheduledTaskFailurePolicy.ThrowIfFailed("IntroFingerprintExtract seasons",
                    seasonSucceeded, run.SeasonFailures, run.SeasonSkips);
            }

            Log?.Info("IntroFingerprintExtract - Scheduled Task Complete");
        }

        private async Task ProcessEpisodeAsync(Episode episode, int episodeTaskIndex, bool persistMediaInfo,
            bool mediaInfoRestoreMode, int? cooldownSeconds, IDirectoryService directoryService,
            IntroRunState run, SeasonState seasonState, CancellationToken cancellationToken,
            IProgress<double> progress)
        {
            bool? mediaInfoPrepared = null;
            Tuple<string, bool> fingerprint = null;

            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                    return;
                }

                var introRestored = false;

                if (!Plugin.LibraryApi.HasMediaInfo(episode))
                {
                    mediaInfoPrepared = await Plugin.LibraryApi
                        .OrchestrateMediaInfoProcessAsync(episode, "IntroFingerprintExtract Task", cancellationToken)
                        .ConfigureAwait(false);

                    if (!mediaInfoPrepared.HasValue)
                    {
                        if (!mediaInfoRestoreMode)
                        {
                            Log?.Info(
                                $"IntroFingerprintExtract - Episode skipped or non-existent: {episode.Name} - {episode.Path}");
                        }

                        run.NoteEpisodeSkipped();
                        seasonState.Skipped = true;
                        return;
                    }
                }
                else if (persistMediaInfo)
                {
                    introRestored = await RestoreIntroMarkerAsync(episode, directoryService).ConfigureAwait(false);
                }

                if (introRestored) return;
                if (Plugin.ChapterApi.HasIntro(episode)) return;

                if (mediaInfoRestoreMode)
                {
                    run.NoteEpisodeSkipped();
                    return;
                }

                try
                {
                    fingerprint = await Plugin.FingerprintApi
                        .CreateTitleFingerprint(episode, directoryService, cancellationToken, run.Distribution)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Emby records a failed fingerprint so later runs do not retry the episode
                    // until its file changes; mirror that before surfacing the failure.
                    Plugin.FingerprintApi.LogIntroDetectionFailure(episode);
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                {
                    Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                }
                else
                {
                    run.NoteEpisodeFailed();
                    Log?.Warn(
                        $"IntroFingerprintExtract - Episode timed out: {episode.Name} - {episode.Path}");
                }
            }
            catch (Exception e)
            {
                run.NoteEpisodeFailed();
                Log?.ErrorException($"IntroFingerprintExtract - Episode failed: {episode.Name} - {episode.Path}", e);
            }
            finally
            {
                if ((mediaInfoPrepared is true || fingerprint?.Item2 is true) && cooldownSeconds.HasValue)
                {
                    await DelayQuietlyAsync(cooldownSeconds.Value, cancellationToken).ConfigureAwait(false);
                }

                QueueManager.FingerprintSemaphore.Release();

                var episodesDone = run.NoteEpisodeProcessed();
                progress.Report(run.OverallProgressFromEpisode(episodesDone) * 100);

                if (!mediaInfoRestoreMode)
                {
                    Log?.Info(
                        $"IntroFingerprintExtract - Episode Progress {episodesDone}/{run.TotalEpisodes} - Task {episodeTaskIndex}: {episode.Path}");
                }
            }
        }

        /// <summary>
        /// Progress reporter of one season: it feeds the season fraction back into the run state
        /// and forwards the overall progress to the task.
        /// </summary>
        private static IProgress<double> CreateSeasonProgress(IntroRunState run, Season season,
            IProgress<double> progress)
        {
            return new Progress<double>(fraction =>
            {
                run.SetSeasonFraction(season, fraction);
                progress.Report(run.OverallProgressFromSeasons() * 100);
            });
        }

        /// <summary>Waits until every season worker finished.</summary>
        private static async Task AwaitSeasonTasksAsync(List<Task> seasonTasks)
        {
            await Task.WhenAll(seasonTasks).ConfigureAwait(false);
        }

        /// <summary>Reads the persisted intro marker of one episode back into the item.</summary>
        private static async Task<bool> RestoreIntroMarkerAsync(Episode episode, IDirectoryService directoryService)
        {
            return await Plugin.MediaInfoApi
                .DeserializeIntroMarker(episode, directoryService, "IntroFingerprintExtract Task")
                .ConfigureAwait(false);
        }

        /// <summary>Writes the intro markers of one season.</summary>
        private static async Task WriteSeasonMarkersAsync(Season season, CancellationToken cancellationToken,
            IProgress<double> seasonProgress)
        {
            await Plugin.FingerprintApi.UpdateIntroMarkerForSeason(season, cancellationToken, seasonProgress)
                .ConfigureAwait(false);
        }

        private async Task ProcessSeasonAsync(SeasonState seasonState, bool mediaInfoRestoreMode,
            IProgress<double> seasonProgress, IntroRunState run, int seasonTaskIndex,
            CancellationToken cancellationToken)
        {
            await Task.WhenAll(seasonState.Tasks).ConfigureAwait(false);

            var season = seasonState.Season;

            if (seasonState.Skipped)
            {
                if (!mediaInfoRestoreMode)
                {
                    Log?.Info($"IntroFingerprintExtract - Season Skipped: {season.Name} - {season.Path}");
                }

                run.NoteSeasonSkipped();
                return;
            }

            if (!await TryAcquireAsync(QueueManager.Tier2Semaphore, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                QueueManager.Tier2Semaphore.Release();
                Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                return;
            }

            try
            {
                await WriteSeasonMarkersAsync(season, cancellationToken, seasonProgress).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                {
                    Log?.Info("IntroFingerprintExtract - Scheduled Task Cancelled");
                }
                else
                {
                    run.NoteSeasonFailed();
                    Log?.Warn("IntroFingerprintExtract - Season timed out: " + season.Name + " - " + season.Path);
                }
            }
            catch (Exception e)
            {
                run.NoteSeasonFailed();
                Log?.ErrorException("IntroFingerprintExtract - Season failed: " + season.Name + " - " + season.Path, e);
            }
            finally
            {
                QueueManager.Tier2Semaphore.Release();

                run.DropSeasonFraction(season);
                var seasonsDone = run.NoteSeasonProcessed();

                if (!mediaInfoRestoreMode)
                {
                    Log?.Info(
                        $"IntroFingerprintExtract - Season Progress {seasonsDone}/{run.TotalSeasons} - Task {seasonTaskIndex}: {season.Path}");
                }
            }
        }

        private static async Task<bool> TryAcquireAsync(AsyncSemaphore semaphore,
            CancellationToken cancellationToken)
        {
            try
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                // A cancelled wait means the run stopped accepting new items.
                return false;
            }
        }

        private static async Task DelayQuietlyAsync(int seconds, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(seconds * 1000, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A cancelled cooldown simply ends the run; the item itself already completed.
            }
        }

        private static int? CooldownSecondsFor(int concurrency)
        {
            if (concurrency != 1)
            {
                return null;
            }

            return Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds;
        }

        private static bool PersistMediaInfoEnabled(string persistMode)
        {
            return !string.Equals(persistMode, PersistMediaInfoOption.None.ToString(), StringComparison.Ordinal);
        }

        private static bool RestoreModeEnabled(string persistMode)
        {
            return string.Equals(persistMode, PersistMediaInfoOption.Restore.ToString(), StringComparison.Ordinal);
        }

        private static void AnnounceIntroSkipDisabled()
        {
            var taskTitle = Resources.PluginOptions_EditorTitle_Strm_Assistant;
            var message = Resources.IntroDetectionEnhancedNotEnabled;
            _ = Plugin.NotificationApi.SendMessageToAdmins("[" + taskTitle + "] " + message, 10000);
        }

        private sealed class SeasonState
        {
            public SeasonState(Season season)
            {
                Season = season;
            }

            public Season Season { get; }

            public List<Task> Tasks { get; } = new List<Task>();

            public bool Skipped { get; set; }
        }

        private sealed class IntroRunState
        {
            private readonly ConcurrentDictionary<Season, double> _seasonFractions =
                new ConcurrentDictionary<Season, double>();

            private int _episodesDone;
            private int _seasonsDone;
            private int _episodeSkips;
            private int _seasonSkips;
            private int _episodeFailures;
            private int _seasonFailures;

            public IntroRunState(int seasonCount, int episodeCount, bool restoreMode)
            {
                TotalSeasons = seasonCount;
                TotalEpisodes = episodeCount;
                EpisodeWeight = restoreMode ? 1.0 : 0.8;
                SeasonWeight = restoreMode ? 0.0 : 0.2;
            }

            public double TotalSeasons { get; }

            public double TotalEpisodes { get; }

            public double EpisodeWeight { get; }

            public double SeasonWeight { get; }

            public DistributionStats Distribution { get; } = new DistributionStats();

            public int EpisodesDone => _episodesDone;

            public int SeasonsDone => _seasonsDone;

            public int EpisodeSkips => _episodeSkips;

            public int SeasonSkips => _seasonSkips;

            public int EpisodeFailures => _episodeFailures;

            public int SeasonFailures => _seasonFailures;

            public int NoteEpisodeProcessed()
            {
                return Interlocked.Increment(ref _episodesDone);
            }

            public int NoteSeasonProcessed()
            {
                return Interlocked.Increment(ref _seasonsDone);
            }

            public void NoteEpisodeSkipped()
            {
                Interlocked.Increment(ref _episodeSkips);
            }

            public void NoteSeasonSkipped()
            {
                Interlocked.Increment(ref _seasonSkips);
            }

            public void NoteEpisodeFailed()
            {
                Interlocked.Increment(ref _episodeFailures);
            }

            public void NoteSeasonFailed()
            {
                Interlocked.Increment(ref _seasonFailures);
            }

            public void SetSeasonFraction(Season season, double fraction)
            {
                _seasonFractions[season] = fraction;
            }

            public void DropSeasonFraction(Season season)
            {
                _seasonFractions.TryRemove(season, out _);
            }

            public double OverallProgressFromEpisode(int episodesDone)
            {
                var fractionSum = _seasonFractions.Values.Sum();
                return Blend(episodesDone, _seasonsDone, fractionSum);
            }

            public double OverallProgressFromSeasons()
            {
                var fractionSum = _seasonFractions.Values.Sum();
                return Blend(_episodesDone, _seasonsDone, fractionSum);
            }

            private double Blend(int episodesDone, int seasonsDone, double fractionSum)
            {
                return EpisodeWeight * episodesDone / TotalEpisodes +
                       SeasonWeight * (seasonsDone + fractionSum) / TotalSeasons;
            }
        }

        public string Name => "Extract Intro Fingerprint";

        public string Key => "IntroFingerprintExtractTask";

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description => LocalizedText.Get(
            "ExtractIntroFingerprintTask_Description_Extracts_intro_fingerprint_from_episodes");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public static bool IsRunning { get; private set; }
    }
}
