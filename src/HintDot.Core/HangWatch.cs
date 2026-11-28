using System;
using System.Threading;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Notices that the main thread stopped ticking while the game was in the foreground: a freeze. The
    /// main thread reports each tick with <see cref="Beat"/>. <see cref="Check"/>, once a second on the
    /// watch's own thread, reports a stall once the last beat is <see cref="Threshold"/> old.
    /// </summary>
    /// <remarks>
    /// An unfocused or paused game is not watched: Unity may stop calling <c>Update</c> then. A gap in
    /// the checks themselves longer than the threshold means the whole process or the machine was
    /// suspended (sleep, a debugger), not a freeze, and starts the count again. One stall is reported once.
    /// The next beat ends it. Thread-safe.
    /// </remarks>
    public sealed class HangWatch : IDisposable
    {
        /// <summary>
        /// How long without a tick counts as a freeze: Windows calls a window "not responding" after
        /// 5 seconds without reading its messages (<c>IsHungAppWindow</c>).
        /// </summary>
        public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan Period = TimeSpan.FromSeconds(1);

        private readonly IClock clock;
        private readonly Func<DateTime, bool> onStall;
        private readonly object sync = new object();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);

        private DateTime lastBeat;
        private DateTime lastCheck;
        private bool armed;
        private bool reported;
        private Thread thread;

        /// <param name="clock">the device clock</param>
        /// <param name="onStall">called on the checking thread with the last beat's time. Returns
        /// <c>false</c> when it could not record the stall, and it is offered again at the next check</param>
        public HangWatch(IClock clock, Func<DateTime, bool> onStall)
        {
            this.clock = clock;
            this.onStall = onStall;
        }

        /// <summary>A main-thread tick at <paramref name="now"/>. <paramref name="active"/> is false while the game is unfocused or paused.</summary>
        public void Beat(DateTime now, bool active)
        {
            lock (sync)
            {
                lastBeat = now;
                armed = active;
                reported = false;
            }
        }

        /// <summary>Looks at the time since the last beat and reports a stall. Called once a second by <see cref="Run"/>, by hand in tests.</summary>
        public void Check()
        {
            DateTime now = clock.UtcNow;
            DateTime since;
            lock (sync)
            {
                bool suspended = lastCheck != default(DateTime) && now - lastCheck > Threshold;
                lastCheck = now;
                if (suspended)
                {
                    lastBeat = now;
                    return;
                }

                if (!armed || reported || now - lastBeat < Threshold)
                {
                    return;
                }

                reported = true;
                since = lastBeat;
            }

            if (!onStall(since))
            {
                lock (sync)
                {
                    reported = false;
                }
            }
        }

        /// <summary>Starts the background thread that calls <see cref="Check"/> every second. Idempotent.</summary>
        public void Run()
        {
            lock (sync)
            {
                if (thread != null)
                {
                    return;
                }

                thread = new Thread(Loop) { IsBackground = true, Name = "HintDot hang watch" };
                thread.Start();
            }
        }

        /// <summary>Stops the background thread, if running.</summary>
        public void Dispose()
        {
            stop.Set();
        }

        private void Loop()
        {
            while (!stop.WaitOne(Period))
            {
                try
                {
                    Check();
                }
                catch (Exception)
                {
                    /* The watch is a diagnostic: it never takes the game down. */
                }
            }
        }
    }
}
