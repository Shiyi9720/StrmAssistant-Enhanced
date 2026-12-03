using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    public class DownloadSubtitleTask : IScheduledTask
    {
        private ILogger _logger => Plugin.Instance?.Logger;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            _logger?.Info("SubtitleDownload - Scheduled Task Execute");

            var tier2Limit = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
            _logger?.Info("Tier2 Max Concurrent Count: " + tier2Limit);

            await Task.Yield();
            progress.Report(0);

            var movieOrEpisodeItems = Plugin.LibraryApi.FetchPostExtractTaskItems(false)
                .Where(HandlesItemType).ToList();
            _logger?.Info("SubtitleDownload - Number of items: " + movieOrEpisodeItems.Count);

            var counters = new TaskRunCounters();
            var totalItems = movieOrEpisodeItems.Count;
            var spawnSlot = 0;
            var spawned = new List<Task>(totalItems);

            foreach (var item in movieOrEpisodeItems)
            {
                if (!await ScheduledTaskRunner.TryTakeQueueSlot(QueueManager.Tier2Semaphore, cancellationToken)
                        .ConfigureAwait(false))
                {
                    // expected: the scheduled task was cancelled, so it stops taking new items.
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    _logger?.Info("SubtitleDownload - Scheduled Task Cancelled");
                    return;
                }

                spawnSlot++;
                var worker = new SubtitleWorker(counters, totalItems, progress, cancellationToken);
                spawned.Add(worker.RunAsync(item, spawnSlot));
            }

            await Task.WhenAll(spawned).ConfigureAwait(false);

            progress.Report(100.0);

            var succeeded = counters.Successful();
            _logger?.Info("SubtitleDownload - Outcome: " +
                          ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, counters.Skipped));

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("SubtitleDownload", succeeded, counters.Failed,
                    counters.Skipped);
            }

            _logger?.Info("SubtitleDownload - Scheduled Task Complete");
        }

        private static bool HandlesItemType(BaseItem item)
        {
            return item is Movie || item is Episode;
        }

        private sealed class SubtitleWorker : TaskItemWorker<BaseItem>
        {
            public SubtitleWorker(TaskRunCounters counters, double total, IProgress<double> progress,
                CancellationToken cancellationToken)
                : base(counters, total, progress, QueueManager.Tier2Semaphore, "SubtitleDownload", cancellationToken)
            {
            }

            protected override async Task RunItemAsync(BaseItem item)
            {
                var downloadOutcome = await Plugin.SubtitleApi.DownloadSubtitles(item, Cancellation)
                    .ConfigureAwait(false);

                switch (downloadOutcome)
                {
                    case SubtitleDownloadOutcome.ProviderUnavailable:
                        // The provider is missing for every item, so this is a real
                        // failure rather than a normal "no subtitle found".
                        NoteFailure();
                        Info("SubtitleDownload - Item failed (provider unavailable): " + Describe(item));
                        break;
                    case SubtitleDownloadOutcome.DisabledForLibrary:
                        NoteSkip();
                        break;
                }
            }
        }

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Key => "DownloadSubtitleTask";

        public string Description =>
            LocalizedText.Get("DownloadSubtitleTask_Description_Downloads_missing_subtitles_from_OpenSubtitles");

        public string Name => "Download Subtitles";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
