using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The start of the game as the first session of its process carries it: how far it got and how long it took,
    /// counted from the start of the process. Saved with the session, so a game that crashed while loading still
    /// sends it on the next launch.
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> uses it under its own lock.</remarks>
    public sealed class GameStart
    {
        /// <summary><see cref="Stage"/>: the session began, the first scene is not on screen yet.</summary>
        public const int Began = 1;

        /// <summary><see cref="Stage"/>: the first frame of the first scene was reached.</summary>
        public const int FirstFrame = 2;

        /// <summary><see cref="Stage"/>: the game said the player can play.</summary>
        public const int Ready = 3;

        /// <summary>The longest time sent. A longer one is a debugger or a machine put to sleep while loading.</summary>
        public static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);

        /// <summary>The furthest stage reached: <see cref="Began"/>, <see cref="FirstFrame"/> or <see cref="Ready"/>.</summary>
        public int Stage = Began;

        /* Reached in this run, whether its time was known or not. Not saved: a saved start is only sent. */
        private bool firstFrameReached;
        private bool readyReached;

        /// <summary>Milliseconds to the first frame. <c>null</c> when not reached or not known.</summary>
        public long? FirstFrameMs;

        /// <summary>Milliseconds until the player could play. <c>null</c> when not reached or not known.</summary>
        public long? ReadyMs;

        /// <summary>True on the first launch of this build on this device.</summary>
        public bool FirstOfBuild;

        /// <summary><paramref name="ms"/> when it is above 0 and at most <see cref="Longest"/>, else <c>null</c>. Pure.</summary>
        public static long? InRange(long? ms)
        {
            return ms > 0 && ms <= (long)Longest.TotalMilliseconds ? ms : null;
        }

        /// <summary>
        /// The <c>session_end</c> properties of <paramref name="start"/>: <c>start_stage</c>, <c>start_ms</c> and
        /// <c>start_ready_ms</c> where known, and <c>start_first</c> 1 on the first launch of the build. Nothing for
        /// <c>null</c>. Pure.
        /// </summary>
        public static void AddProps(GameStart start, IDictionary<string, object> props)
        {
            if (start == null)
            {
                return;
            }

            props["start_stage"] = (long)start.Stage;
            if (start.FirstFrameMs.HasValue)
            {
                props["start_ms"] = start.FirstFrameMs.Value;
            }

            if (start.ReadyMs.HasValue)
            {
                props["start_ready_ms"] = start.ReadyMs.Value;
            }

            if (start.FirstOfBuild)
            {
                props["start_first"] = 1L;
            }
        }

        /*
         * Reaches `stage` (FirstFrame or Ready) at `ms` after the process start. The stage never goes back, and the
         * two are timed apart: a game may be ready before its first frame. False when it was reached before.
         */
        internal bool Reach(int stage, long? ms)
        {
            bool ready = stage == Ready;
            if (ready ? readyReached : firstFrameReached)
            {
                return false;
            }

            if (ready)
            {
                readyReached = true;
                ReadyMs = InRange(ms);
            }
            else
            {
                firstFrameReached = true;
                FirstFrameMs = InRange(ms);
            }

            Stage = Math.Max(Stage, stage);
            return true;
        }

        internal GameStart Copy()
        {
            return (GameStart)MemberwiseClone();
        }
    }
}
