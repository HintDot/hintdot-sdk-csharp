using System;
using System.Threading;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Notices that the main thread stopped ticking while the game was in the foreground: a freeze. The
    /// main thread reports each tick with <see cref="Beat"/>, which returns the freeze it ended.
    /// <see cref="Check"/>, twice a second on the watch's own thread, reports a stall once the last beat is
    /// <see cref="Threshold"/> old, for the game that never comes back.
    /// </summary>
    /// <remarks>
    /// An unfocused or paused game is not watched: Unity may stop calling <c>Update</c> then. A gap in
    /// the checks themselves longer than the threshold means the whole process or the machine was
    /// suspended (sleep, a debugger), not a freeze, and starts the count again. One stall is reported once.
    /// The next beat ends it. A freeze the game came back from is held to a stricter rule: any gap in the checks
    /// over <see cref="MaxCheckGap"/> during it drops it, as a short suspension looks the same. Thread-safe.
    /// </remarks>
    public sealed class HangWatch : IDisposable
    {
        /// <summary>
        /// How long without a tick counts as a freeze: Windows calls a window "not responding" after
        /// 5 seconds without reading its messages (<c>IsHungAppWindow</c>).
        /// </summary>
        public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(5);

        /// <summary>How long a freeze the game came back from must have lasted to be reported by <see cref="Beat"/>.</summary>
        public static readonly TimeSpan SurvivedThreshold = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The longest gap between two checks that still proves the process was running. Over it the process may have
        /// been suspended or the clock set forward, and the time without a tick says nothing.
        /// </summary>
        public static readonly TimeSpan MaxCheckGap = TimeSpan.FromSeconds(1.5);

        private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(500);

        private readonly IClock clock;
        private readonly Func<DateTime, bool> onStall;
        private readonly object sync = new object();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);

        private DateTime lastBeat;
        private DateTime lastCheck;
        private bool armed;
        private bool reported;

        /* A tick came since Reset: the time before the first one is loading, not a freeze. */
        private bool ticked;

        /* The longest gap between checks since the last beat. */
        private TimeSpan longestGap;
        private Thread thread;

        /// <param name="clock">the device clock</param>
        /// <param name="onStall">called on the checking thread with the last beat's time. Returns
        /// <c>false</c> when it could not record the stall, and it is offered again at the next check</param>
        public HangWatch(IClock clock, Func<DateTime, bool> onStall)
        {
            this.clock = clock;
            this.onStall = onStall;
        }

        /// <summary>
        /// Starts the count again at <paramref name="now"/>, as if the game had not ticked yet: at the start and at each
        /// new session. The time up to the next <see cref="Beat"/> is never returned as a freeze, but a stall in it
        /// is still reported by <see cref="Check"/>.
        /// </summary>
        public void Reset(DateTime now, bool active)
        {
            lock (sync)
            {
                Restart(now, active);
                ticked = false;
            }
        }

        /// <summary>
        /// A main-thread tick at <paramref name="now"/>. <paramref name="active"/> is false while the game is
        /// unfocused or paused. Returns the freeze this tick ended, <see cref="SurvivedThreshold"/> or longer, or
        /// <c>null</c>. The game must have been active at its start, whatever <paramref name="active"/> says now.
        /// </summary>
        public Freeze? Beat(DateTime now, bool active)
        {
            lock (sync)
            {
                TimeSpan silent = now - lastBeat;
                TimeSpan gap = now - lastCheck > longestGap ? now - lastCheck : longestGap;
                Freeze? ended = ticked && armed && silent >= SurvivedThreshold && gap <= MaxCheckGap
                    ? new Freeze(lastBeat, silent)
                    : (Freeze?)null;
                Restart(now, active);
                ticked = true;
                return ended;
            }
        }

        private void Restart(DateTime now, bool active)
        {
            lastBeat = now;
            armed = active;
            reported = false;
            longestGap = TimeSpan.Zero;
        }

        /// <summary>Looks at the time since the last beat and reports a stall. Called twice a second by <see cref="Run"/>, by hand in tests.</summary>
        public void Check()
        {
            DateTime now = clock.UtcNow;
            DateTime since;
            lock (sync)
            {
                TimeSpan gap = lastCheck == default(DateTime) ? TimeSpan.Zero : now - lastCheck;
                bool suspended = gap > Threshold;
                if (gap > longestGap)
                {
                    longestGap = gap;
                }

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

        /// <summary>Starts the background thread that calls <see cref="Check"/> every half a second. Idempotent.</summary>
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
