using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Regression coverage for P1-6. Every per-item queue worker releases the semaphore permit
    /// it owns (and, for media info, the pending marker) in its own finally block, so the
    /// dispatch must always run the work: Task.Run(work, alreadyCancelledToken) skips the work
    /// entirely and both the permit and the marker leak for the lifetime of the process.
    /// </summary>
    internal static class QueueDispatchTests
    {
        public static void Run(TestRunner runner)
        {
            CancelledBeforeDispatchStillReleases(runner);
            CancelledDuringWorkStillReleases(runner);
            FaultedWorkStillReleases(runner);
            OldTokenBoundDispatchLeaks(runner);
            AsyncWorkIsAwaited(runner);
        }

        private static void CancelledBeforeDispatchStillReleases(TestRunner runner)
        {
            runner.Section("dispatch - token cancelled before scheduling still releases permit and pending");

            var semaphore = new AsyncSemaphore(1);
            var pending = new ConcurrentDictionary<long, byte>();
            var source = new CancellationTokenSource();

            // The worker acquired the item's permit and registered its pending marker; the token
            // is cancelled in the window before the dispatch is scheduled.
            semaphore.WaitAsync(source.Token).GetAwaiter().GetResult();
            MediaInfoQueueAdmission.TryEnqueue(pending, 42, () => { });
            source.Cancel();

            var ran = 0;

            var task = QueueDispatch.Start(async () =>
            {
                Interlocked.Increment(ref ran);

                try
                {
                    // Mirrors ProcessMediaInfoItemAsync: the work observes the token itself.
                    if (source.Token.IsCancellationRequested) return;

                    await Task.Yield();
                }
                finally
                {
                    semaphore.Release();
                    MediaInfoQueueAdmission.Complete(pending, 42);
                }
            }, source.Token);

            task.GetAwaiter().GetResult();

            runner.EqualLong("work ran exactly once despite the cancelled token", 1, ran);
            runner.EqualLong("permit restored after the cancelled dispatch", 1, semaphore.CurrentCount);
            runner.Check("pending marker completed after the cancelled dispatch", !pending.ContainsKey(42));
            runner.Check("dispatch task did not end up cancelled", !task.IsCanceled);
        }

        private static void CancelledDuringWorkStillReleases(TestRunner runner)
        {
            runner.Section("dispatch - token cancelled while the work runs still releases permit and pending");

            var semaphore = new AsyncSemaphore(2);
            var pending = new ConcurrentDictionary<long, byte>();
            var source = new CancellationTokenSource();

            semaphore.WaitAsync().GetAwaiter().GetResult();
            MediaInfoQueueAdmission.TryEnqueue(pending, 7, () => { });

            var began = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var task = QueueDispatch.Start(async () =>
            {
                try
                {
                    began.SetResult(true);

                    await Task.Delay(Timeout.Infinite, source.Token);
                }
                catch (OperationCanceledException)
                {
                    // expected: the work is cancelled mid-flight.
                }
                finally
                {
                    semaphore.Release();
                    MediaInfoQueueAdmission.Complete(pending, 7);
                }
            }, source.Token);

            began.Task.GetAwaiter().GetResult();
            source.Cancel();
            task.GetAwaiter().GetResult();

            runner.EqualLong("permit restored after mid-flight cancellation", 2, semaphore.CurrentCount);
            runner.Check("pending marker completed after mid-flight cancellation", !pending.ContainsKey(7));
        }

        private static void FaultedWorkStillReleases(TestRunner runner)
        {
            runner.Section("dispatch - a faulting work unit still releases permit and pending");

            var semaphore = new AsyncSemaphore(1);
            var pending = new ConcurrentDictionary<long, byte>();

            semaphore.WaitAsync().GetAwaiter().GetResult();
            MediaInfoQueueAdmission.TryEnqueue(pending, 11, () => { });

            var task = QueueDispatch.Start(async () =>
            {
                try
                {
                    await Task.Yield();

                    throw new InvalidOperationException("worker failure");
                }
                finally
                {
                    semaphore.Release();
                    MediaInfoQueueAdmission.Complete(pending, 11);
                }
            }, CancellationToken.None);

            var faulted = false;
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                faulted = true;
            }

            runner.Check("work failure is observed by the caller", faulted);
            runner.EqualLong("permit restored after the fault", 1, semaphore.CurrentCount);
            runner.Check("pending marker completed after the fault", !pending.ContainsKey(11));
        }

        /// <summary>
        /// Documents the exact pre-fix pattern. This check is about the platform behaviour the
        /// fix relies on: a token-bound dispatch neither runs the work nor fails loudly, which is
        /// why the queue's release can never live behind Task.Run's token parameter.
        /// </summary>
        private static void OldTokenBoundDispatchLeaks(TestRunner runner)
        {
            runner.Section("dispatch - root cause: Task.Run(work, cancelled token) skips the work");

            var semaphore = new AsyncSemaphore(1);
            var pending = new ConcurrentDictionary<long, byte>();
            var source = new CancellationTokenSource();

            semaphore.WaitAsync().GetAwaiter().GetResult();
            MediaInfoQueueAdmission.TryEnqueue(pending, 5, () => { });
            source.Cancel();

            var ran = 0;

            var task = Task.Run(() =>
            {
                Interlocked.Increment(ref ran);

                semaphore.Release();
                MediaInfoQueueAdmission.Complete(pending, 5);
            }, source.Token);

            var canceled = false;
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            runner.Check("token-bound dispatch ends cancelled without running the work",
                canceled && ran == 0);
            runner.EqualLong("permit stays leaked (the bug QueueDispatch removes)", 0,
                semaphore.CurrentCount);
            runner.Check("pending marker stays stranded (the bug QueueDispatch removes)",
                pending.ContainsKey(5));
        }

        private static void AsyncWorkIsAwaited(TestRunner runner)
        {
            runner.Section("dispatch - async work units are awaited to completion");

            var completed = 0;
            var order = new ConcurrentQueue<int>();

            var task = QueueDispatch.Start(async () =>
            {
                order.Enqueue(1);
                await Task.Delay(10);
                order.Enqueue(2);
                Interlocked.Increment(ref completed);
            }, CancellationToken.None);

            task.GetAwaiter().GetResult();

            runner.EqualLong("async work completed before the dispatch task returned", 1, completed);
            runner.EqualString("async steps ran in order", "1,2", string.Join(",", order));
        }
    }
}