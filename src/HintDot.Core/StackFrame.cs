using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace HintDotSdk.Core
{
    /// <summary>
    /// One frame of an error's stack, as sent in the event's <c>frames</c>: the format every SDK sends, whatever its language.
    /// </summary>
    public sealed class StackFrame
    {
        /// <summary>The method as C# names it, qualified by its class: <c>Game.Inventory.Equip</c>.</summary>
        public string Function;

        /// <summary>The source file's name without its folder. <c>null</c> when the stack has none.</summary>
        public string File;

        /// <summary>The line, from 1. 0 when the stack has none, and then not sent.</summary>
        public int Line;

        /// <summary>True for the game's own code, false for the engine's and the runtime's.</summary>
        public bool InApp;

        /// <summary>The frame as the JSON object the server reads.</summary>
        public Dictionary<string, object> ToJson()
        {
            var json = new Dictionary<string, object> { ["function"] = Function };
            if (!string.IsNullOrEmpty(File))
            {
                json["file"] = File;
            }

            if (Line > 0)
            {
                json["line"] = Line;
            }

            json["in_app"] = InApp;
            return json;
        }
    }

    /// <summary>
    /// Reads a C# stack trace into <see cref="StackFrame"/>s, crash site first. Understands Unity's
    /// <c>Class.Method (Args) (at File:Line)</c> and <c>Class:Method (Args)</c> and .NET's
    /// <c>at Class.Method(Args) in File:line N</c>. A frame of <c>UnityEngine.</c>,
    /// <c>UnityEditor.</c>, <c>Unity.</c>, <c>System.</c>, <c>Mono.</c> or <c>Microsoft.</c> is not
    /// in-app. Any other is the game's.
    /// </summary>
    /// <remarks>Stateless and thread-safe.</remarks>
    public static class StackParser
    {
        /// <summary>Frames read from one stack. The rest of a deeper one is left out.</summary>
        public const int MaxFrames = 128;

        private static readonly Regex Engine = new Regex(
            "^(UnityEngine|UnityEditor|Unity|System|Mono|Microsoft)\\.", RegexOptions.CultureInvariant);

        private static readonly Regex UnityAt = new Regex(
            "\\(at (?<file>[^)]*?):(?<line>[0-9]+)\\)\\s*$", RegexOptions.CultureInvariant);

        private static readonly Regex DotNetIn = new Regex(
            " in (?<file>.*?):line (?<line>[0-9]+)\\s*$", RegexOptions.CultureInvariant);

        private static readonly string[] LineBreaks =
        {
            "\r\n", "\n", "\r", "\u000B", "\u000C", ((char)0x85).ToString(), ((char)0x2028).ToString(),
            ((char)0x2029).ToString(),
        };

        /// <summary>
        /// The frames of <paramref name="stack"/>, at most <see cref="MaxFrames"/>. Empty, never null, for a
        /// null or empty stack. A function is cut to <see cref="EventRules.MaxValueLength"/> characters.
        /// </summary>
        public static List<StackFrame> Parse(string stack)
        {
            var frames = new List<StackFrame>();
            if (string.IsNullOrEmpty(stack))
            {
                return frames;
            }

            foreach (string raw in stack.Split(LineBreaks, StringSplitOptions.None))
            {
                StackFrame frame = ParseLine(raw);
                if (frame == null)
                {
                    continue;
                }

                frames.Add(frame);
                if (frames.Count >= MaxFrames)
                {
                    break;
                }
            }

            return frames;
        }

        private static StackFrame ParseLine(string raw)
        {
            string line = raw.Trim();
            if (line.StartsWith("at ", StringComparison.Ordinal))
            {
                line = line.Substring(3).Trim();
            }

            int args = line.IndexOf('(');
            /* Unity's log writes 'Class:Method', an exception's trace 'Class.Method': one name for both. */
            string function = (args < 0 ? line : line.Substring(0, args)).Trim().Replace(':', '.');
            if (function.Length == 0)
            {
                return null;
            }

            var frame = new StackFrame
            {
                Function = EventRules.Cut(function, EventRules.MaxValueLength),
                InApp = !Engine.IsMatch(function),
            };
            Match place = UnityAt.Match(line);
            if (!place.Success)
            {
                place = DotNetIn.Match(line);
            }

            if (place.Success)
            {
                string file = place.Groups["file"].Value;
                int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
                file = slash < 0 ? file : file.Substring(slash + 1);
                /* IL2CPP writes '<0000…>:0' for a frame without a source: no file, no line. */
                if (file.Length > 0 && file[0] != '<')
                {
                    frame.File = EventRules.Cut(file, EventRules.MaxValueLength);
                    int.TryParse(place.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                        out frame.Line);
                }
            }

            return frame;
        }
    }
}
