using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant.Common
{
    public static class QueueManager
    {
        private const string MediaInfoCatchupTag = "MediaInfoExtract Catchup";
        private const string FingerprintCatchupTag = "IntroFingerprintExtract Catchup";

        private static readonly ILogger Logger;

        /// <summary>Last time each catch-up worker finished a pass, used for the pacing delay.</summary>
        private sealed class WorkerRunTimes
        {
            public DateTime MediaInfo = DateTime.MinValue;
            public DateTime Fingerprint = DateTime.MinValue;
            public DateTime EpisodeRefresh = DateTime.MinValue;
            public DateTime IntroSkip = DateTime.MinValue;
        }

        private static readonly WorkerRunTimes RunTimes = new WorkerRunTimes();
        private static int _currentMasterMaxConcurrentCount;
        private static int _currentTier2MaxConcurrentCount;
        private static int _currentFingerprintMaxConcurrentCount;

        // Supervisory restart state for the media-info worker. _mediaInfoRestartRequested is set
        // when the loop gives up after repeated batch failures; the counter backs the restart off
        // so a persistently broken worker is not restarted in a tight loop.
        private static bool _mediaInfoRestartRequested;
        private static int _mediaInfoConsecutiveRestarts;

        // Same supervisory restart state for the catch-up (Fingerprint / EpisodeRefresh) and
        // IntroSkip workers, so a persistently failing batch stops the worker and is restarted
        // with the same exponential backoff instead of hot-looping forever.
        private static bool _fingerprintRestartRequested;
        private static int _fingerprintConsecutiveRestarts;
        private static bool _episodeRefreshRestartRequested;
        private static int _episodeRefreshConsecutiveRestarts;
        private static bool _introSkipRestartRequested;
        private static int _introSkipConsecutiveRestarts;

        public static CancellationTokenSource MediaInfoTokenSource;
        public static CancellationTokenSource IntroSkipTokenSource;
        public static CancellationTokenSource FingerprintTokenSource;
        public static CancellationTokenSource EpisodeRefreshTokenSource;
        public static AsyncSemaphore MasterSemaphore;
        public static AsyncSemaphore Tier2Semaphore;
        public static AsyncSemaphore FingerprintSemaphore;
        public static ConcurrentQueue<BaseItem> MediaInfoExtractItemQueue = new ConcurrentQueue<BaseItem>();

        // Item ids that are currently in a media info queue or being processed by its worker.
        // The invariant is: the id stays here for exactly as long as the item is queued or owned
        // by the worker, so the O(1) admission check in TryEnqueueMediaInfo rejects any second
        // enqueue of the same item no matter which path it comes from.
        // Set on enqueue, cleared when the item is processed (or dropped) - never on dequeue.
        public static readonly ConcurrentDictionary<long, byte> PendingMediaInfoItemIds =
            new ConcurrentDictionary<long, byte>();
        public static ConcurrentQueue<Episode> IntroSkipItemQueue = new ConcurrentQueue<Episode>();
        public static ConcurrentQueue<BaseItem> FingerprintItemQueue = new ConcurrentQueue<BaseItem>();
        public static ConcurrentQueue<BaseItem> EpisodeRefreshItemQueue = new ConcurrentQueue<BaseItem>();

        // When favorite catch-up priority is enabled, favorites get their own queues so the
        // catch-up work caused by a favorite is never batched together with the regular
        // catch-up work of newly added items. The workers drain the favorite queue first.
        public static ConcurrentQueue<BaseItem> FavoriteMediaInfoExtractItemQueue =
            new ConcurrentQueue<BaseItem>();
        public static ConcurrentQueue<Episode> FavoriteIntroSkipItemQueue = new ConcurrentQueue<Episode>();
        public static ConcurrentQueue<BaseItem> FavoriteFingerprintItemQueue = new ConcurrentQueue<BaseItem>();
        public static Task MediaInfoProcessTask;
        public static Task FingerprintProcessTask;
        public static Task EpisodeRefreshProcessTask;
        public static Task IntroSkipProcessTask;

        public static bool IsEpisodeRefreshProcessTaskRunning { get; private set; }

        private static readonly object MediaInfoStartLock = new object();
        private static readonly object FingerprintStartLock = new object();
        private static readonly object EpisodeRefreshStartLock = new object();
        private static readonly object IntroSkipStartLock = new object();

        static QueueManager()
        {
            Logger = Plugin.Instance.Logger;

            var generalOptions = Plugin.Instance.GetPluginOptions().GeneralOptions;
            _currentMasterMaxConcurrentCount = generalOptions.MaxConcurrentCount;
            _currentTier2MaxConcurrentCount = generalOptions.Tier2MaxConcurrentCount;
            _currentFingerprintMaxConcurrentCount = generalOptions.IntroDetectionMaxConcurrentCount;

            MasterSemaphore = new AsyncSemaphore(generalOptions.MaxConcurrentCount);
            Tier2Semaphore = new AsyncSemaphore(generalOptions.Tier2MaxConcurrentCount);
            FingerprintSemaphore = new AsyncSemaphore(generalOptions.IntroDetectionMaxConcurrentCount);
        }

        public static void Initialize()
        {
            if (MediaInfoProcessTask is null)
            {
                MediaInfoExtractItemQueue.Clear();
                FavoriteMediaInfoExtractItemQueue.Clear();
                PendingMediaInfoItemIds.Clear();
            }

            EnsureMediaInfoProcessTaskStarted();

            if (FingerprintProcessTask is null)
            {
                FingerprintItemQueue.Clear();
                FavoriteFingerprintItemQueue.Clear();
            }

            EnsureFingerprintProcessTaskStarted();

            if (EpisodeRefreshProcessTask is null)
            {
                EpisodeRefreshItemQueue.Clear();
            }

            EnsureEpisodeRefreshProcessTaskStarted();
        }

        /// <summary>
        /// Starts the media info queue worker without touching any other queue. This is used by
        /// the auto-extract path so newly added items are processed even when Catch-up Mode is
        /// off; it never clears the queues because callers enqueue before requesting the start.
        /// </summary>
        public static void EnsureMediaInfoProcessTaskStarted()
        {
            lock (MediaInfoStartLock)
            {
                if (MediaInfoProcessTask != null) return;

                MediaInfoProcessTask = StartSupervisedWorker(MediaInfo_ProcessItemQueueAsync,
                    "MediaInfo_ProcessItemQueueAsync", true, ScheduleMediaInfoRestartIfNeeded,
                    () => MediaInfoProcessTask = null);
            }
        }

        /// <summary>
        /// Read-only queue lengths for the dashboard. Sampling is lock-free: a queue may drain
        /// between the two reads, so the numbers are a snapshot rather than a consistent total.
        /// </summary>
        public static DashboardQueueSnapshot GetQueueSnapshot()
        {
            return new DashboardQueueSnapshot
            {
                MediaInfoQueued = MediaInfoExtractItemQueue.Count,
                MediaInfoRunning = MasterSemaphore is null
                    ? 0
                    : DashboardStats.RunningCount(MasterSemaphore.Limit, MasterSemaphore.CurrentCount),
                FingerprintQueued = FingerprintItemQueue.Count,
                FingerprintRunning = FingerprintSemaphore is null
                    ? 0
                    : DashboardStats.RunningCount(FingerprintSemaphore.Limit,
                        FingerprintSemaphore.CurrentCount),
                IntroQueued = IntroSkipItemQueue.Count,
                EpisodeRefreshQueued = EpisodeRefreshItemQueue.Count,
                FavoriteQueued = FavoriteMediaInfoExtractItemQueue.Count +
                                 FavoriteFingerprintItemQueue.Count +
                                 FavoriteIntroSkipItemQueue.Count
            };
        }

        public static void UpdateMasterSemaphore(int maxConcurrentCount)
        {
            if (_currentMasterMaxConcurrentCount == maxConcurrentCount) return;

            _currentMasterMaxConcurrentCount = maxConcurrentCount;

            // Adjust the existing instance in place. Workers that already acquired a permit
            // keep a reference to this object, so their Release can never hit a disposed
            // semaphore or a different counter.
            MasterSemaphore?.SetLimit(maxConcurrentCount);
        }

        public static void UpdateTier2Semaphore(int maxConcurrentCount)
        {
            if (_currentTier2MaxConcurrentCount == maxConcurrentCount) return;

            _currentTier2MaxConcurrentCount = maxConcurrentCount;
            Tier2Semaphore?.SetLimit(maxConcurrentCount);
        }

        public static void UpdateFingerprintSemaphore(int maxConcurrentCount)
        {
            if (_currentFingerprintMaxConcurrentCount == maxConcurrentCount) return;

            _currentFingerprintMaxConcurrentCount = maxConcurrentCount;
            FingerprintSemaphore?.SetLimit(maxConcurrentCount);
        }

        private static TimeSpan GetCatchupMinimumDelay()
        {
            // Never let the loops spin without a delay; the option is the minimum interval
            // between two queue runs, not a way to disable the wait.
            var seconds = Plugin.Instance.GetPluginOptions().GeneralOptions.CatchupMinimumDelaySeconds;
            return TimeSpan.FromSeconds(Math.Max(seconds, 1));
        }

        private static bool IsFavoriteCatchupPriorityEnabled()
        {
            return Plugin.Instance?.GetPluginOptions()?.GeneralOptions.EnableFavoriteCatchupPriority is true;
        }

        /// <summary>
        /// Registers the item as pending and puts it in a media info queue. Every path that adds
        /// new work goes through here - catch-up on ItemAdded, auto-extract, favorite catch-up,
        /// the intro fingerprint worker handing items over and the chapter helpers - so an item
        /// that is already queued (or still being processed) is never enqueued a second time.
        /// Returns false when the item was already pending; nothing is enqueued in that case.
        /// </summary>
        public static bool TryEnqueueMediaInfo(BaseItem item, bool isFavorite = false)
        {
            if (item is null) return false;

            return MediaInfoQueueAdmission.TryEnqueue(PendingMediaInfoItemIds, item.InternalId,
                () => GetMediaInfoQueue(isFavorite).Enqueue(item));
        }

        /// <summary>
        /// Puts an item into a media info queue without the admission check, for work the worker
        /// already owns: items deferred because a library scan is running, items put back after a
        /// permit could not be acquired, and items moved between the favorite and regular queues.
        /// The pending marker stays registered (or is re-registered) so the item keeps being
        /// deduplicated while it waits for the next run.
        /// </summary>
        public static void RequeueMediaInfo(BaseItem item, bool isFavorite = false)
        {
            if (item is null) return;

            MediaInfoQueueAdmission.Requeue(PendingMediaInfoItemIds, item.InternalId,
                () => GetMediaInfoQueue(isFavorite).Enqueue(item));
        }

        private static ConcurrentQueue<BaseItem> GetMediaInfoQueue(bool isFavorite)
        {
            return isFavorite ? FavoriteMediaInfoExtractItemQueue : MediaInfoExtractItemQueue;
        }

        /// <summary>
        /// Puts back items that were already dequeued but never started because a permit could
        /// not be acquired (cancellation or an unexpected failure). They stay in the queue for
        /// the next run instead of disappearing silently, and stay pending with them.
        /// </summary>
        private static void RequeueMediaInfoItems(List<BaseItem> items, int startIndex, bool isFavorite)
        {
            for (var i = startIndex; i < items.Count; i++)
            {
                RequeueMediaInfo(items[i], isFavorite);
            }
        }

        /// <summary>
        /// Puts back everything a failed or cancelled batch drained but did not hand to a running
        /// task. If the failure happened before the scope/blacklist plan was built
        /// (<paramref name="mediaInfoItems"/> is null) every drained item is still ours; otherwise
        /// only the tail from <paramref name="dispatchedIndex"/> never started, because the items
        /// before it are owned by their own task (whose finally releases the permit and the pending
        /// marker). Deferred items are requeued in both cases.
        /// </summary>
        private static void RequeueUnstartedMediaInfo(List<BaseItem> dequeueItems, List<BaseItem> deferredItems,
            List<BaseItem> mediaInfoItems, int dispatchedIndex, bool isFavorite, bool requeuePlanTail)
        {
            if (mediaInfoItems is null)
            {
                foreach (var item in dequeueItems)
                {
                    RequeueMediaInfo(item, isFavorite);
                }
            }
            else if (requeuePlanTail)
            {
                RequeueMediaInfoItems(mediaInfoItems, dispatchedIndex, isFavorite);
            }

            foreach (var item in deferredItems)
            {
                RequeueMediaInfo(item, isFavorite);
            }
        }

        private static bool IsMediaInfoWorkerEnabled()
        {
            var options = Plugin.Instance?.GetPluginOptions();
            if (options is null) return false;

            return options.GeneralOptions.CatchupMode || options.MediaInfoExtractOptions.AutoExtractOnItemAdded;
        }

        /// <summary>
        /// Restarts the media-info worker after it faulted or gave up on repeated batch failures,
        /// but only while the feature is still enabled and with exponential backoff so a
        /// permanently broken worker is not restarted in a tight loop.
        /// </summary>
        private static void ScheduleMediaInfoRestartIfNeeded(Task task)
        {
            var shouldRestart =
                WorkerStopSignal.ShouldRestartOnExit(task.IsFaulted, ref _mediaInfoRestartRequested);

            ScheduleWorkerRestart("MediaInfo", shouldRestart, IsMediaInfoWorkerEnabled, ref _mediaInfoConsecutiveRestarts, EnsureMediaInfoProcessTaskStarted);
        }

        private static bool IsCatchupModeEnabled()
        {
            var options = Plugin.Instance?.GetPluginOptions();
            return options?.GeneralOptions.CatchupMode == true;
        }

        private static bool IsIntroSkipWorkerEnabled()
        {
            var options = Plugin.Instance?.GetPluginOptions();
            return options?.IntroSkipOptions.EnableIntroSkip == true;
        }

        public static void EnsureFingerprintProcessTaskStarted()
        {
            lock (FingerprintStartLock)
            {
                if (FingerprintProcessTask != null) return;

                FingerprintProcessTask = StartSupervisedWorker(Fingerprint_ProcessItemQueueAsync,
                    "Fingerprint_ProcessItemQueueAsync", false, ScheduleFingerprintRestartIfNeeded,
                    () => FingerprintProcessTask = null);
            }
        }

        private static void ScheduleFingerprintRestartIfNeeded(Task task)
        {
            var shouldRestart =
                WorkerStopSignal.ShouldRestartOnExit(task.IsFaulted, ref _fingerprintRestartRequested);

            ScheduleWorkerRestart("Fingerprint", shouldRestart, IsCatchupModeEnabled, ref _fingerprintConsecutiveRestarts, EnsureFingerprintProcessTaskStarted);
        }

        public static void EnsureEpisodeRefreshProcessTaskStarted()
        {
            lock (EpisodeRefreshStartLock)
            {
                if (EpisodeRefreshProcessTask != null) return;

                EpisodeRefreshProcessTask = StartSupervisedWorker(EpisodeRefresh_ProcessItemQueueAsync,
                    "EpisodeRefresh_ProcessItemQueueAsync", false, ScheduleEpisodeRefreshRestartIfNeeded,
                    () => EpisodeRefreshProcessTask = null);
            }
        }

        private static void ScheduleEpisodeRefreshRestartIfNeeded(Task task)
        {
            var shouldRestart =
                WorkerStopSignal.ShouldRestartOnExit(task.IsFaulted, ref _episodeRefreshRestartRequested);

            ScheduleWorkerRestart("EpisodeRefresh", shouldRestart, IsCatchupModeEnabled, ref _episodeRefreshConsecutiveRestarts, EnsureEpisodeRefreshProcessTaskStarted);
        }

        public static void EnsureIntroSkipProcessTaskStarted()
        {
            lock (IntroSkipStartLock)
            {
                if (IntroSkipProcessTask != null) return;

                IntroSkipProcessTask = StartSupervisedWorker(IntroSkip_ProcessItemQueueAsync,
                    "IntroSkip_ProcessItemQueueAsync", false, ScheduleIntroSkipRestartIfNeeded,
                    () => IntroSkipProcessTask = null);
            }
        }

        private static void ScheduleIntroSkipRestartIfNeeded(Task task)
        {
            var shouldRestart =
                WorkerStopSignal.ShouldRestartOnExit(task.IsFaulted, ref _introSkipRestartRequested);

            ScheduleWorkerRestart("IntroSkip", shouldRestart, IsIntroSkipWorkerEnabled, ref _introSkipConsecutiveRestarts, EnsureIntroSkipProcessTaskStarted);
        }

        // Whole-batch requeue helpers for the three catch-up workers. They put back everything a
        // failed/cancelled batch drained (the common failure is the fetch before any item is
        // dispatched, so the whole batch is genuinely unstarted). IntroSkip processes its batch
        // synchronously, so the whole batch is always unstarted there.
        private static void RequeueIntroSkipItems(ConcurrentQueue<Episode> queue, List<Episode> items)
        {
            var target = queue ?? IntroSkipItemQueue;
            foreach (var item in items)
            {
                target.Enqueue(item);
            }
        }

        private static void RequeueFingerprintItems(ConcurrentQueue<BaseItem> queue, IEnumerable<BaseItem> items)
        {
            var target = queue ?? FingerprintItemQueue;
            foreach (var item in items)
            {
                target.Enqueue(item);
            }
        }

        private static void RequeueEpisodeRefreshItems(IEnumerable<BaseItem> items)
        {
            foreach (var item in items)
            {
                EpisodeRefreshItemQueue.Enqueue(item);
            }
        }

        private static void DrainFavoriteQueuesWhenDisabled()
        {
            if (IsFavoriteCatchupPriorityEnabled()) return;

            while (FavoriteMediaInfoExtractItemQueue.TryDequeue(out var mediaInfoItem))
            {
                RequeueMediaInfo(mediaInfoItem);
            }

            while (FavoriteFingerprintItemQueue.TryDequeue(out var fingerprintItem))
            {
                FingerprintItemQueue.Enqueue(fingerprintItem);
            }

            while (FavoriteIntroSkipItemQueue.TryDequeue(out var introSkipItem))
            {
                IntroSkipItemQueue.Enqueue(introSkipItem);
            }
        }

        /// <summary>
        /// A queue that runs one item at a time cools down between items; a wider queue does not.
        /// </summary>
        private static int? ResolveCooldownSeconds(int maxConcurrentCount)
        {
            if (maxConcurrentCount != 1) return null;

            return Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds;
        }

        private static void LogCooldown(int? cooldownSeconds)
        {
            if (!cooldownSeconds.HasValue) return;

            Logger.Info("Cooldown Duration Seconds: " + cooldownSeconds.Value);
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

        public static async Task MediaInfo_ProcessItemQueueAsync()
        {
            Logger.Info("MediaInfo - ProcessItemQueueAsync Started");

            MediaInfoTokenSource = new CancellationTokenSource();
            var cancellationToken = MediaInfoTokenSource.Token;

            var dequeueItems = new List<BaseItem>();
            var deferredItems = new List<BaseItem>();
            var tasks = new List<Task>();
            var consecutiveFailures = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await WaitForNextCatchupRunAsync(RunTimes.MediaInfo, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                List<BaseItem> mediaInfoItems = null;
                var dispatchedIndex = 0;
                var isFavorite = false;

                try
                {
                DrainFavoriteQueuesWhenDisabled();
                isFavorite = IsFavoriteCatchupPriorityEnabled() && !FavoriteMediaInfoExtractItemQueue.IsEmpty;
                var queue = isFavorite ? FavoriteMediaInfoExtractItemQueue : MediaInfoExtractItemQueue;

                if (!queue.IsEmpty)
                {
                    var maxConcurrentCount = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;

                    dequeueItems.Clear();
                    deferredItems.Clear();

                    // The pending marker deliberately survives the dequeue: the item is still
                    // owned by the worker until its task finishes, and releasing it here is what
                    // let a second path (auto-extract, 15s behind ItemAdded) enqueue the same
                    // item again while the first pass was still running.
                    DrainQueueWithDeferral(queue, dequeueItems, deferredItems, maxConcurrentCount);

                    Logger.Info("MediaInfoExtract - Clear Item Queue Started");

                    var dedupQueueItems = DedupeById(dequeueItems);
                    mediaInfoItems = Plugin.LibraryApi.FetchExtractQueueItems(dedupQueueItems);

                    // Everything the scope, favorite and blacklist filters dropped will never get
                    // a task, so its pending marker has to be released here; keeping it would
                    // block the id from ever being queued again.
                    var scheduledIds = new HashSet<long>(mediaInfoItems.Select(i => i.InternalId));

                    foreach (var droppedItem in dequeueItems.Where(i => !scheduledIds.Contains(i.InternalId)))
                    {
                        MediaInfoQueueAdmission.Complete(PendingMediaInfoItemIds, droppedItem.InternalId);
                    }

                    if (mediaInfoItems.Count > 0)
                    {
                        Logger.Info("Master Max Concurrent Count: " + maxConcurrentCount);
                        var cooldownSeconds = ResolveCooldownSeconds(maxConcurrentCount);
                        LogCooldown(cooldownSeconds);
                        Logger.Info("Tier2 Max Concurrent Count: " +
                                    Plugin.Instance.GetPluginOptions().GeneralOptions
                                        .Tier2MaxConcurrentCount);

                        for (var itemIndex = 0; itemIndex < mediaInfoItems.Count; itemIndex++)
                        {
                            var taskItem = mediaInfoItems[itemIndex];

                            try
                            {
                                await MasterSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                // expected: cancellation requeues the remaining items and stops the loop.
                                RequeueMediaInfoItems(mediaInfoItems, itemIndex, isFavorite);
                                break;
                            }
                            catch (Exception e)
                            {
                                Logger.ErrorException("MediaInfoExtract - Acquire permit failed", e);
                                RequeueMediaInfoItems(mediaInfoItems, itemIndex, isFavorite);
                                break;
                            }

                            var dispatchCancelled = cancellationToken.IsCancellationRequested;

                            if (dispatchCancelled)
                            {
                                MasterSemaphore.Release();
                                RequeueMediaInfoItems(mediaInfoItems, itemIndex, isFavorite);
                                LogItemInfo("MediaInfoExtract - Item Cancelled: ", taskItem);
                                break;
                            }

                            // Never dispatch with the token: a cancellation that lands between the
                            // check above and the scheduling would make Task.Run skip the delegate,
                            // and its finally is what releases this item's permit and completes its
                            // pending marker (see QueueDispatch).
                            var task = QueueDispatch.Start(() => ProcessMediaInfoItemAsync(taskItem,
                                cooldownSeconds, isFavorite, cancellationToken), cancellationToken);
                            tasks.Add(task);
                            dispatchedIndex = itemIndex + 1;
                        }

                        var allItems = Task.WhenAll(tasks);
                        await allItems.ConfigureAwait(false);
                        tasks.Clear();

                    }

                    Logger.Info("MediaInfoExtract - Clear Item Queue Stopped");
                }

                var deferredCount = deferredItems.Count;

                if (deferredCount > 0)
                {
                    Logger.Info("MediaInfoExtract - Enqueue Deferred Count: " + deferredCount);
                    RequeueMediaInfoItems(deferredItems, 0, isFavorite);
                }

                    consecutiveFailures = 0;
                    _mediaInfoConsecutiveRestarts = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Stopping: put back the items drained this run that no running task owns yet.
                    // The inner permit loop already requeues the tail it never handed to a task, so
                    // here we only cover a cancellation that happened before planning completed.
                    RequeueUnstartedMediaInfo(dequeueItems, deferredItems, mediaInfoItems, dispatchedIndex,
                        isFavorite, false);
                    Logger.Info("MediaInfoExtract - Batch cancelled, unstarted items requeued");
                    break;
                }
                catch (Exception e)
                {
                    // A batch-level failure (queue query, scope/blacklist filter, ...) must not take
                    // the worker down. Log it, return the drained-but-unstarted items to the queue,
                    // and keep looping. A pending id is deliberately NOT Completed here: the item is
                    // still ours to retry, so it must stay deduplicated until it is really done.
                    RequeueUnstartedMediaInfo(dequeueItems, deferredItems, mediaInfoItems, dispatchedIndex,
                        isFavorite, true);

                    consecutiveFailures++;
                    if (ShouldStopAfterBatchFailure("MediaInfoExtract", e, consecutiveFailures))
                    {
                        _mediaInfoRestartRequested = true;
                        break;
                    }
                }
                finally
                {
                    RunTimes.MediaInfo = DateTime.UtcNow;
                }
            }

            LogQueueWorkerStopped("MediaInfo",
                MediaInfoExtractItemQueue.IsEmpty && FavoriteMediaInfoExtractItemQueue.IsEmpty);
        }

        public static async Task Fingerprint_ProcessItemQueueAsync()
        {
            Logger.Info("Fingerprint - ProcessItemQueueAsync Started");

            FingerprintTokenSource = new CancellationTokenSource();
            var cancellationToken = FingerprintTokenSource.Token;

            var dequeueItems = new List<BaseItem>();
            var deferredItems = new List<BaseItem>();
            var consecutiveFailures = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await WaitForNextCatchupRunAsync(RunTimes.Fingerprint, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                List<Episode> episodes = null;
                var isFavorite = false;
                ConcurrentQueue<BaseItem> queue = null;

                try
                {
                dequeueItems.Clear();
                deferredItems.Clear();
                DrainFavoriteQueuesWhenDisabled();
                isFavorite = IsFavoriteCatchupPriorityEnabled() && !FavoriteFingerprintItemQueue.IsEmpty;
                queue = isFavorite ? FavoriteFingerprintItemQueue : FingerprintItemQueue;

                if (!queue.IsEmpty)
                {
                    var maxConcurrentCount = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;
                    var fingerprintMaxConcurrentCount =
                        Plugin.Instance.GetPluginOptions().GeneralOptions.IntroDetectionMaxConcurrentCount;

                    dequeueItems.Clear();
                    deferredItems.Clear();

                    DrainQueueWithDeferral(queue, dequeueItems, deferredItems, maxConcurrentCount);

                    Logger.Info("IntroFingerprintExtract - Clear Item Queue Started");

                    episodes = Plugin.FingerprintApi.FetchFingerprintQueueItems(dequeueItems);

                    if (IsCatchupTaskSelected(CatchupTask.MediaInfo, CatchupTask.IntroSkip))
                    {
                        HandOverNonEpisodes(dequeueItems, episodes, isFavorite);
                    }

                    if (episodes.Count > 0)
                    {
                        Logger.Info("Intro Detection Max Concurrent Count: " + fingerprintMaxConcurrentCount);
                        var cooldownSeconds = ResolveCooldownSeconds(fingerprintMaxConcurrentCount);
                        LogCooldown(cooldownSeconds);
                        var enableImageCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;

                        var groupedBySeason = episodes.GroupBy(e => e.Season).ToList();
                        var episodesBySeason = groupedBySeason.Select(g => g.ToList()).ToList();
                        var seasonTasks = new List<Task>();
                        var abortFingerprint = false;

                        void RequeueFingerprintFrom(int seasonIndex, int episodeIndex)
                        {
                            for (var si = seasonIndex; si < episodesBySeason.Count; si++)
                            {
                                var list = episodesBySeason[si];

                                for (var ei = si == seasonIndex ? episodeIndex : 0; ei < list.Count; ei++)
                                {
                                    queue.Enqueue(list[ei]);
                                }
                            }
                        }

                        for (var seasonIndex = 0; seasonIndex < groupedBySeason.Count; seasonIndex++)
                        {
                            var season = groupedBySeason[seasonIndex];
                            var taskSeason = season.Key;

                            var seasonCancelled = cancellationToken.IsCancellationRequested;

                            if (seasonCancelled)
                            {
                                RequeueFingerprintFrom(seasonIndex, 0);
                                LogItemInfo("IntroFingerprintExtract - Season cancelled: ", taskSeason);
                                break;
                            }

                            var episodeTasks = new List<Task>();
                            var seasonSkip = false;

                            var seasonEpisodes = episodesBySeason[seasonIndex];

                            for (var episodeIndex = 0; episodeIndex < seasonEpisodes.Count; episodeIndex++)
                            {
                                var taskItem = seasonEpisodes[episodeIndex];

                                try
                                {
                                    await FingerprintSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    // expected: cancellation requeues the remaining episodes and stops the loop.
                                    RequeueFingerprintFrom(seasonIndex, episodeIndex);
                                    abortFingerprint = true;
                                    break;
                                }
                                catch (Exception e)
                                {
                                    Logger.ErrorException("IntroFingerprintExtract - Acquire permit failed", e);
                                    RequeueFingerprintFrom(seasonIndex, episodeIndex);
                                    abortFingerprint = true;
                                    break;
                                }

                                var episodeCancelled = cancellationToken.IsCancellationRequested;

                                if (episodeCancelled)
                                {
                                    FingerprintSemaphore.Release();
                                    RequeueFingerprintFrom(seasonIndex, episodeIndex);
                                    abortFingerprint = true;
                                    break;
                                }

                                // See QueueDispatch: the delegate's finally releases the fingerprint
                                // permit, so the dispatch must not let a late cancellation skip it.
                                var task = QueueDispatch.Start(async () =>
                                {
                                    var skipped = await ProcessFingerprintEpisodeAsync(taskItem, enableImageCapture,
                                        cooldownSeconds, cancellationToken).ConfigureAwait(false);

                                    if (skipped) seasonSkip = true;
                                }, cancellationToken);
                                episodeTasks.Add(task);
                            }

                            if (abortFingerprint)
                            {
                                if (episodeTasks.Count > 0)
                                {
                                    await Task.WhenAll(episodeTasks).ConfigureAwait(false);
                                }

                                break;
                            }

                            // seasonSkip is set by the episode tasks (when an item is skipped or
                            // non-existent), so it is only reliable once they finish. The check is
                            // therefore kept inside the season task, which already awaits them,
                            // instead of reading the racing flag here on the loop thread.
                            var betweenSeasonsCancelled = cancellationToken.IsCancellationRequested;

                            if (betweenSeasonsCancelled)
                            {
                                RequeueFingerprintFrom(seasonIndex + 1, 0);
                                LogItemInfo("IntroFingerprintExtract - Season cancelled: ", taskSeason);
                                break;
                            }

                            var seasonTask = Task.Run(async () =>
                            {
                                await Task.WhenAll(episodeTasks).ConfigureAwait(false);

                                if (seasonSkip)
                                {
                                    LogItemInfo("IntroFingerprintExtract - Season skipped: ", taskSeason);
                                    return;
                                }

                                try
                                {
                                    await Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    // expected: cancellation stops this season; remaining work stays queued.
                                    return;
                                }
                                catch (Exception e)
                                {
                                    Logger.ErrorException("IntroFingerprintExtract - Tier2 wait failed", e);
                                    return;
                                }

                                var tier2Cancelled = cancellationToken.IsCancellationRequested;

                                if (tier2Cancelled)
                                {
                                    Tier2Semaphore.Release();
                                    LogItemInfo("IntroFingerprintExtract - Season cancelled: ", taskSeason);
                                    return;
                                }

                                try
                                {
                                    var seasonMarkerTask = Plugin.FingerprintApi
                                        .UpdateIntroMarkerForSeason(taskSeason, cancellationToken);
                                    await seasonMarkerTask.ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    LogItemInfo("IntroFingerprintExtract - Season cancelled: ", taskSeason);
                                }
                                catch (Exception e)
                                {
                                    LogItemError("IntroFingerprintExtract - Season failed: ", taskSeason, e);
                                }
                                finally
                                {
                                    Tier2Semaphore.Release();
                                }
                            });
                            seasonTasks.Add(seasonTask);
                        }

                        var allSeasons = Task.WhenAll(seasonTasks);
                        await allSeasons.ConfigureAwait(false);

                    }

                    Logger.Info("IntroFingerprintExtract - Clear Item Queue Stopped");
                }

                var deferredCount = deferredItems.Count;

                if (deferredCount > 0)
                {
                    Logger.Info("IntroFingerprintExtract - Enqueue Deferred Count: " + deferredCount);
                    RequeueFingerprintItems(queue, deferredItems);
                }

                    consecutiveFailures = 0;
                    _fingerprintConsecutiveRestarts = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The inner permit loops already requeue the episode tail they never dispatched;
                    // here we only cover a cancellation that happened before planning completed.
                    if (episodes is null)
                    {
                        RequeueFingerprintItems(queue, dequeueItems);
                    }
                    RequeueFingerprintItems(queue, deferredItems);
                    Logger.Info("IntroFingerprintExtract - Batch cancelled, unstarted items requeued");
                    break;
                }
                catch (Exception e)
                {
                    // A batch-level failure (queue query / filter / hand-over) must not take the
                    // worker down. Put the drained batch back and keep looping (the 30s minimum
                    // catch-up delay paces the retry so this cannot hot-spin).
                    RequeueFingerprintItems(queue, dequeueItems);
                    RequeueFingerprintItems(queue, deferredItems);

                    consecutiveFailures++;
                    if (ShouldStopAfterBatchFailure("IntroFingerprintExtract", e, consecutiveFailures))
                    {
                        _fingerprintRestartRequested = true;
                        break;
                    }
                }
                finally
                {
                    RunTimes.Fingerprint = DateTime.UtcNow;
                }
            }

            LogQueueWorkerStopped("Fingerprint",
                FingerprintItemQueue.IsEmpty && FavoriteFingerprintItemQueue.IsEmpty);
        }

        public static async Task IntroSkip_ProcessItemQueueAsync()
        {
            Logger.Info("IntroSkip - ProcessItemQueueAsync Started");

            IntroSkipTokenSource = new CancellationTokenSource();
            var cancellationToken = IntroSkipTokenSource.Token;

            var dequeueItems = new List<Episode>();
            var consecutiveFailures = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await WaitForNextCatchupRunAsync(RunTimes.IntroSkip, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                ConcurrentQueue<Episode> queue = null;

                try
                {
                dequeueItems.Clear();
                DrainFavoriteQueuesWhenDisabled();
                queue = IsFavoriteCatchupPriorityEnabled() && !FavoriteIntroSkipItemQueue.IsEmpty
                    ? FavoriteIntroSkipItemQueue
                    : IntroSkipItemQueue;

                if (!queue.IsEmpty)
                {
                    while (queue.TryDequeue(out var dequeueItem))
                    {
                        dequeueItems.Add(dequeueItem);
                    }

                    if (dequeueItems.Count > 0)
                    {
                        Logger.Info("IntroSkip - Clear Item Queue Started");

                        Plugin.ChapterApi.PopulateIntroCredits(dequeueItems);

                        Logger.Info("IntroSkip - Clear Item Queue Stopped");
                    }

                    consecutiveFailures = 0;
                    _introSkipConsecutiveRestarts = 0;
                }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    RequeueIntroSkipItems(queue, dequeueItems);
                    Logger.Info("IntroSkip - Batch cancelled, items requeued");
                    break;
                }
                catch (Exception e)
                {
                    // A batch-level failure (repository query inside PopulateIntroCredits, etc.) must
                    // not take the worker down. Put the whole drained batch back and keep looping; the
                    // 30s catch-up minimum delay paces the retry so this cannot hot-spin.
                    RequeueIntroSkipItems(queue, dequeueItems);

                    consecutiveFailures++;
                    if (ShouldStopAfterBatchFailure("IntroSkip", e, consecutiveFailures))
                    {
                        _introSkipRestartRequested = true;
                        break;
                    }
                }
                finally
                {
                    RunTimes.IntroSkip = DateTime.UtcNow;
                }
            }

            LogQueueWorkerStopped("IntroSkip",
                IntroSkipItemQueue.IsEmpty && FavoriteIntroSkipItemQueue.IsEmpty);
        }

        public static async Task EpisodeRefresh_ProcessItemQueueAsync()
        {
            Logger.Info("EpisodeRefresh - ProcessItemQueueAsync Started");

            EpisodeRefreshTokenSource = new CancellationTokenSource();
            var cancellationToken = EpisodeRefreshTokenSource.Token;

            var dequeueItems = new List<BaseItem>();
            var tasks = new List<Task>();
            var consecutiveFailures = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!await WaitForNextCatchupRunAsync(RunTimes.EpisodeRefresh, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                List<BaseItem> itemsToRefresh = null;

                try
                {
                dequeueItems.Clear();
                if (!EpisodeRefreshItemQueue.IsEmpty)
                {

                    while (EpisodeRefreshItemQueue.TryDequeue(out var dequeueItem))
                    {
                        dequeueItems.Add(dequeueItem);
                    }

                    Logger.Info("EpisodeRefresh - Clear Item Queue Started");


                    itemsToRefresh = Plugin.LibraryApi.FetchEpisodeRefreshQueueItems(dequeueItems);
                    var hasItems = itemsToRefresh.Count > 0;

                    if (hasItems)
                    {
                        var tier2MaxConcurrentCount =
                            Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
                        Logger.Info("Tier2 Max Concurrent Count: " + tier2MaxConcurrentCount);

                        IsEpisodeRefreshProcessTaskRunning = true;

                        for (var itemIndex = 0; itemIndex < itemsToRefresh.Count; itemIndex++)
                        {
                            var taskItem = itemsToRefresh[itemIndex];

                            try
                            {
                                await Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                // expected: cancellation re-enqueues the remaining refreshes and stops the loop.
                                RequeueEpisodeRefreshItems(itemsToRefresh.Skip(itemIndex));

                                break;
                            }
                            catch (Exception e)
                            {
                                Logger.ErrorException("EpisodeRefresh - Acquire permit failed", e);

                                RequeueEpisodeRefreshItems(itemsToRefresh.Skip(itemIndex));

                                break;
                            }

                            var cancelledWhileWaiting = cancellationToken.IsCancellationRequested;

                            if (cancelledWhileWaiting)
                            {
                                Tier2Semaphore.Release();

                                RequeueEpisodeRefreshItems(itemsToRefresh.Skip(itemIndex));

                                LogItemInfo("EpisodeRefresh - Item Cancelled: ", taskItem);
                                break;
                            }

                            // See QueueDispatch: the delegate's finally releases the tier2 permit, so
                            // the dispatch must not let a late cancellation skip it.
                            var task = QueueDispatch.Start(() => RefreshEpisodeItemAsync(taskItem,
                                tier2MaxConcurrentCount, cancellationToken), cancellationToken);
                            tasks.Add(task);
                        }

                        await Task.WhenAll(tasks).ConfigureAwait(false);
                        tasks.Clear();

                        IsEpisodeRefreshProcessTaskRunning = false;
                    }

                    Logger.Info("EpisodeRefresh - Clear Item Queue Stopped");

                    consecutiveFailures = 0;
                    _episodeRefreshConsecutiveRestarts = 0;
                }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The inner permit loop requeues the tail it never dispatched; here we only
                    // cover a cancellation that happened before planning completed.
                    if (itemsToRefresh is null)
                    {
                        RequeueEpisodeRefreshItems(dequeueItems);
                    }
                    IsEpisodeRefreshProcessTaskRunning = false;
                    Logger.Info("EpisodeRefresh - Batch cancelled, unstarted items requeued");
                    break;
                }
                catch (Exception e)
                {
                    // A batch-level failure (queue query / filter) must not take the worker down.
                    RequeueEpisodeRefreshItems(dequeueItems);
                    IsEpisodeRefreshProcessTaskRunning = false;

                    consecutiveFailures++;
                    if (ShouldStopAfterBatchFailure("EpisodeRefresh", e, consecutiveFailures))
                    {
                        _episodeRefreshRestartRequested = true;
                        break;
                    }
                }
                finally
                {
                    RunTimes.EpisodeRefresh = DateTime.UtcNow;
                }
            }

            LogQueueWorkerStopped("EpisodeRefresh", EpisodeRefreshItemQueue.IsEmpty);
        }

        /// <summary>
        /// Stops the Fingerprint and EpisodeRefresh workers without touching the media info
        /// worker. These two only serve Catch-up Mode; when Catch-up Mode is turned off while the
        /// auto-extract path keeps the media info worker alive they must be cancelled, otherwise
        /// they keep running (spinning on empty queues) until the plugin stops.
        /// If Catch-up Mode is re-enabled before they have finished winding down, the pending
        /// restart flag makes the existing completion path bring them back (ScheduleRestartIfNeeded
        /// still refuses to restart while Catch-up Mode stays off), so no worker is lost.
        /// </summary>
        public static void StopFingerprintAndEpisodeRefreshWorkers()
        {
            WorkerStopSignal.StopWithRestart(FingerprintProcessTask != null,
                () => _fingerprintRestartRequested = true, () => CancelWorkers(FingerprintTokenSource));

            WorkerStopSignal.StopWithRestart(EpisodeRefreshProcessTask != null,
                () => _episodeRefreshRestartRequested = true,
                () => CancelWorkers(EpisodeRefreshTokenSource));
        }

        /// <summary>
        /// Stops the IntroSkip worker the way the catch-up workers are stopped above: the restart
        /// request is raised BEFORE the token is cancelled. A bare cancellation loses the worker
        /// for good when the play session monitor is re-initialised while the old task is still
        /// winding down (or when the feature is turned off and on): the completion path then sees
        /// neither a fault nor a restart request, the slot clears, and nothing ever starts the
        /// worker again.
        /// </summary>
        public static void StopIntroSkipWorker()
        {
            WorkerStopSignal.StopWithRestart(IntroSkipProcessTask != null,
                () => _introSkipRestartRequested = true, () => CancelWorkers(IntroSkipTokenSource));
        }

        /// <summary>
        /// Waits until the catch-up minimum delay since the previous run has elapsed. Returns
        /// false when the worker should stop: cancellation, or an unexpected delay failure.
        /// </summary>
        private static async Task<bool> WaitForNextCatchupRunAsync(DateTime lastRunTime,
            CancellationToken cancellationToken)
        {
            var remainingTime = GetCatchupMinimumDelay() - (DateTime.UtcNow - lastRunTime);

            if (remainingTime <= TimeSpan.Zero) return true;

            try
            {
                await Task.Delay(remainingTime, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                // expected: the queue is stopping; unprocessed items stay for the next run.
                return false;
            }
            catch (Exception e)
            {
                Logger.ErrorException("QueueManager - Delay failed", e);
                return false;
            }
        }

        /// <summary>
        /// Wraps a worker task with the supervision every queue worker shares: fault/cancel/
        /// success tracing, clearing the slot and letting the worker schedule its own restart.
        /// </summary>
        private static Task StartSupervisedWorker(Func<Task> workerBody, string workerName,
            bool infoOnCancelled, Action<Task> onStopped, Action clearSlot)
        {
            return workerBody().ContinueWith(task =>
            {
                if (task.IsFaulted)
                {
                    Logger.ErrorException(workerName + " terminated unexpectedly", task.Exception?.Flatten());
                }
                else if (task.IsCanceled)
                {
                    if (infoOnCancelled)
                    {
                        Logger.Info("(Trace) " + workerName + " was canceled.");
                    }
                    else
                    {
                        Logger.Debug("(Trace) " + workerName + " was canceled.");
                    }
                }
                else
                {
                    Logger.Debug("(Trace) " + workerName + " completed successfully.");
                }

                clearSlot();
                onStopped(task);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>
        /// Exponential-backoff restart shared by the supervised workers: only while the feature
        /// is still enabled, at most five times, so a broken worker is not restarted in a loop.
        /// </summary>
        private static void ScheduleWorkerRestart(string workerName, bool shouldRestart,
            Func<bool> isFeatureEnabled, ref int consecutiveRestarts, Action restartWorker)
        {
            if (!shouldRestart) return;

            if (!isFeatureEnabled())
            {
                Logger.Info(workerName + " - worker stopped and the feature is disabled; not restarting");
                return;
            }

            consecutiveRestarts++;

            if (consecutiveRestarts > 5)
            {
                Logger.Error(workerName + " - worker restarted " + consecutiveRestarts +
                             " times; giving up automatic restart until the next option change");
                return;
            }

            var delayMs = Math.Min(1000 * (1 << consecutiveRestarts), 60000);
            Logger.Info(workerName + " - restarting worker in " + delayMs + " ms (attempt " +
                        consecutiveRestarts + ")");
            Task.Delay(delayMs).ContinueWith(_ => restartWorker(), TaskScheduler.Default);
        }

        private static void DrainQueueWithDeferral<T>(ConcurrentQueue<T> queue, List<T> dequeueItems,
            List<T> deferredItems, int maxConcurrentCount) where T : BaseItem
        {
            var currentQueueCount = queue.Count;

            while (queue.TryDequeue(out var queuedItem))
            {
                if (ShouldDeferForLibraryScan(queuedItem, currentQueueCount, maxConcurrentCount))
                {
                    deferredItems.Add(queuedItem);
                }
                else
                {
                    dequeueItems.Add(queuedItem);
                }
            }
        }

        private static void LogQueueWorkerStopped(string workerName, bool queueEmpty)
        {
            Logger.Info(queueEmpty
                ? workerName + " - ProcessItemQueueAsync Stopped"
                : workerName + " - ProcessItemQueueAsync Cancelled");
        }

        /// <summary>
        /// Cooldown wait after an item was actually processed, shared by all workers that honor
        /// the cooldown option.
        /// </summary>
        private static async Task CooldownIfNeededAsync(bool processed, int? cooldownSeconds,
            CancellationToken cancellationToken)
        {
            if (!processed || !cooldownSeconds.HasValue) return;

            try
            {
                await Task.Delay(cooldownSeconds.Value * 1000, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected: the queue stopped while waiting.
            }
            catch (Exception e)
            {
                Logger.ErrorException("QueueManager - Cooldown delay failed", e);
            }
        }

        /// <summary>
        /// Logs a batch-level failure and reports whether the worker exhausted its consecutive
        /// failure budget. The caller still owns requeueing and the restart flag.
        /// </summary>
        private static bool ShouldStopAfterBatchFailure(string workerName, Exception error, int consecutiveFailures)
        {
            Logger.ErrorException(workerName + " - Batch processing failed", error);

            if (consecutiveFailures < 5) return false;

            Logger.Error(workerName + " - " + consecutiveFailures +
                         " consecutive batch failures; stopping the worker for a supervised restart");
            return true;
        }

        private static async Task ProcessMediaInfoItemAsync(BaseItem taskItem, int? cooldownSeconds,
            bool isFavorite, CancellationToken cancellationToken)
        {
            bool? result = null;

            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    LogItemInfo("MediaInfoExtract - Item cancelled: ", taskItem);
                    return;
                }

                result = await Plugin.LibraryApi
                    .OrchestrateMediaInfoProcessAsync(taskItem, MediaInfoCatchupTag, cancellationToken)
                    .ConfigureAwait(false);

                if (result is null)
                {
                    LogItemInfo("MediaInfoExtract - Item skipped or non-existent: ", taskItem);
                    return;
                }

                var handToIntroSkip = IsCatchupTaskSelected(CatchupTask.IntroSkip);

                if (handToIntroSkip &&
                    taskItem is Episode episode && Plugin.PlaySessionMonitor.IsLibraryInScope(episode))
                {
                    if (isFavorite)
                    {
                        FavoriteIntroSkipItemQueue.Enqueue(episode);
                    }
                    else
                    {
                        IntroSkipItemQueue.Enqueue(episode);
                    }
                }

                LogItemInfo("MediaInfoExtract - Item processed: ", taskItem);
            }
            catch (OperationCanceledException)
            {
                LogItemInfo("MediaInfoExtract - Item cancelled: ", taskItem);
            }
            catch (Exception e)
            {
                LogItemError("MediaInfoExtract - Item failed: ", taskItem, e);
            }
            finally
            {
                await CooldownIfNeededAsync(result is true, cooldownSeconds, cancellationToken)
                    .ConfigureAwait(false);

                MasterSemaphore.Release();

                // The item is finished - processed, skipped or failed - so it may be queued again
                // from now on. A permit failure or a cancellation before the task started is
                // handled above by RequeueMediaInfoItems, which keeps the marker instead.
                MediaInfoQueueAdmission.Complete(PendingMediaInfoItemIds, taskItem.InternalId);
            }
        }

        /// <summary>
        /// Fingerprints one episode. Returns true when the episode no longer exists, so the
        /// caller can mark the whole season as skipped.
        /// </summary>
        private static async Task<bool> ProcessFingerprintEpisodeAsync(Episode taskItem, bool enableImageCapture,
            int? cooldownSeconds, CancellationToken cancellationToken)
        {
            bool? result1 = null;
            Tuple<string, bool> result2 = null;

            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    LogItemInfo("IntroFingerprintExtract - Episode cancelled: ", taskItem);
                    return false;
                }

                var extractNeeded = Plugin.LibraryApi.IsExtractNeeded(taskItem, enableImageCapture);

                if (extractNeeded)
                {
                    result1 = await Plugin.LibraryApi.OrchestrateMediaInfoProcessAsync(taskItem,
                            FingerprintCatchupTag, cancellationToken)
                        .ConfigureAwait(false);

                    if (result1 is null)
                    {
                        LogItemInfo("IntroFingerprintExtract - Episode skipped or non-existent: ", taskItem);
                        return true;
                    }
                }

                var dateCreated = taskItem.DateCreated;
                var truncatedCreated = new DateTime(dateCreated.Year, dateCreated.Month, dateCreated.Day,
                    dateCreated.Hour, dateCreated.Minute, dateCreated.Second);
                taskItem.DateCreated = new DateTimeOffset(truncatedCreated, dateCreated.Offset);

                result2 = await Plugin.FingerprintApi
                    .CreateTitleFingerprint(taskItem, cancellationToken)
                    .ConfigureAwait(false);

                LogItemInfo("IntroFingerprintExtract - Episode processed: ", taskItem);
            }
            catch (OperationCanceledException)
            {
                LogItemInfo("IntroFingerprintExtract - Episode cancelled: ", taskItem);
            }
            catch (Exception e)
            {
                LogItemError("IntroFingerprintExtract - Episode failed: ", taskItem, e);
            }
            finally
            {
                await CooldownIfNeededAsync(result1 is true || result2?.Item2 is true, cooldownSeconds,
                    cancellationToken).ConfigureAwait(false);

                FingerprintSemaphore.Release();
            }

            return false;
        }

        private static async Task RefreshEpisodeItemAsync(BaseItem taskItem, int tier2MaxConcurrentCount,
            CancellationToken cancellationToken)
        {
            try
            {
                await Tier2JitterDelayAsync(tier2MaxConcurrentCount, cancellationToken).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested)
                {
                    LogItemInfo("EpisodeRefresh - Item cancelled: ", taskItem);
                    return;
                }

                await Plugin.LibraryApi.RefreshItemMetadata(taskItem, cancellationToken).ConfigureAwait(false);

                LogItemInfo("EpisodeRefresh - Item processed: ", taskItem);
            }
            catch (OperationCanceledException)
            {
                LogItemInfo("EpisodeRefresh - Item cancelled: ", taskItem);
            }
            catch (Exception e)
            {
                LogItemError("EpisodeRefresh - Item failed: ", taskItem, e);
            }
            finally
            {
                Tier2Semaphore.Release();
            }
        }

        /// <summary>
        /// Hands the drained items that are not episodes over to the media info worker. The
        /// admission check keeps an item that is already queued there from being added twice.
        /// </summary>
        private static void HandOverNonEpisodes(List<BaseItem> dequeueItems, List<Episode> episodes,
            bool isFavorite)
        {
            var episodeIds = new HashSet<long>(episodes.Select(e => e.InternalId));

            foreach (var item in dequeueItems)
            {
                if (episodeIds.Contains(item.InternalId)) continue;

                TryEnqueueMediaInfo(item, isFavorite);
            }
        }

        private static void LogItemInfo(string prefix, BaseItem item)
        {
            Logger.Info(prefix + item.Name + " - " + item.Path);
        }

        private static void LogItemError(string prefix, BaseItem item, Exception error)
        {
            Logger.ErrorException(prefix + item.Name + " - " + item.Path, error);
        }

        private static bool ShouldDeferForLibraryScan(BaseItem item, int currentQueueCount, int maxConcurrentCount)
        {
            if (currentQueueCount >= maxConcurrentCount) return false;

            var library = item.GetTopParent();

            return library?.GetRefreshProgress().HasValue == true;
        }

        private static Task Tier2JitterDelayAsync(int tier2MaxConcurrentCount, CancellationToken cancellationToken)
        {
            var freeSlots = Math.Max(0, tier2MaxConcurrentCount - Tier2Semaphore.CurrentCount);

            return Task.Delay(ConcurrentRandom.Next(0, freeSlots * MetadataApi.RequestIntervalMs),
                cancellationToken);
        }

        public static void Dispose()
        {
            CancelWorkers(MediaInfoTokenSource, FingerprintTokenSource, EpisodeRefreshTokenSource);
        }

        private static void CancelWorkers(params CancellationTokenSource[] sources)
        {
            foreach (var source in sources)
            {
                source?.Cancel();
            }
        }
    }
}
