using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Options.MediaInfoExtractOptions;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Shared mechanics for the fan-out style scheduled tasks. Every such task loops over a list
    /// of items, hands each item to a worker while holding one slot of a tier semaphore, and
    /// folds the per-item outcomes into a summary. The loop bodies differ per task, so this type
    /// exposes the bookkeeping pieces (queue slot handling, cancellation classification, the
    /// outcome counters, the "cooldown before releasing the slot" behaviour) instead of a fixed
    /// Execute pipeline.
    /// </summary>
    internal static class ScheduledTaskRunner
    {
        /// <summary>
        /// The pause between two worker spawns. Workers still overlap because the spawn loop is
        /// much faster than a single item, but a small stagger keeps the fan-out from being a
        /// thundering herd. The value is part of the observable pacing behaviour.
        /// </summary>
        internal static readonly TimeSpan SpawnStagger = TimeSpan.FromMilliseconds(10);

        /// <summary>
        /// The piece of the fan-out loop that is identical for every task: wait for a queue slot,
        /// give up when the token fired, otherwise call <paramref name="spawnWorker"/> to enqueue
        /// the item's worker and pace the loop. Returns false when the run must stop spawning.
        /// </summary>
        internal static async Task<bool> SpawnNextWorkerAsync(AsyncSemaphore queueGate,
            CancellationToken cancellationToken, Func<Task> spawnWorker)
        {
            if (!await TryTakeQueueSlot(queueGate, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                queueGate.Release();
                return false;
            }

            await spawnWorker().ConfigureAwait(false);

            await Task.Delay(SpawnStagger).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Drains the spawned workers and marks the run's progress bar complete. Every task logs
        /// its own outcome lines afterwards, so only the shared prefix lives here.
        /// </summary>
        internal static async Task DrainAndCompleteAsync(List<Task> spawnedWorkers, IProgress<double> progress)
        {
            await Task.WhenAll(spawnedWorkers).ConfigureAwait(false);

            progress.Report(100.0);
        }

        /// <summary>
        /// Takes one slot of <paramref name="queueGate"/>. The result says whether the caller may
        /// hand out the item at all: when the task token fired while waiting (or before it), the
        /// run is over and the caller must stop spawning.
        /// </summary>
        internal static async Task<bool> TryTakeQueueSlot(AsyncSemaphore queueGate,
            CancellationToken cancellationToken)
        {
            try
            {
                await queueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The wait was cut short because the scheduled task was cancelled; no slot was
                // taken, so nothing has to be given back.
                return false;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                queueGate.Release();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Waits out the per-item cooldown, swallowing the cancellation that can interrupt it.
        /// The item itself already finished; the delay only paces the next probe.
        /// </summary>
        internal static async Task WaitCooldownAsync(int seconds, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(seconds * 1000, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected: the cooldown delay was cancelled, so the run stops.
            }
        }

        /// <summary>
        /// Cooldown applies only when probing runs one item at a time; with a higher concurrency
        /// the delay would just serialize the parallel workers for nothing.
        /// </summary>
        internal static int? CooldownSecondsOrNull(int concurrency)
        {
            const int serializedConcurrency = 1;

            if (concurrency != serializedConcurrency)
            {
                return null;
            }

            return Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds;
        }

        /// <summary>True when the saved persist mode is anything but "off".</summary>
        internal static bool IsPersistModeEnabled(string persistMode)
        {
            var offModeName = PersistMediaInfoOptionName(PersistMediaInfoOption.None);

            return !string.Equals(persistMode, offModeName, StringComparison.Ordinal);
        }

        /// <summary>True when the saved persist mode selects the restore behaviour.</summary>
        internal static bool IsRestoreMode(string persistMode)
        {
            var restoreModeName = PersistMediaInfoOptionName(PersistMediaInfoOption.Restore);

            return string.Equals(persistMode, restoreModeName, StringComparison.Ordinal);
        }

        private static string PersistMediaInfoOptionName(PersistMediaInfoOption option)
        {
            return option.ToString();
        }
    }

    /// <summary>
    /// Outcome tallies shared by the workers of one scheduled-task run. Every field must be
    /// touched through <see cref="Interlocked"/> because the workers run concurrently.
    /// </summary>
    internal sealed class TaskRunCounters
    {
        private int _processed;
        private int _failed;
        private int _skipped;

        /// <summary>Items whose worker finished, regardless of outcome.</summary>
        public int Processed => _processed;

        public int Failed => _failed;

        public int Skipped => _skipped;

        public int NoteProcessed()
        {
            return Interlocked.Increment(ref _processed);
        }

        public void NoteFailure()
        {
            Interlocked.Increment(ref _failed);
        }

        public void NoteSkip()
        {
            Interlocked.Increment(ref _skipped);
        }

        /// <summary>Items that actually completed their work (neither failed nor skipped).</summary>
        public int Successful()
        {
            return _processed - _failed - _skipped;
        }

        /// <summary>
        /// Fraction of the run that has completed, as a percentage. <paramref name="total"/> is
        /// the item count the run started with; workers report with the count this call returns.
        /// </summary>
        public double ProgressPercent(int processedSoFar, double total)
        {
            return processedSoFar / total * 100;
        }
    }

    /// <summary>
    /// The per-item worker wrapper used by the fan-out tasks: it decides whether a cancellation
    /// belongs to the whole task or to this item's timeout, routes the exception into the
    /// counters, releases the queue slot and reports progress in the finally block, mirroring the
    /// original behaviour where those steps run no matter how the item ended.
    /// </summary>
    internal abstract class TaskItemWorker<TItem> where TItem : BaseItem
    {
        private static ILogger WorkerLog => Plugin.Instance?.Logger;

        private readonly TaskRunCounters _counters;
        private readonly double _total;
        private readonly IProgress<double> _progress;
        private readonly AsyncSemaphore _queueGate;
        private readonly string _logPrefix;
        private readonly CancellationToken _cancellationToken;

        protected TaskItemWorker(TaskRunCounters counters, double total, IProgress<double> progress,
            AsyncSemaphore queueGate, string logPrefix, CancellationToken cancellationToken)
        {
            _counters = counters;
            _total = total;
            _progress = progress;
            _queueGate = queueGate;
            _logPrefix = logPrefix;
            _cancellationToken = cancellationToken;
        }

        /// <summary>The work itself; may throw, including <see cref="OperationCanceledException"/>.</summary>
        protected abstract Task RunItemAsync(TItem item);

        /// <summary>The token the worker honours; item timeouts surface through it.</summary>
        protected CancellationToken Cancellation => _cancellationToken;

        /// <summary>Counts one item as failed (provider unavailable, timeout, error).</summary>
        protected void NoteFailure()
        {
            _counters.NoteFailure();
        }

        /// <summary>Counts one item as deliberately skipped.</summary>
        protected void NoteSkip()
        {
            _counters.NoteSkip();
        }

        /// <summary>Cooldown decision made after the item finished; null means no delay.</summary>
        protected virtual int? CooldownSeconds(TItem item)
        {
            return null;
        }

        /// <summary>True when the progress line should be suppressed (restore mode runs stay quiet).</summary>
        protected virtual bool LogProgress()
        {
            return true;
        }

        public async Task RunAsync(TItem item, int taskIndex)
        {
            await Task.Run(async () =>
            {
                try
                {
                    if (_cancellationToken.IsCancellationRequested)
                    {
                        WorkerLog?.Info(_logPrefix + " - Scheduled Task Cancelled");
                        return;
                    }

                    await RunItemAsync(item).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (ScheduledTaskFailurePolicy.IsTaskCancellation(_cancellationToken))
                    {
                        WorkerLog?.Info(_logPrefix + " - Scheduled Task Cancelled");
                    }
                    else
                    {
                        _counters.NoteFailure();
                        WorkerLog?.Warn(_logPrefix + " - Item timed out: " + Describe(item));
                    }
                }
                catch (Exception e)
                {
                    _counters.NoteFailure();
                    WorkerLog?.ErrorException(_logPrefix + " - Item failed: " + Describe(item), e);
                }
                finally
                {
                    var cooldownSeconds = CooldownSeconds(item);
                    if (cooldownSeconds.HasValue)
                    {
                        await ScheduledTaskRunner.WaitCooldownAsync(cooldownSeconds.Value, _cancellationToken)
                            .ConfigureAwait(false);
                    }

                    _queueGate.Release();

                    var processedCount = _counters.NoteProcessed();
                    _progress.Report(_counters.ProgressPercent(processedCount, _total));

                    if (LogProgress())
                    {
                        WorkerLog?.Info(_logPrefix + " - Progress " + processedCount + "/" + _total +
                                     " - Task " + taskIndex + ": " + PathOf(item));
                    }
                }
            }).ConfigureAwait(false);
        }

        /// <summary>"Name - Path" text used by the timeout and failure log lines.</summary>
        protected static string Describe(BaseItem item)
        {
            return item.Name + " - " + item.Path;
        }

        protected static string PathOf(BaseItem item)
        {
            return item.Path;
        }

        protected string Warn(string message)
        {
            WorkerLog?.Warn(message);
            return message;
        }

        protected string Info(string message)
        {
            WorkerLog?.Info(message);
            return message;
        }
    }
}
