using System;
using System.Threading;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Writes an <see cref="EventQueue"/>'s buffered events to disk on a thread of its own, so that
    /// <c>Track</c> on the main thread never waits for the disk.
    /// </summary>
    /// <remarks>
    /// Wakes when signalled and at least once a second. A crash loses at most what was buffered since
    /// the last write. Thread-safe.
    /// </remarks>
    public sealed class QueueWriter : IDisposable
    {
        private static readonly TimeSpan Wake = TimeSpan.FromSeconds(1);

        private readonly EventQueue queue;
        private readonly AutoResetEvent signal = new AutoResetEvent(false);
        private readonly Thread thread;
        private volatile bool stopping;

        /// <summary>Starts the writer thread for <paramref name="queue"/>.</summary>
        public QueueWriter(EventQueue queue)
        {
            this.queue = queue;
            thread = new Thread(Run) { IsBackground = true, Name = "HintDotQueueWriter" };
            thread.Start();
        }

        /// <summary>Asks for a write soon. Never blocks.</summary>
        public void Signal()
        {
            signal.Set();
        }

        /// <summary>Stops the thread and writes what is left on the calling thread. Idempotent.</summary>
        public void Dispose()
        {
            if (stopping)
            {
                return;
            }

            stopping = true;
            signal.Set();
            thread.Join(Wake);
            queue.Persist();
        }

        private void Run()
        {
            while (!stopping)
            {
                signal.WaitOne(Wake);
                queue.Persist();
            }
        }
    }
}
