using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace HintDotSdk.Core
{
    /// <summary>
    /// What an error is grouped by, the server's grouping rule:
    /// the function of the first in-app frame, or without one the message with quoted text, hex ids and
    /// numbers masked. Every SDK applies it to dedup on the device. A change here is a change in the
    /// server and in every other SDK.
    /// </summary>
    /// <remarks>Stateless and thread-safe.</remarks>
    public static class ErrorKey
    {
        /// <summary>The masked message is cut to this many characters.</summary>
        public const int MaxMessage = 200;

        private static readonly Regex Quoted = new Regex("'[^']*'|\"[^\"]*\"", RegexOptions.CultureInvariant);

        private static readonly Regex HexId = new Regex(
            "0x[0-9a-fA-F]+|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{16,}",
            RegexOptions.CultureInvariant);

        private static readonly Regex Number = new Regex("[0-9]+(\\.[0-9]+)?", RegexOptions.CultureInvariant);

        /// <summary>
        /// The function of the first in-app frame, trimmed. Empty, never null, when no frame is in-app
        /// or <paramref name="frames"/> is null.
        /// </summary>
        public static string Frame(IList<StackFrame> frames)
        {
            if (frames == null)
            {
                return string.Empty;
            }

            foreach (StackFrame frame in frames)
            {
                string function = frame?.Function?.Trim();
                if (frame != null && frame.InApp && !string.IsNullOrEmpty(function))
                {
                    return function;
                }
            }

            return string.Empty;
        }

        /// <summary>
        /// <paramref name="message"/> with quoted text masked as <c>'*'</c>, then hex ids as <c>*</c>,
        /// then numbers as <c>#</c>, cut to <see cref="MaxMessage"/>. Empty for null.
        /// </summary>
        public static string Message(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return string.Empty;
            }

            string masked = Quoted.Replace(message, "'*'");
            masked = HexId.Replace(masked, "*");
            masked = Number.Replace(masked, "#");
            return EventRules.Cut(masked, MaxMessage);
        }
    }
}
