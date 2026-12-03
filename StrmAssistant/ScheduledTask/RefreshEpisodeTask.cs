using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Asks Emby to refresh the metadata of the episodes that are still missing an overview.
    /// The requests are spread over the tier 2 queue so they do not hit the server at once.
    /// </summary>
    public class RefreshEpisodeTask : IScheduledTask, IConfigurableScheduledTask
    {
        private ILogger Logger => Plugin.Instance?.Logger;

        public static bool IsRunning { get; private set; }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("RefreshPerson - Scheduled Task Execute");

            var generalOptions = Plugin.Instance.GetPluginOptions().GeneralOptions;
            var tier2Limit = generalOptions.Tier2MaxConcurrentCount;
            Logger?.Info("Tier2 Max Concurrent Count: " + tier2Limit);

            await Task.Yield();
            progress.Report(0);

            var episodesToRefresh = FetchEpisodesToRefresh();

            try
            {
                IsRunning = true;

                var counters = new TaskRunCounters();
                var totalEpisodes = episodesToRefresh.Count;
                var workers = new List<Task>(totalEpisodes);

                for (var slot = 0; slot < episodesToRefresh.Count; slot++)
                {
                    var queueSlot = slot;
                    var keepSpawning = await ScheduledTaskRunner
                        .SpawnNextWorkerAsync(QueueManager.Tier2Semaphore, cancellationToken, () =>
                        {
                            var worker = new EpisodeRefreshWorker(tier2Limit, counters, totalEpisodes, progress,
                                cancellationToken);
                            workers.Add(worker.RunAsync(episodesToRefresh[queueSlot], queueSlot + 1));
                            return Task.CompletedTask;
                        }).ConfigureAwait(false);

                    if (!keepSpawning)
                    {
                        Logger?.Info("EpisodeRefresh - Scheduled Task Cancelled");
                        return;
                    }
                }

                await ScheduledTaskRunner.DrainAndCompleteAsync(workers, progress).ConfigureAwait(false);

                var succeeded = counters.Processed - counters.Failed;
                Logger?.Info("EpisodeRefresh - Outcome: " +
                             ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, 0));

                if (!cancellationToken.IsCancellationRequested)
                {
                    ScheduledTaskFailurePolicy.ThrowIfFailed("EpisodeRefresh", succeeded, counters.Failed, 0);
                }

                Logger?.Info("EpisodeRefresh - Scheduled Task Complete");
            }
            finally
            {
                IsRunning = false;
            }
        }

        private static List<Episode> FetchEpisodesToRefresh()
        {
            return Plugin.LibraryApi.FetchEpisodeRefreshTaskItems();
        }

        /// <summary>
        /// One episode's refresh. Before asking Emby the worker waits a random stretch that grows
        /// with the number of contended tier 2 slots, so a burst of spawns does not translate
        /// into a burst of provider requests.
        /// </summary>
        private sealed class EpisodeRefreshWorker : TaskItemWorker<Episode>
        {
            private readonly int _tier2MaxConcurrentCount;

            public EpisodeRefreshWorker(int tier2MaxConcurrentCount, TaskRunCounters counters, double total,
                IProgress<double> progress, CancellationToken cancellationToken)
                : base(counters, total, progress, QueueManager.Tier2Semaphore, "EpisodeRefresh", cancellationToken)
            {
                _tier2MaxConcurrentCount = tier2MaxConcurrentCount;
            }

            protected override async Task RunItemAsync(Episode item)
            {
                var contendedSlots = Math.Max(0, _tier2MaxConcurrentCount - QueueManager.Tier2Semaphore.CurrentCount);
                var jitterMs = ConcurrentRandom.Next(0, contendedSlots * MetadataApi.RequestIntervalMs);

                await Task.Delay(jitterMs, Cancellation).ConfigureAwait(false);

                if (Cancellation.IsCancellationRequested)
                {
                    Info("EpisodeRefresh - Scheduled Task Cancelled");
                    return;
                }

                await Plugin.LibraryApi.RefreshEpisodeMetadata(item, Cancellation).ConfigureAwait(false);
            }
        }

        public string Key => "EpisodeRefreshTask";

        public string Name => "Refresh Episode";

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description => LocalizedText.Get("EpisodeRefreshTask_Description_Refresh_metadata_for_episodes_missing_overview");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public bool IsHidden => false;

        public bool IsEnabled => true;

        public bool IsLogged => true;
    }
}
