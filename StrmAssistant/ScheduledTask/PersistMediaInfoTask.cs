using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant
{
    /// <summary>
    /// Writes the media information of every item that went through the extraction queue into
    /// a json file next to the item, so other tools can read it without asking Emby.
    /// </summary>
    public class PersistMediaInfoTask: IScheduledTask
    {
        private readonly IFileSystem _fileSystem;

        public PersistMediaInfoTask(IFileSystem fileSystem)
        {
            _fileSystem = fileSystem;
        }

        private ILogger Logger => Plugin.Instance?.Logger;

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("MediaInfoPersist - Scheduled Task Execute");

            var tier2Limit = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
            Logger?.Info("Tier2 Max Concurrent Count: " + tier2Limit);

            await Task.Yield();
            progress.Report(0);

            var items = Plugin.LibraryApi.FetchPostExtractTaskItems(true);
            Logger?.Info("MediaInfoPersist - Number of items: " + items.Count);

            var directoryService = new DirectoryService(Logger, _fileSystem);

            var counters = new TaskRunCounters();
            var totalItems = items.Count;
            var workers = new List<Task>(totalItems);

            foreach (var queuedItem in items)
            {
                var keepSpawning = await ScheduledTaskRunner
                    .SpawnNextWorkerAsync(QueueManager.Tier2Semaphore, cancellationToken, () =>
                    {
                        var worker = new PersistWorker(directoryService, counters, totalItems, progress,
                            cancellationToken);
                        workers.Add(worker.RunAsync(queuedItem, workers.Count + 1));
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);

                if (!keepSpawning)
                {
                    Logger?.Info("MediaInfoPersist - Scheduled Task Cancelled");
                    return;
                }
            }

            await ScheduledTaskRunner.DrainAndCompleteAsync(workers, progress).ConfigureAwait(false);

            var succeeded = counters.Processed - counters.Skipped - counters.Failed;
            Logger?.Info("MediaInfoPersist - Outcome: " +
                         ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, counters.Skipped));
            Logger?.Info($"MediaInfoPersist - Number of items skipped: {counters.Skipped}");

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("MediaInfoPersist", succeeded, counters.Failed,
                    counters.Skipped);
            }

            Logger?.Info("MediaInfoPersist - Scheduled Task Complete");
        }

        /// <summary>
        /// One item's serialization into the sidecar json. A "not written" result counts as a
        /// skip, mirroring the original tally where only written items count towards success.
        /// </summary>
        private sealed class PersistWorker : TaskItemWorker<BaseItem>
        {
            private readonly DirectoryService _directoryService;

            public PersistWorker(DirectoryService directoryService, TaskRunCounters counters, double total,
                IProgress<double> progress, CancellationToken cancellationToken)
                : base(counters, total, progress, QueueManager.Tier2Semaphore, "MediaInfoPersist", cancellationToken)
            {
                _directoryService = directoryService;
            }

            protected override async Task RunItemAsync(BaseItem item)
            {
                var written = await Plugin.MediaInfoApi.SerializeMediaInfo(item.InternalId, _directoryService, false,
                    "Persist MediaInfo Task").ConfigureAwait(false);

                if (!written)
                {
                    NoteSkip();
                }
            }
        }

        public string Key => "MediaInfoPersistTask";

        public string Name => "Persist MediaInfo";

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description => LocalizedText.Get("PersistMediaInfoTask_Description_Persists_media_info_to_json_file");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
    }
}
