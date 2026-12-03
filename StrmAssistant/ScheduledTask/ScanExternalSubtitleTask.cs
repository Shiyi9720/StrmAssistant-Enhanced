using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Options.MediaInfoExtractOptions;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Looks for subtitle files that sit next to the media files but were not picked up by Emby
    /// yet and imports the ones that changed.
    /// </summary>
    public class ScanExternalSubtitleTask : IScheduledTask
    {
        private readonly IFileSystem _fileSystem;

        public ScanExternalSubtitleTask(IFileSystem fileSystem)
        {
            _fileSystem = fileSystem;
        }

        private ILogger Logger => Plugin.Instance?.Logger;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("ExternalSubtitle - Scheduled Task Execute");

            var tier2Limit = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
            Logger?.Info("Tier2 Max Concurrent Count: " + tier2Limit);

            await Task.Yield();
            progress.Report(0);

            var persistMode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;
            Logger?.Info("Persist MediaInfo Mode: " + persistMode);
            var persistMediaInfo = ScheduledTaskRunner.IsPersistModeEnabled(persistMode);

            var items = Plugin.LibraryApi.FetchPostExtractTaskItems(false);
            Logger?.Info("ExternalSubtitle - Number of items: " + items.Count);

            var counters = new TaskRunCounters();
            var totalItems = items.Count;
            var workers = new List<Task>(totalItems);

            for (var slot = 0; slot < items.Count; slot++)
            {
                var queueSlot = slot;
                var keepSpawning = await ScheduledTaskRunner
                    .SpawnNextWorkerAsync(QueueManager.Tier2Semaphore, cancellationToken, () =>
                    {
                        var worker = new SubtitleScanWorker(persistMediaInfo, counters, totalItems, progress,
                            cancellationToken);
                        workers.Add(worker.RunAsync(items[queueSlot], queueSlot + 1));
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);

                if (!keepSpawning)
                {
                    Logger?.Info("ExternalSubtitle - Scheduled Task Cancelled");
                    return;
                }
            }

            await ScheduledTaskRunner.DrainAndCompleteAsync(workers, progress).ConfigureAwait(false);

            var succeeded = counters.Processed - counters.Failed;
            Logger?.Info("ExternalSubtitle - Outcome: " +
                         ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, 0));

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("ExternalSubtitle", succeeded, counters.Failed, 0);
            }

            Logger?.Info("ExternalSubtitle - Scheduled Task Complete");
        }

        /// <summary>
        /// One item's scan: ask the subtitle api whether the sidecar files changed and import them
        /// when they did. The queue slot, cancellation handling and progress reporting live in the
        /// shared worker skeleton.
        /// </summary>
        private sealed class SubtitleScanWorker : TaskItemWorker<BaseItem>
        {
            private readonly bool _persistMediaInfo;

            public SubtitleScanWorker(bool persistMediaInfo, TaskRunCounters counters, double total,
                IProgress<double> progress, CancellationToken cancellationToken)
                : base(counters, total, progress, QueueManager.Tier2Semaphore, "ExternalSubtitle", cancellationToken)
            {
                _persistMediaInfo = persistMediaInfo;
            }

            protected override async Task RunItemAsync(BaseItem item)
            {
                var refreshOptions = Plugin.SubtitleApi.GetExternalSubtitleRefreshOptions();

                var subtitleChanged =
                    Plugin.SubtitleApi.HasExternalSubtitleChanged(item, refreshOptions.DirectoryService, true);

                if (!subtitleChanged)
                {
                    return;
                }

                await Plugin.SubtitleApi
                    .UpdateExternalSubtitles(item, refreshOptions, false, _persistMediaInfo)
                    .ConfigureAwait(false);

                Info("ExternalSubtitle - Item Processed: " + Describe(item));
            }
        }

        public string Key => "ScanExternalSubtitleTask";

        public string Name => "Scan External Subtitles";

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description => LocalizedText.Get("ScanExternalSubtitleTask_Description_Scans_external_subtitles_for_videos");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
