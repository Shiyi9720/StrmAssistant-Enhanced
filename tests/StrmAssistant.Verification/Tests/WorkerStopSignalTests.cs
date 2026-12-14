using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Regression coverage for P1-7. Stopping the IntroSkip worker must record the restart
    /// request BEFORE the token is cancelled, otherwise a re-enable that lands while the old
    /// worker is still winding down leaves the queue without a worker until the plugin reloads.
    /// The harness mirrors QueueManager's supervised-worker protocol (slot + start lock +
    /// completion callback + feature gate) and drives the real WorkerStopSignal decisions.
    /// </summary>
    internal static class WorkerStopSignalTests
    {
        public static void Run(TestRunner runner)
        {
            RestartRequestedBeforeCancel(runner);
            NoLiveWorkerNoRestartRequest(runner);
            OffThenOnRestartsWorker(runner);
            CancelOnlyNeverRestarts(runner);
            StoppedWorkerStaysDownWhileDisabled(runner);
            FaultedWorkerRestartsWithoutRequest(runner);
            RestartRequestConsumedOnce(runner);
        }

        private static void RestartRequestedBeforeCancel(TestRunner runner)
        {
            runner.Section("stop signal - restart request is recorded before the token is cancelled");

            var events = new List<string>();

            var armed = WorkerStopSignal.StopWithRestart(true, () => events.Add("request"),
                () => events.Add("cancel"));

            runner.Check("stop reports the restart request", armed);
            runner.EqualString("request precedes cancel", "request,cancel",
                string.Join(",", events));
        }

        private static void NoLiveWorkerNoRestartRequest(TestRunner runner)
        {
            runner.Section("stop signal - no restart request without a live worker");

            var requested = false;
            var cancelled = false;

            var armed = WorkerStopSignal.StopWithRestart(false, () => requested = true,
                () => cancelled = true);

            runner.Check("stop reports no restart request", !armed);
            runner.Check("nothing is requested when there is nothing to bring back", !requested);
            runner.Check("token is still cancelled", cancelled);
        }

        private static void OffThenOnRestartsWorker(TestRunner runner)
        {
            runner.Section("stop signal - off then on brings the worker back (P1-7)");

            var harness = new SupervisedWorkerHarness();

            harness.EnsureStarted();
            runner.Check("worker started", harness.Slot != null);

            // OFF: PlaySessionMonitor.Dispose -> QueueManager.StopIntroSkipWorker (request, then cancel).
            harness.StopWithRestart();

            // ON before the wind-down completes: the start request finds the slot occupied and
            // returns; only the recorded restart request can bring the worker back.
            harness.EnsureStarted();
            runner.EqualLong(
                "re-enable does not start a second worker while the old one is winding down", 1,
                harness.StartedCount);

            // The old worker now observes the cancellation and exits.
            harness.LetWorkerObserveCancellation();

            var restarted = SpinWait.SpinUntil(() => harness.StartedCount == 2,
                TimeSpan.FromSeconds(5));

            runner.Check("worker restarted after the feature was re-enabled", restarted);
            runner.EqualLong("exactly one restart was scheduled", 1,
                harness.RestartScheduledCount);
            runner.Check("the slot holds the new worker", harness.Slot != null);
        }

        /// <summary>
        /// The pre-fix Dispose behaviour: cancel without a restart request. With the slot
        /// occupied while the worker winds down, nothing ever starts it again - the worker is
        /// lost until the plugin reloads. This is the failure mode the request-first stop removes.
        /// </summary>
        private static void CancelOnlyNeverRestarts(TestRunner runner)
        {
            runner.Section("stop signal - cancel without a restart request never restarts (pre-fix)");

            var harness = new SupervisedWorkerHarness();

            harness.EnsureStarted();
            harness.StopWithCancelOnly();
            harness.LetWorkerObserveCancellation();

            var exited = SpinWait.SpinUntil(() => harness.Slot is null, TimeSpan.FromSeconds(5));

            runner.Check("worker exited", exited);
            runner.EqualLong("no replacement worker was started", 1, harness.StartedCount);
            runner.EqualLong("no restart was scheduled", 0, harness.RestartScheduledCount);
        }

        private static void StoppedWorkerStaysDownWhileDisabled(TestRunner runner)
        {
            runner.Section("stop signal - a restart request does not force a disabled feature back on");

            var harness = new SupervisedWorkerHarness { FeatureEnabled = false };

            harness.EnsureStarted();
            harness.StopWithRestart();
            harness.LetWorkerObserveCancellation();

            var exited = SpinWait.SpinUntil(() => harness.Slot is null, TimeSpan.FromSeconds(5));

            runner.Check("worker exited", exited);
            runner.EqualLong("no worker starts while the feature stays off", 1,
                harness.StartedCount);
            runner.EqualLong("no restart was scheduled", 0, harness.RestartScheduledCount);
        }

        private static void FaultedWorkerRestartsWithoutRequest(TestRunner runner)
        {
            runner.Section("stop signal - a faulted worker restarts even without an explicit request");

            var flag = false;

            runner.Check("fault always restarts the worker",
                WorkerStopSignal.ShouldRestartOnExit(true, ref flag));
            runner.Check("a clean stop without a request does not restart",
                !WorkerStopSignal.ShouldRestartOnExit(false, ref flag));
        }

        private static void RestartRequestConsumedOnce(TestRunner runner)
        {
            runner.Section("stop signal - the restart request is consumed by one exit");

            var flag = false;
            WorkerStopSignal.StopWithRestart(true, () => flag = true, () => { });

            var first = WorkerStopSignal.ShouldRestartOnExit(false, ref flag);
            var second = WorkerStopSignal.ShouldRestartOnExit(false, ref flag);

            runner.Check("first exit consumes the request and restarts", first);
            runner.Check("second exit does not inherit the request", !second);
            runner.Check("the request is cleared after consumption", !flag);
        }

        /// <summary>
        /// Minimal replica of QueueManager's supervised-worker protocol: a slot guarded by a
        /// start lock, a token-driven loop that parks until the test lets it observe the
        /// cancellation, and a completion callback that clears the slot, consumes the restart
        /// request through the production decision and restarts under the feature gate.
        /// </summary>
        private sealed class SupervisedWorkerHarness
        {
            private readonly object _startLock = new object();
            private readonly SemaphoreSlim _loopGate = new SemaphoreSlim(0);
            private bool _restartRequested;
            private CancellationTokenSource _tokenSource;

            public Task Slot { get; private set; }

            public bool FeatureEnabled { get; set; } = true;

            public int StartedCount { get; private set; }

            public int RestartScheduledCount { get; private set; }

            public void EnsureStarted()
            {
                lock (_startLock)
                {
                    if (Slot != null) return;

                    StartedCount++;
                    Slot = StartWorker();
                }
            }

            public void StopWithRestart()
            {
                WorkerStopSignal.StopWithRestart(Slot != null,
                    () => _restartRequested = true, () => _tokenSource?.Cancel());
            }

            public void StopWithCancelOnly()
            {
                _tokenSource?.Cancel();
            }

            public void LetWorkerObserveCancellation()
            {
                _loopGate.Release();
            }

            private Task StartWorker()
            {
                var tokenSource = new CancellationTokenSource();
                _tokenSource = tokenSource;

                var body = WorkerLoopAsync(tokenSource.Token);

                return body.ContinueWith(task =>
                {
                    Slot = null;

                    var shouldRestart =
                        WorkerStopSignal.ShouldRestartOnExit(task.IsFaulted, ref _restartRequested);

                    if (!shouldRestart || !FeatureEnabled) return;

                    RestartScheduledCount++;
                    EnsureStarted();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            private async Task WorkerLoopAsync(CancellationToken token)
            {
                // Parks until the test releases the gate, like the catch-up delay of the real
                // worker; the token is checked at the top of every iteration.
                while (!token.IsCancellationRequested)
                {
                    await _loopGate.WaitAsync().ConfigureAwait(false);
                }
            }
        }
    }
}