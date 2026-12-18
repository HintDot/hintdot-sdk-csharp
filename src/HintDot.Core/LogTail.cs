using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The game's last log lines, kept in memory for a player's message that attaches them
    /// (<see cref="HintDotClient.SendFeedback"/>). Never written to disk, never sent otherwise.
    /// </summary>
    /// <remarks>
    /// Every absolute path is cut to its file name as the line comes in (<see cref="CrashLog.Scrub"/>), so nothing
    /// that may name the player is kept. Thread-safe.
    /// </remarks>
    public sealed class LogTail
    {
        /// <summary>The kept lines, at most this many characters together with their line breaks.</summary>
        public const int MaxLength = 4096;

        private readonly LinkedList<string> lines = new LinkedList<string>();
        private readonly object gate = new object();
        private int length;

        /// <summary>
        /// Keeps one line, dropping the oldest ones past <see cref="MaxLength"/>. A longer line keeps its end.
        /// <c>null</c> and empty lines are ignored.
        /// </summary>
        public void Add(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            string kept = CrashLog.Scrub(line.TrimEnd());
            if (kept.Length == 0)
            {
                return;
            }

            if (kept.Length > MaxLength)
            {
                kept = kept.Substring(kept.Length - MaxLength);
                if (char.IsLowSurrogate(kept[0]))
                {
                    kept = kept.Substring(1);
                }
            }

            lock (gate)
            {
                lines.AddLast(kept);
                length += Cost(kept);
                while (length - 1 > MaxLength && lines.Count > 1)
                {
                    length -= Cost(lines.First.Value);
                    lines.RemoveFirst();
                }
            }
        }

        /// <summary>The kept lines, oldest first, one per line. Empty when none are kept.</summary>
        public string Text()
        {
            lock (gate)
            {
                return string.Join("\n", lines);
            }
        }

        /// <summary>Forgets every kept line.</summary>
        public void Clear()
        {
            lock (gate)
            {
                lines.Clear();
                length = 0;
            }
        }

        /* A line and the break after it: the last line's break is not sent, hence the 1 off in the check. */
        private static int Cost(string line)
        {
            return line.Length + 1;
        }
    }
}
