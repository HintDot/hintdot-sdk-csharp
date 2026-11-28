using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace HintDotSdk.Core
{
    /// <summary>
    /// What the crashed run's <c>Player.log</c> says about the crash: Unity's crash handler writes the
    /// native stack into it (between <c>========== OUTPUTTING STACK TRACE</c> and <c>END OF STACKTRACE</c>,
    /// one <c>0x… (Module) function</c> line per frame) and keeps a copy beside the minidump.
    /// </summary>
    /// <remarks>
    /// Nothing that may name the player leaves the device: every absolute path is cut to its file name,
    /// frame addresses (different on every run) are dropped, and the size is capped. Thread-safe.
    /// </remarks>
    public static class CrashLog
    {
        /// <summary>The log lines before the crash that are kept, at most.</summary>
        public const int MaxLines = 30;

        /// <summary>The kept log lines, at most this many characters together.</summary>
        public const int MaxLogLength = 4096;

        /* Larger logs are read from their end only: the crash is always last. */
        private const long MaxRead = 512 * 1024;

        private const string StackStart = "========== OUTPUTTING STACK TRACE";
        private const string StackEnd = "========== END OF STACKTRACE";

        /* Unity's marker of a crash, then the module list its symbol loader prints before the stack. */
        private const string CrashMarker = "Crash!!!";

        private static readonly Regex Frame = new Regex(@"^0x[0-9A-Fa-f]+ \(([^)]+)\) ?(.*)$", RegexOptions.CultureInvariant);

        /*
         * What Unity writes after a logged message: the managed call stack of the Debug.Log call, one
         * "Class:Method(Args)" per line, and in some builds "(Filename: … Line: n)". Not the message: it
         * would fill the kept lines with frames of the logging itself.
         */
        private static readonly Regex LogCallFrame = new Regex(
            @"^(?:[\w.<>`\[\],+]+:[\w.<>`]+ ?\(.*\)(?: \(at .*\))?|\(Filename: .* Line: -?\d+\))$",
            RegexOptions.CultureInvariant);

        /*
         * An absolute Windows or POSIX path. A folder may hold spaces ("C:\Users\Jane Doe\...") as long as a
         * separator follows. The last part ends at a space, quote or bracket, and keeps a ":123" line number.
         */
        private static readonly Regex AbsolutePath = new Regex(
            @"(?:[A-Za-z]:[\\/]|\\\\|/(?:Users|home|Volumes|mnt|tmp|private|var)/)(?:[^\\/\r\n'""\[\]\(\)]*[\\/])*[^\s\\/'""\[\]\(\)]*",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// The crash's stack and the log lines before it from <paramref name="playerLog"/>. Both empty when
        /// the file is missing, unreadable or holds no crash. Never throws for I/O.
        /// </summary>
        /// <param name="playerLog">the <c>Player.log</c> in the crash report's folder</param>
        /// <param name="stack">one frame per line: module, then the function and source when Unity knew them</param>
        /// <param name="log">up to <see cref="MaxLines"/> lines written before the crash</param>
        public static void Read(string playerLog, out string stack, out string log)
        {
            stack = string.Empty;
            log = string.Empty;
            string[] lines = Lines(playerLog);
            if (lines == null)
            {
                return;
            }

            int start = LastIndexOf(lines, StackStart, lines.Length);
            if (start < 0)
            {
                return;
            }

            stack = Frames(lines, start);
            int crash = LastIndexOf(lines, CrashMarker, start);
            log = Before(lines, crash >= 0 ? crash : start);
        }

        /// <summary>
        /// <paramref name="text"/> with every absolute path cut to its last part
        /// (<c>C:\Users\name\Game\file.cpp</c> becomes <c>file.cpp</c>).
        /// </summary>
        public static string Scrub(string text)
        {
            return string.IsNullOrEmpty(text) ? text : AbsolutePath.Replace(text, match => FileName(match.Value));
        }

        private static string[] Lines(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return null;
                }

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long from = Math.Max(0, stream.Length - MaxRead);
                    stream.Position = from;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        string text = reader.ReadToEnd();
                        return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                    }
                }
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static int LastIndexOf(string[] lines, string marker, int before)
        {
            for (int i = before - 1; i >= 0; i--)
            {
                if (lines[i].StartsWith(marker, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        /* "UnityPlayer (function-name not available)", "GameAssembly Inventory_Equip [Inventory.cpp:118]". */
        private static string Frames(string[] lines, int start)
        {
            var text = new StringBuilder();
            for (int i = start + 1; i < lines.Length && !lines[i].StartsWith(StackEnd, StringComparison.Ordinal); i++)
            {
                Match frame = Frame.Match(lines[i].Trim());
                if (!frame.Success)
                {
                    continue;
                }

                string line = Scrub(frame.Groups[1].Value + " " + frame.Groups[2].Value).Trim();
                if (text.Length + line.Length + 1 > EventRules.MaxStackLength)
                {
                    break;
                }

                text.Append(line).Append('\n');
            }

            return text.ToString().TrimEnd('\n');
        }

        /*
         * The last MaxLines non-empty lines before `end` that are messages, not the call stacks Unity logs
         * after them, oldest first, cut from the front to MaxLogLength.
         */
        private static string Before(string[] lines, int end)
        {
            var kept = new List<string>();
            for (int i = end - 1; i >= 0 && kept.Count < MaxLines; i--)
            {
                string line = lines[i].TrimEnd();
                if (line.Length > 0 && !LogCallFrame.IsMatch(line.Trim()))
                {
                    kept.Add(Scrub(line));
                }
            }

            kept.Reverse();
            string log = string.Join("\n", kept);
            return log.Length <= MaxLogLength ? log : log.Substring(log.Length - MaxLogLength);
        }

        private static string FileName(string path)
        {
            string trimmed = path.TrimEnd('\\', '/');
            int slash = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            return slash < 0 ? trimmed : trimmed.Substring(slash + 1);
        }
    }
}
