using System;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The timing of one play session on a desktop: engaged time, the 30-minute inactivity
    /// timeout and the numbering of events. Knows nothing of events
    /// or files. <see cref="HintDotClient"/> turns its transitions into <c>session_start</c> and
    /// <c>session_end</c>.
    /// </summary>
    /// <remarks>
    /// The game is active while it has focus and is not paused. Only active time counts as engaged
    /// time. A gap of <see cref="Timeout"/> or more between two calls while active (the process was
    /// frozen: the laptop slept) counts as inactivity from the last call. Not thread-safe:
    /// <see cref="HintDotClient"/> calls it under its own lock.
    /// </remarks>
    public sealed class SessionTracker
    {
        /// <summary>Inactive this long, the session is over (PostHog's inactivity timeout).</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

        private bool focused = true;
        private bool paused;
        private DateTime mark;

        /* Engaged ticks short of a whole millisecond, carried to the next call: a game calls every frame. */
        private long engagedRemainder;
        private DateTime? inactiveSince;
        private SessionSnapshot current;

        /// <summary>The open session as it stands, or <c>null</c> when none is open.</summary>
        public SessionSnapshot Current => current == null ? null : Copy(current);

        /// <summary>True while a session is open. Copies nothing, so it may be asked every frame.</summary>
        public bool IsOpen => current != null;

        /// <summary>True while the game has focus and is not paused.</summary>
        public bool Active => focused && !paused;

        /// <summary>Opens a session at <paramref name="now"/>. The previous one, if any, is forgotten.</summary>
        public void Begin(string id, DateTime now)
        {
            current = new SessionSnapshot { Id = id, StartedAt = now, LastActivity = now };
            mark = now;
            engagedRemainder = 0;
            inactiveSince = Active ? (DateTime?)null : now;
        }

        /// <summary>The <c>seq</c> for the next event of the open session.</summary>
        /// <exception cref="InvalidOperationException">no session is open</exception>
        public long NextSeq()
        {
            if (current == null)
            {
                throw new InvalidOperationException("No session is open.");
            }

            return current.NextSeq++;
        }

        /// <summary>
        /// Counts the time up to <paramref name="now"/>. Returns the moment the open session went
        /// inactive when it has been inactive for <see cref="Timeout"/> by now, else <c>null</c>.
        /// </summary>
        public DateTime? Advance(DateTime now)
        {
            if (current == null)
            {
                mark = now;
                return null;
            }

            if (Active)
            {
                TimeSpan gap = now - mark;
                if (gap >= Timeout)
                {
                    /* Frozen, not played: the session went quiet at the last call. */
                    inactiveSince = mark;
                    mark = now;
                    return inactiveSince;
                }

                if (gap > TimeSpan.Zero)
                {
                    long ticks = engagedRemainder + gap.Ticks;
                    current.EngagedMs += ticks / TimeSpan.TicksPerMillisecond;
                    engagedRemainder = ticks % TimeSpan.TicksPerMillisecond;
                }

                current.LastActivity = now;
            }

            mark = now;
            if (!Active && inactiveSince.HasValue && now - inactiveSince.Value >= Timeout)
            {
                return inactiveSince;
            }

            return null;
        }

        /// <summary>
        /// Applies a focus change at <paramref name="now"/>. Returns as <see cref="Advance"/> does, for
        /// the time before the change.
        /// </summary>
        public DateTime? SetFocus(bool hasFocus, DateTime now)
        {
            DateTime? timedOut = Advance(now);
            focused = hasFocus;
            Transition(now);
            return timedOut;
        }

        /// <summary>
        /// Applies a pause change at <paramref name="now"/>. Returns as <see cref="Advance"/> does, for
        /// the time before the change.
        /// </summary>
        public DateTime? SetPause(bool isPaused, DateTime now)
        {
            DateTime? timedOut = Advance(now);
            paused = isPaused;
            Transition(now);
            return timedOut;
        }

        /// <summary>
        /// Marks the game focused and not paused at <paramref name="now"/>, whatever the engine last
        /// reported: the engine may report a focus loss and never the return (seen in the Unity Editor,
        /// 2026-11-22). Returns as <see cref="Advance"/> does, for the time before the change.
        /// </summary>
        public DateTime? Resume(DateTime now)
        {
            DateTime? timedOut = Advance(now);
            focused = true;
            paused = false;
            Transition(now);
            return timedOut;
        }

        /// <summary>Closes the open session and returns its final numbers. <c>null</c> when none was open.</summary>
        public SessionSnapshot End()
        {
            SessionSnapshot ended = current;
            current = null;
            inactiveSince = null;
            return ended;
        }

        private void Transition(DateTime now)
        {
            if (Active)
            {
                inactiveSince = null;
                if (current != null)
                {
                    current.LastActivity = now;
                }
            }
            else if (!inactiveSince.HasValue)
            {
                inactiveSince = now;
            }
        }

        private static SessionSnapshot Copy(SessionSnapshot s)
        {
            return new SessionSnapshot
            {
                Id = s.Id,
                StartedAt = s.StartedAt,
                LastActivity = s.LastActivity,
                EngagedMs = s.EngagedMs,
                NextSeq = s.NextSeq,
            };
        }
    }
}
