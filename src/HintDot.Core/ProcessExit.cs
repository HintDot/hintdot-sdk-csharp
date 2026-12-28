using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Why the system says an earlier run of the game ended, as Android 11 and later keeps it
    /// (<c>android.app.ApplicationExitInfo</c>). No other system tells it.
    /// </summary>
    public sealed class ProcessExit
    {
        /// <summary>The run's process id. The system gives it to another process later.</summary>
        public int ProcessId;

        /// <summary>When the run ended, device time UTC.</summary>
        public DateTime At;

        /// <summary>Android's reason, a <c>REASON_</c> constant of <c>ApplicationExitInfo</c>.</summary>
        public int Reason;

        /// <summary>
        /// How much the run mattered to the player as it ended, an <c>IMPORTANCE_</c> constant of
        /// <c>ActivityManager.RunningAppProcessInfo</c>.
        /// </summary>
        public int Importance;
    }
}
