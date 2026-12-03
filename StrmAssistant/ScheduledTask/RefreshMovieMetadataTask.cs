using MediaBrowser.Controller.Entities.Movies;
using StrmAssistant.Common;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Refreshes metadata for movies that are already in the library. The configured movie
    /// refresh mode decides whether complete items are skipped and whether existing values may
    /// be replaced. The task has no default trigger so upgrading does not start a mass refresh.
    /// </summary>
    public class RefreshMovieMetadataTask : ScheduledTaskBase
    {
        /// <summary>Thread safe counters shared by the workers of one run.</summary>
        private sealed class RefreshCounters
        {
            public int Current;
            public int Failed;
        }

        public static bool IsRunning { get; private set; }

        public override string Key => "RefreshMovieMetadataTask";

        public override string Name => LocalizedText.Get("RefreshMovieMetadataTask_Refresh_Movie_Metadata");

        public override string Description => LocalizedText.Get(
            "RefreshMovieMetadataTask_Description_Refresh_existing_movies_using_the_configured_movie_metadata_refresh_mode");

        public override async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("MovieMetadataRefresh - Scheduled Task Execute");
            await Task.Yield();
            progress.Report(0);

            var tier2MaxConcurrentCount = Plugin.Instance.GetPluginOptions().GeneralOptions.Tier2MaxConcurrentCount;
            Logger?.Info("Tier2 Max Concurrent Count: " + tier2MaxConcurrentCount);

            var movies = Plugin.LibraryApi.FetchMovieMetadataRefreshTaskItems();

            IsRunning = true;

            var counters = new RefreshCounters();
            var total = (double)movies.Count;

            try
            {
                var workers = new Task[movies.Count];
                var workerIndex = 0;

                foreach (var movie in movies)
                {
                    if (!await TryEnterTier2Async(cancellationToken).ConfigureAwait(false)) return;

                    if (cancellationToken.IsCancellationRequested)
                    {
                        QueueManager.Tier2Semaphore.Release();
                        Logger?.Info("MovieMetadataRefresh - Scheduled Task Cancelled");
                        return;
                    }

                    var taskIndex = workerIndex + 1;
                    workers[workerIndex] = Task.Run(() => RefreshOneAsync(movie, taskIndex, total,
                        tier2MaxConcurrentCount, progress, counters, cancellationToken), cancellationToken);
                    workerIndex++;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                var allWorkers = Task.WhenAll(workers);
                await allWorkers.ConfigureAwait(false);
            }
            finally
            {
                IsRunning = false;
            }

            progress.Report(100.0);

            var succeeded = counters.Current - counters.Failed;
            Logger?.Info("MovieMetadataRefresh - Outcome: " +
                          ScheduledTaskFailurePolicy.Summary(succeeded, counters.Failed, 0));

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("MovieMetadataRefresh", succeeded, counters.Failed, 0);
            }

            Logger?.Info("MovieMetadataRefresh - Scheduled Task Complete");
        }

        /// <summary>
        /// Takes one tier 2 slot. Returns false when the task was cancelled while waiting, in
        /// which case no slot was taken and the caller stops handing out new items.
        /// </summary>
        private static async Task<bool> TryEnterTier2Async(CancellationToken cancellationToken)
        {
            try
            {
                await QueueManager.Tier2Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                // expected: the scheduled task was cancelled, so it stops taking new items.
                return false;
            }
        }

        private static async Task RefreshOneAsync(Movie movie, int taskIndex, double total,
            int tier2MaxConcurrentCount, IProgress<double> progress, RefreshCounters counters,
            CancellationToken cancellationToken)
        {
            try
            {
                await JitteredDelayAsync(tier2MaxConcurrentCount, cancellationToken).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested)
                {
                    Logger?.Info("MovieMetadataRefresh - Scheduled Task Cancelled");
                    return;
                }

                var refreshTask = Plugin.LibraryApi.RefreshMovieMetadata(movie, cancellationToken);
                await refreshTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                {
                    Logger?.Info("MovieMetadataRefresh - Scheduled Task Cancelled");
                }
                else
                {
                    Interlocked.Increment(ref counters.Failed);
                    Logger?.Warn("MovieMetadataRefresh - Item timed out: " + movie.Name);
                }
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref counters.Failed);
                Logger?.ErrorException("MovieMetadataRefresh - Item failed: " + movie.Name, e);
            }
            finally
            {
                QueueManager.Tier2Semaphore.Release();

                var currentCount = Interlocked.Increment(ref counters.Current);
                progress.Report(total > 0 ? currentCount / total * 100 : 100);
                Logger?.Info("MovieMetadataRefresh - Progress " + currentCount + "/" + total + " - " +
                             "Task " + taskIndex + ": " + movie.Path);
            }
        }

        /// <summary>
        /// Spreads the requests over the free tier 2 slots so a burst does not hit the server
        /// all at once.
        /// </summary>
        private static Task JitteredDelayAsync(int tier2MaxConcurrentCount, CancellationToken cancellationToken)
        {
            var freeSlots = Math.Max(0, tier2MaxConcurrentCount - QueueManager.Tier2Semaphore.CurrentCount);
            var delayMs = ConcurrentRandom.Next(0, freeSlots * MetadataApi.RequestIntervalMs);

            return Task.Delay(delayMs, cancellationToken);
        }
    }
}
