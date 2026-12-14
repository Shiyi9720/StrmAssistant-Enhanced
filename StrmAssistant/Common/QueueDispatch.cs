using System;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// How the queue workers hand one item's work to the thread pool.
    ///
    /// Every per-item worker releases the semaphore permit it owns (and, for media info, the
    /// pending marker) in its own finally block, so that release must NEVER depend on how the
    /// task was scheduled. <c>Task.Run(work, cancellationToken)</c> breaks the contract: when the
    /// token is already cancelled in the window between the worker's IsCancellationRequested
    /// check and the scheduling decision, Task.Run cancels the returned task without ever running
    /// the work - the finally never executes, the permit is lost for the lifetime of the process
    /// (the queue semaphores are long-lived statics whose limit is changed in place and never
    /// resets the in-use count) and a media info item stays pending until the plugin restarts.
    /// Dispatching without the token guarantees the work runs exactly once; the work checks the
    /// token itself and unwinds through its own finally.
    /// </summary>
    internal static class QueueDispatch
    {
        /// <summary>
        /// Schedules one per-item unit of queue work. The cancellation token is accepted for the
        /// call site's clarity but deliberately NOT forwarded to Task.Run (see the class
        /// documentation); the returned task always runs <paramref name="perItemWork"/>.
        /// </summary>
        internal static Task Start(Func<Task> perItemWork, CancellationToken cancellationToken)
        {
            if (perItemWork is null) throw new ArgumentNullException(nameof(perItemWork));

            // cancellationToken is intentionally dropped here: see the class documentation.
            return Task.Run(perItemWork);
        }
    }
}