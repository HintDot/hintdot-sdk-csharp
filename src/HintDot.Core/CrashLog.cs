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
         * A URL or an absolute path, each only where a word starts (group 1 is what comes before it), so a
         * relative "assets/a/b" or a date stays. A URL ("url", a scheme of two letters or more and "://") is taken up
         * to a space here, and UrlEnd finds where it really ends. A path ("path") is a Windows drive or UNC share, or
         * any POSIX path of two parts or more, wherever it is mounted: a list of home folders always misses one
         * (/media/name, /run/media/name). A folder may hold spaces ("C:\Users\Jane Doe\...") as long as it does not
         * end with one, so "a.txt to /b/c" is two paths. A Windows folder holds no ":", which Windows forbids, so
         * "a.txt to D:\b" is two paths too. A POSIX folder may hold one and its separator is "/" only. The last part
         * ends at a space, quote or bracket, and keeps a ":123" line number.
         */
        private static readonly Regex AbsolutePath = new Regex(
            @"(^|[^A-Za-z0-9_.~/\\-])(?:(?<url>[A-Za-z][A-Za-z0-9+.-]+://[^\s<>]*)|(?<path>(?:[A-Za-z]:[\\/]|\\\\)(?:(?:[^\\/\r\n:'""\[\]()]*[^\s\\/:'""\[\]()])?[\\/])*[^\s\\/'""\[\]()]*|/[^\s\\/'""\[\]()]+/(?:(?:[^/\r\n'""\[\]()]*[^\s/'""\[\]()])?/)*[^\s\\/'""\[\]()]*))",
            RegexOptions.CultureInvariant);

        private static readonly char[] QueryStart = { '?', '#' };

        /* A query that holds one of these after a bracket goes on past it. */
        private static readonly char[] QueryGoesOn = { '=', '&' };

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
        /// (<c>C:\Users\name\Game\file.cpp</c> and <c>/media/name/Game/file.cpp</c> become <c>file.cpp</c>), a
        /// <c>file://</c> URL too, and every other URL without its query and fragment, which may hold a token.
        /// </summary>
        public static string Scrub(string text)
        {
            return string.IsNullOrEmpty(text) ? text : AbsolutePath.Replace(text, match => match.Groups[1].Value + Kept(match));
        }

        private static string Kept(Match match)
        {
            Group url = match.Groups["url"];
            if (!url.Success)
            {
                return FileName(match.Groups["path"].Value);
            }

            int end = UrlEnd(url.Value, match.Groups[1].Value);
            string address = url.Value.Substring(0, end);
            int query = address.IndexOfAny(QueryStart);
            if (query >= 0)
            {
                address = address.Substring(0, query);
            }

            /* What follows the URL is text again, and may hold a path. */
            return (address.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? FileName(address) : address)
                   + Scrub(url.Value.Substring(end));
        }

        /*
         * Where a URL ends: at a closing bracket it did not open, so "url(...)" and "(see ...)" keep theirs, at a quote
         * in its address, or in its query at the quote it was opened with (`before`). Brackets inside it ("[::1]",
         * "filter[]") and other quotes in its query belong to it, so a token after them goes with the query. In the
         * query an unopened bracket ends it only when no "=" or "&" follows ("?filter=)&token=..." goes on): a wrong
         * guess drops text, never a token.
         */
        private static int UrlEnd(string url, string before)
        {
            int depth = 0;
            bool query = false;
            for (int i = 0; i < url.Length; i++)
            {
                char c = url[i];
                if (c == '?' || c == '#')
                {
                    query = true;
                }
                else if (c == '(' || c == '[')
                {
                    depth++;
                }
                else if (c == ')' || c == ']')
                {
                    if (depth > 0)
                    {
                        depth--;
                    }
                    else if (!query || url.IndexOfAny(QueryGoesOn, i) < 0)
                    {
                        return i;
                    }
                }
                else if ((c == '\'' || c == '"') && (!query || before == c.ToString()))
                {
                    return i;
                }
            }

            return url.Length;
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
