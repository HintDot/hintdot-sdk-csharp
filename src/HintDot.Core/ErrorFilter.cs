using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Lets an error through once per session, and at most <see cref="MaxPerSession"/> distinct
    /// errors per session: a throwing <c>Update()</c> would otherwise report every frame (Aptabase's
    /// rule). Errors are told apart by type and <see cref="ErrorKey"/>, the key the server groups by,
    /// so a message carrying an id or an index does not make one bug look like many.
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> calls it under its own lock.</remarks>
    public sealed class ErrorFilter
    {
        /// <summary>Distinct errors reported per session.</summary>
        public const int MaxPerSession = 50;

        private readonly HashSet<string> seen = new HashSet<string>();

        /// <summary>
        /// True the first time this type and first in-app frame (or, without one, this type and masked
        /// message) occur in the session, while under the cap. Null arguments count as empty.
        /// </summary>
        public bool Admit(string type, string message, IList<StackFrame> frames)
        {
            if (seen.Count >= MaxPerSession)
            {
                return false;
            }

            string frame = ErrorKey.Frame(frames);
            string key = frame.Length > 0
                ? (type ?? string.Empty) + "\nframe\n" + frame
                : (type ?? string.Empty) + "\nmessage\n" + ErrorKey.Message(message);
            return seen.Add(key);
        }

        /// <summary>
        /// True the first time this type and masked message occur in the session, while under the cap. A
        /// logged line is keyed by its message, not its frame: one method often logs several different lines.
        /// Null arguments count as empty.
        /// </summary>
        public bool AdmitLogged(string type, string message)
        {
            if (seen.Count >= MaxPerSession)
            {
                return false;
            }

            return seen.Add((type ?? string.Empty) + "\nmessage\n" + ErrorKey.Message(message));
        }

        /// <summary>Starts counting afresh: a new session began.</summary>
        public void Reset()
        {
            seen.Clear();
        }
    }
}
