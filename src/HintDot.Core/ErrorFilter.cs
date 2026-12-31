using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Lets an error through once per session, and at most <see cref="MaxPerSession"/> distinct
    /// errors per session: a throwing <c>Update()</c> would otherwise report every frame (Aptabase's
    /// rule). Errors are told apart by type and <see cref="ErrorKey"/>, the key the server groups by,
    /// so a message carrying an id or an index does not make one bug look like many. What it holds back it
    /// counts, so the server learns how often each error came (<see cref="TakeRepeats"/>).
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> calls it under its own lock.</remarks>
    public sealed class ErrorFilter
    {
        /// <summary>Distinct errors reported per session.</summary>
        public const int MaxPerSession = 50;

        private readonly Dictionary<string, ReportedError> seen = new Dictionary<string, ReportedError>();

        /// <summary>When filtering errors, returns true for a new key within the session limit.</summary>
        public bool Admit(string type, string message, IList<StackFrame> frames)
        {
            return Admit(type, message, frames, DateTime.UtcNow) != null;
        }

        /// <summary>When filtering log lines, returns true for a new message key within the session limit.</summary>
        public bool AdmitLogged(string type, string message)
        {
            return AdmitLogged(type, message, DateTime.UtcNow) != null;
        }

        /// <summary>
        /// The error to send, the first time this type and first in-app frame (or, without one, this type and masked
        /// message) occur in the session, while under the cap: the caller sets its <see cref="ReportedError.EventId"/>.
        /// <c>null</c> for one that is not sent: a repeat, counted also past the cap, or a new error over it. Null
        /// arguments count as empty. <paramref name="now"/> is when it occurred, device time UTC.
        /// </summary>
        public ReportedError Admit(string type, string message, IList<StackFrame> frames, DateTime now)
        {
            string frame = ErrorKey.Frame(frames);
            string key = frame.Length > 0
                ? (type ?? string.Empty) + "\nframe\n" + frame
                : (type ?? string.Empty) + "\nmessage\n" + ErrorKey.Message(message);
            return Admit(key, now);
        }

        /// <summary>
        /// As <see cref="Admit(string, string, IList{StackFrame}, DateTime)"/> for a line of the game's log. It is keyed
        /// by its message, not its frame: one method often logs several different lines.
        /// </summary>
        public ReportedError AdmitLogged(string type, string message, DateTime now)
        {
            return Admit((type ?? string.Empty) + "\nmessage\n" + ErrorKey.Message(message), now);
        }

        private ReportedError Admit(string key, DateTime now)
        {
            if (seen.TryGetValue(key, out ReportedError known))
            {
                known.Repeats++;
                known.LastAt = now;
                return null;
            }

            if (seen.Count >= MaxPerSession)
            {
                return null;
            }

            var error = new ReportedError { LastAt = now };
            seen.Add(key, error);
            return error;
        }

        /// <summary>
        /// The errors that came again since the last call, each with its count of the whole session. Empty when none did.
        /// </summary>
        public List<ReportedError> TakeRepeats()
        {
            var repeated = new List<ReportedError>();
            foreach (ReportedError error in seen.Values)
            {
                if (error.Repeats > error.Taken)
                {
                    error.Taken = error.Repeats;
                    repeated.Add(error);
                }
            }

            return repeated;
        }

        /// <summary>Starts counting afresh: a new session began.</summary>
        public void Reset()
        {
            seen.Clear();
        }
    }

    /// <summary>An error the session sent, and how often it came again.</summary>
    public sealed class ReportedError
    {
        /// <summary>The <c>event_id</c> it was sent under. <c>null</c> until it was.</summary>
        public string EventId;

        /// <summary>How many times it came after the first, in the session so far.</summary>
        public long Repeats;

        /// <summary>When it last came, device time UTC.</summary>
        public DateTime LastAt;

        /* The count TakeRepeats last gave. */
        internal long Taken;
    }
}
