using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The server's rules for a player's message (<see cref="HintDotClient.SendFeedback"/>), checked before it is
    /// sent, so a mistake shows as a warning in the developer's console.
    /// </summary>
    /// <remarks>Thread-safe: no shared state.</remarks>
    public static class FeedbackRules
    {
        /// <summary>The name of the event a message is sent as.</summary>
        public const string EventName = "feedback";

        /// <summary>The property a message's category is sent in.</summary>
        public const string CategoryProp = "category";

        /// <summary>A bug report.</summary>
        public const string Bug = "bug";

        /// <summary>An idea for the game: a feature, a change, an improvement.</summary>
        public const string Idea = "idea";

        /// <summary>Any other message.</summary>
        public const string Other = "other";

        /// <summary>A message's text is kept to at most this many characters. A longer one is cut.</summary>
        public const int MaxTextLength = 4096;

        /// <summary>The most messages one running game sends in any minute. More are dropped.</summary>
        public const int MaxPerMinute = 5;

        /// <summary>The categories the server knows: <see cref="Bug"/>, <see cref="Idea"/> and <see cref="Other"/>.</summary>
        public static readonly IReadOnlyList<string> Categories = new[] { Bug, Idea, Other };

        /// <summary>
        /// The text as it is sent: cut to <see cref="MaxTextLength"/>, never inside a surrogate pair.
        /// <c>null</c> when it is <c>null</c>, empty or only white space, which is not sent.
        /// </summary>
        /// <param name="text">what the player wrote</param>
        /// <param name="cut">true when the text was longer and was cut</param>
        public static string Text(string text, out bool cut)
        {
            cut = false;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (text.Length <= MaxTextLength)
            {
                return text;
            }

            cut = true;
            int end = MaxTextLength;
            if (char.IsHighSurrogate(text[end - 1]))
            {
                end--;
            }

            return text.Substring(0, end);
        }

        /// <summary>True for <c>null</c> (no category) and for each of <see cref="Categories"/>.</summary>
        public static bool IsCategory(string category)
        {
            return category == null || category == Bug || category == Idea || category == Other;
        }

        /// <summary>
        /// The properties a message is sent with: the game's own, checked by <see cref="EventRules"/>, and the
        /// category. A <see cref="CategoryProp"/> among the game's is replaced by the category given, or removed when
        /// none is. Properties that break the rules are left out, so the text still goes.
        /// </summary>
        /// <param name="category">a category of <see cref="Categories"/>, or <c>null</c></param>
        /// <param name="props">the game's properties, may be <c>null</c></param>
        /// <param name="problem">a sentence for the developer when the game's properties were left out, else <c>null</c></param>
        public static Dictionary<string, object> Props(string category, IDictionary<string, object> props,
            out string problem)
        {
            problem = null;
            Dictionary<string, object> clean = null;
            if (props != null && props.Count > 0)
            {
                var own = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> entry in props)
                {
                    if (entry.Key != CategoryProp)
                    {
                        own[entry.Key] = entry.Value;
                    }
                }

                int room = EventRules.MaxProps - (category == null ? 0 : 1);
                if (own.Count > room)
                {
                    problem = "A feedback message has " + own.Count + " properties: at most " + room
                              + " are accepted beside its category. It is sent without them.";
                }
                else if (!EventRules.TryPrepare(EventName, own, out clean, out string rule))
                {
                    problem = rule + " The feedback message is sent without its properties.";
                    clean = null;
                }
            }

            clean = clean ?? new Dictionary<string, object>();
            if (category != null)
            {
                clean[CategoryProp] = category;
            }

            return clean;
        }

        /* Whether a message at `now` keeps within MaxPerMinute of the times in `sent`, which it then joins. */
        internal static bool AdmitAt(Queue<DateTime> sent, DateTime now)
        {
            /* A clock set back would otherwise hold the old times for as long as it was moved. */
            while (sent.Count > 0 && (now - sent.Peek() >= TimeSpan.FromMinutes(1) || now < sent.Peek()))
            {
                sent.Dequeue();
            }

            if (sent.Count >= MaxPerMinute)
            {
                return false;
            }

            sent.Enqueue(now);
            return true;
        }
    }
}
