using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace osu.Framework.Platform.Browser
{
    /// <summary>
    /// The page has one thread, so a thread cannot block until background work finishes: the work would
    /// never run. Where the framework or the game waits on a task, the browser build instead runs the
    /// queued background work itself, on the waiting thread, until the task completes.
    /// </summary>
    public static class BrowserThreading
    {
        // The runtime's own thread pool dispatch loop, which the page normally runs between frames.
        private static readonly Func<bool> dispatch = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),
            Type.GetType("System.Threading.ThreadPoolWorkQueue", true)!.GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Static)!);

        private static readonly Action requestWorker = (Action)Delegate.CreateDelegate(typeof(Action),
            typeof(ThreadPool).GetMethod("RequestWorkerThread", BindingFlags.NonPublic | BindingFlags.Static)!);

        /// <summary>Runs queued background work until <paramref name="task"/> completes.</summary>
        public static void RunUntilCompleted(Task task)
        {
            if (task.IsCompleted)
                return;

            while (!task.IsCompleted)
            {
                if (ThreadPool.PendingWorkItemCount == 0)
                {
                    throw new InvalidOperationException(
                        "Waiting for a task that no queued work will complete. On the page's single thread this would never finish.");
                }

                dispatch();
            }

            // Hand any remaining work back to the page's normal dispatch.
            if (ThreadPool.PendingWorkItemCount > 0)
                requestWorker();
        }

        /// <summary>Runs all queued background work.</summary>
        public static void RunPending()
        {
            while (ThreadPool.PendingWorkItemCount > 0)
                dispatch();
        }
    }
}
