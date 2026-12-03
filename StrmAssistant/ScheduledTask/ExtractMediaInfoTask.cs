using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using StrmAssistant.Properties;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Options.MediaInfoExtractOptions;

namespace StrmAssistant.ScheduledTask
{
    public class ExtractMediaInfoTask : IScheduledTask
    {
        private ILogger _logger => Plugin.Instance?.Logger;

        /// <summary>Queues the episode for intro detection when the task is asked to.</summary>
        private static void QueueIntroSkipIfNeeded(bool enableIntroSkip, BaseItem item)
        {
            if (!enableIntroSkip)
            {
                return;
            }

            if (!(item is Episode episode))
            {
                return;
            }

            if (!Plugin.PlaySessionMonitor.IsLibraryInScope(episode))
            {
                return;
            }

            if (!Plugin.ChapterApi.SeasonHasIntroCredits(episode))
            {
                return;
            }

            QueueManager.IntroSkipItemQueue.Enqueue(episode);
        }

        /// <summary>Reports how many of the queued items have been processed.</summary>
        private static void ReportProgress(IProgress<double> progress, int currentCount, double total)
        {
            progress.Report(currentCount / total * 100);
        }

        /// <summary>The cooldown between two probes, or null when probes run in parallel.</summary>
        private static int? CooldownSeconds(int maxConcurrentCount)
        {
            if (maxConcurrentCount != 1)
            {
                return null;
            }

            return Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds;
        }

        /// <summary>True when a missing primary image should be captured during the probe.</summary>
        private static bool EnableImageCapture()
        {
            return Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;
        }

        /// <summary>True when intro markers should be queued for the detected episodes.</summary>
        private static bool EnableIntroSkip()
        {
            return Plugin.Instance.GetPluginOptions().IntroSkipOptions.EnableIntroSkip;
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger?.Info("MediaInfoExtract - Scheduled Task Execute");

            var maxConcurrentCount = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;
            _logger?.Info("Master Max Concurrent Count: " + maxConcurrentCount);
            var cooldownSeconds = CooldownSeconds(maxConcurrentCount);
            if (cooldownSeconds.HasValue) _logger?.Info("Cooldown Duration Seconds: " + cooldownSeconds.Value);

            var persistMediaInfoMode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;
            _logger?.Info("Persist MediaInfo Mode: " + persistMediaInfoMode);
            _logger?.Info("Enable Music MediaInfo: " +
                          Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableMusicMediaInfo);
            var mediaInfoRestoreMode = persistMediaInfoMode == PersistMediaInfoOption.Restore.ToString();

            var enableImageCapture = EnableImageCapture();
            _logger?.Info("Enable Image Capture: " + enableImageCapture);
            var enableIntroSkip = EnableIntroSkip();
            _logger?.Info("Intro Skip Enabled: " + enableIntroSkip);

            var items = Plugin.LibraryApi.FetchPreExtractTaskItems();

            try
            {
                if (items.Count > 0) IsRunning = true;

                double total = items.Count;
                var index = 0;
                var counters = new TaskRunCounters();
                var distributionStats = new MediaInfoExtractionStats();

                var tasks = new List<Task>();

                foreach (var item in items)
                {
                    if (!await TryTakeMasterSlotAsync(distributionStats, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    var taskIndex = ++index;

                    tasks.Add(Task.Run(
                        () => RunItemAsync(item, taskIndex, total, enableIntroSkip, mediaInfoRestoreMode,
                            cooldownSeconds, distributionStats, counters, progress, cancellationToken),
                        cancellationToken));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);

                progress.Report(100.0);
                var succeeded = counters.Successful();
                _logger?.Info("MediaInfoExtract - Outcome: " +
                              ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, counters.Skipped));
                _logger?.Info($"MediaInfoExtract - Number of items skipped: {counters.Skipped}");
                _logger?.Info("MediaInfoExtract - Distribution Summary - " + distributionStats.ToLogMessage());

                if (!cancellationToken.IsCancellationRequested)
                {
                    ScheduledTaskFailurePolicy.ThrowIfFailed("MediaInfoExtract", succeeded, counters.Failed,
                        counters.Skipped);
                }

                _logger?.Info("MediaInfoExtract - Scheduled Task Complete");
            }
            catch (OperationCanceledException)
            {
                _logger?.Info("MediaInfoExtract - Scheduled Task Cancelled");
            }
            catch (Exception ex)
            {
                _logger?.ErrorException("MediaInfoExtract - Scheduled Task Failed", ex);
                throw;
            }
            finally
            {
                if (items.Count > 0) IsRunning = false;
            }
        }

        /// <summary>
        /// Takes one master queue slot. False means the run was cancelled while waiting (or right
        /// after), in which case the abort lines have already been logged.
        /// </summary>
        private async Task<bool> TryTakeMasterSlotAsync(MediaInfoExtractionStats distributionStats,
            CancellationToken cancellationToken)
        {
            try
            {
                await QueueManager.MasterSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogAborted(distributionStats);
                return false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                QueueManager.MasterSemaphore.Release();
                LogAborted(distributionStats);
                return false;
            }

            return true;
        }

        private void LogAborted(MediaInfoExtractionStats distributionStats)
        {
            _logger?.Info("MediaInfoExtract - Scheduled Task Cancelled");
            _logger?.Info("MediaInfoExtract - Distribution Summary - " + distributionStats.ToLogMessage());
        }

        /// <summary>
        /// One item's worker: probe, optional HDR detection and intro queueing, with the shared
        /// outcome counters and the slot/cooldown/progress bookkeeping in the finally block.
        /// </summary>
        private async Task RunItemAsync(BaseItem taskItem, int taskIndex, double total, bool enableIntroSkip,
            bool mediaInfoRestoreMode, int? cooldownSeconds, MediaInfoExtractionStats distributionStats,
            TaskRunCounters counters, IProgress<double> progress, CancellationToken cancellationToken)
        {
            bool? result = null;

            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger?.Info("MediaInfoExtract - Scheduled Task Cancelled");
                    return;
                }

                result = await Plugin.LibraryApi
                    .OrchestrateMediaInfoProcessAsync(taskItem, "MediaInfoExtract Task", cancellationToken,
                        distributionStats)
                    .ConfigureAwait(false);

                if (result is null)
                {
                    if (!mediaInfoRestoreMode)
                    {
                        _logger?.Info(
                            $"MediaInfoExtract - Item skipped or non-existent: {taskItem.Name} - {taskItem.Path}");
                    }

                    counters.NoteSkip();
                    return;
                }

                if (taskItem is Video video)
                {
                    await Plugin.MediaInfoApi.DetectHdrVividAsync(video, cancellationToken).ConfigureAwait(false);
                }

                QueueIntroSkipIfNeeded(enableIntroSkip, taskItem);
            }
            catch (OperationCanceledException)
            {
                if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                {
                    _logger?.Info("MediaInfoExtract - Scheduled Task Cancelled");
                }
                else
                {
                    counters.NoteFailure();
                    _logger?.Warn($"MediaInfoExtract - Item timed out: {taskItem.Name} - {taskItem.Path}");
                }
            }
            catch (Exception e)
            {
                counters.NoteFailure();
                _logger?.ErrorException($"MediaInfoExtract - Item failed: {taskItem.Name} - {taskItem.Path}", e);
            }
            finally
            {
                if (result is true && cooldownSeconds.HasValue)
                {
                    await ScheduledTaskRunner.WaitCooldownAsync(cooldownSeconds.Value, cancellationToken)
                        .ConfigureAwait(false);
                }

                QueueManager.MasterSemaphore.Release();

                var currentCount = counters.NoteProcessed();
                ReportProgress(progress, currentCount, total);

                if (!mediaInfoRestoreMode)
                {
                    _logger?.Info(
                        $"MediaInfoExtract - Progress {currentCount}/{total} - Task {taskIndex}: {taskItem.Path}");
                }
            }
        }

        public string Key => "MediaInfoExtractTask";

        public string Name => "Extract MediaInfo";
        //public string Name => Resources.ResourceManager.GetString("ExtractMediaInfoTask_Name_Extract_MediaInfo",
        //    Plugin.Instance.DefaultUICulture);

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description =>
            LocalizedText.Get("ExtractMediaInfoTask_Description_Extracts_media_info_from_videos_and_audios");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // Emby only consumes the default trigger when it first registers the task, so the
            // option must already be enabled when the plugin is loaded for the interval to apply.
            if (Plugin.Instance?.GetPluginOptions()?.MediaInfoExtractOptions?.AutoExtractOnItemAdded != true)
            {
                return Array.Empty<TaskTriggerInfo>();
            }

            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfo.TriggerInterval,
                    IntervalTicks = TimeSpan.FromHours(6).Ticks
                }
            };
        }

        public static bool IsRunning { get; private set; }
    }
}
