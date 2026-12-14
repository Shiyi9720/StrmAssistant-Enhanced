using System;

namespace StrmAssistant.Common
{
    /// <summary>
    /// The stop handshake between a feature toggle and a supervised queue worker.
    ///
    /// A worker that is stopped by cancelling its token only comes back when its completion path
    /// sees the task faulted or the restart flag armed. A stop that forgets the flag therefore
    /// loses the worker permanently: the stop runs while the old worker is still winding down, a
    /// re-enable arriving in that window finds the slot occupied and its start request returns,
    /// and once the slot clears nothing ever starts the worker again. Recording the restart
    /// request BEFORE the cancellation lets the completion path restart the worker as soon as the
    /// feature is enabled (ScheduleWorkerRestart still refuses while it stays off).
    /// </summary>
    internal static class WorkerStopSignal
    {
        /// <summary>
        /// Stops one supervised worker: records the restart request when a worker task is live,
        /// then cancels the token. Returns true when the request was recorded.
        /// </summary>
        internal static bool StopWithRestart(bool workerIsRunning, Action requestRestart,
            Action cancelToken)
        {
            if (requestRestart is null) throw new ArgumentNullException(nameof(requestRestart));
            if (cancelToken is null) throw new ArgumentNullException(nameof(cancelToken));

            if (workerIsRunning) requestRestart();

            cancelToken();

            return workerIsRunning;
        }

        /// <summary>
        /// The completion-callback decision for one exiting worker: restart when the task faulted
        /// or a stop recorded the restart request. The request is consumed either way, so a later
        /// unrelated stop cannot inherit it.
        /// </summary>
        internal static bool ShouldRestartOnExit(bool taskFaulted, ref bool restartRequested)
        {
            var shouldRestart = taskFaulted || restartRequested;
            restartRequested = false;

            return shouldRestart;
        }
    }
}