using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Why a session the game never closed ended, as <c>session_end</c> says it: from the crash report, the
    /// system's record of the run and the freeze watch, in that order of trust.
    /// </summary>
    public readonly struct ExitCause
    {
        /* ApplicationExitInfo's reasons. */
        private const int ReasonLowMemory = 3;
        private const int ReasonCrash = 4;
        private const int ReasonNativeCrash = 5;
        private const int ReasonAnr = 6;
        private const int ReasonUserRequested = 10;
        private const int ReasonUserStopped = 11;

        /* RunningAppProcessInfo's importances of an app the player sees. */
        private const int ImportanceForeground = 100;
        private const int ImportanceVisible = 200;

        private ExitCause(string cause, bool anr, bool? foreground)
        {
            Cause = cause;
            Anr = anr;
            Foreground = foreground;
        }

        /// <summary><c>crash</c>, <c>hang</c>, <c>memory</c>, <c>user</c> or <c>unknown</c>.</summary>
        public string Cause { get; }

        /// <summary>True when Android closed the game as not responding.</summary>
        public bool Anr { get; }

        /// <summary>Whether the player saw the game as it ended. <c>null</c> without a record.</summary>
        public bool? Foreground { get; }

        /// <summary>The cause of the end of a session.</summary>
        /// <param name="crashed">a crash report of the session was found</param>
        /// <param name="exit">the system's record of its run (<see cref="Find"/>), or <c>null</c></param>
        /// <param name="stalled">the main thread was frozen when the session was last saved</param>
        public static ExitCause Of(bool crashed, ProcessExit exit, bool stalled)
        {
            bool? foreground = exit == null
                ? (bool?)null
                : exit.Importance == ImportanceForeground || exit.Importance == ImportanceVisible;
            int reason = exit?.Reason ?? 0;
            if (crashed || (reason == ReasonCrash || reason == ReasonNativeCrash))
            {
                return new ExitCause("crash", false, foreground);
            }

            if (reason == ReasonAnr)
            {
                return new ExitCause("hang", true, foreground);
            }

            if (reason == ReasonLowMemory)
            {
                return new ExitCause("memory", false, foreground);
            }

            if (stalled)
            {
                /* Closed by the player or the system while frozen: the freeze is why. */
                return new ExitCause("hang", false, foreground);
            }

            return new ExitCause(reason == ReasonUserRequested || reason == ReasonUserStopped ? "user" : "unknown",
                false, foreground);
        }

        /// <summary>
        /// The newest record of the run a session was played in: its process id, and a time not before the
        /// session's start, since the system gives an id again. <c>null</c> when there is none or the session's
        /// process id is not known (0, saved by an older SDK).
        /// </summary>
        public static ProcessExit Find(IEnumerable<ProcessExit> exits, SessionSnapshot session)
        {
            ProcessExit newest = null;
            if (exits == null || session.ProcessId == 0)
            {
                return null;
            }

            foreach (ProcessExit exit in exits)
            {
                if (exit != null && exit.ProcessId == session.ProcessId && exit.At >= session.StartedAt
                    && (newest == null || exit.At > newest.At))
                {
                    newest = exit;
                }
            }

            return newest;
        }
    }
}
