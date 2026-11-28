using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The server's rules for event names and properties, checked before an
    /// event is queued: a typo shows up as a warning in the Editor instead of an event the server
    /// silently rejects.
    /// </summary>
    /// <remarks>Thread-safe: no shared state.</remarks>
    public static class EventRules
    {
        /// <summary>At most this many custom properties per event. The server rejects more.</summary>
        public const int MaxProps = 30;

        /// <summary>Property values are stored as text of at most this many characters. Longer ones are cut.</summary>
        public const int MaxValueLength = 256;

        /// <summary>An error's stack trace is stored as text of at most this many characters. A longer one is cut.</summary>
        public const int MaxStackLength = 16384;

        private static readonly Regex Name = new Regex("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Checks an event and copies its properties into the form the queue stores.
        /// </summary>
        /// <param name="name">the event name: letters, digits, <c>_ . : -</c>, 1 to 64 characters</param>
        /// <param name="props">custom properties, may be <c>null</c>. Keys follow the name rule</param>
        /// <param name="clean">on success, the properties with strings, numbers and booleans kept,
        /// <c>null</c> kept, any other value written as JSON text, and text cut to
        /// <see cref="MaxValueLength"/></param>
        /// <param name="problem">on failure, a sentence for the developer. <c>null</c> on success</param>
        /// <returns><c>false</c> when the server would reject the event</returns>
        public static bool TryPrepare(string name, IDictionary<string, object> props,
            out Dictionary<string, object> clean, out string problem)
        {
            clean = null;
            if (name == null || !Name.IsMatch(name))
            {
                problem = "Event name '" + name + "' is invalid: use 1 to 64 letters, digits, '_', '.', ':' or '-'.";
                return false;
            }

            var copy = new Dictionary<string, object>();
            if (props != null)
            {
                if (props.Count > MaxProps)
                {
                    problem = "Event '" + name + "' has " + props.Count.ToString(CultureInfo.InvariantCulture)
                              + " properties: at most " + MaxProps.ToString(CultureInfo.InvariantCulture) + " are accepted.";
                    return false;
                }

                foreach (KeyValuePair<string, object> entry in props)
                {
                    if (entry.Key == null || !Name.IsMatch(entry.Key))
                    {
                        problem = "Event '" + name + "' has an invalid property key '" + entry.Key
                                  + "': use 1 to 64 letters, digits, '_', '.', ':' or '-'.";
                        return false;
                    }

                    copy[entry.Key] = Value(entry.Value);
                }
            }

            clean = copy;
            problem = null;
            return true;
        }

        /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters. <c>null</c> stays <c>null</c>.</summary>
        public static string Cut(string text, int max)
        {
            return text == null || text.Length <= max ? text : text.Substring(0, max);
        }

        private static object Value(object value)
        {
            switch (value)
            {
                case null:
                case bool _:
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                case float _:
                case double _:
                case decimal _:
                    return value;
                case string s:
                    return Cut(s, MaxValueLength);
                case Enum e:
                    return Cut(e.ToString(), MaxValueLength);
                case IEnumerable _:
                    return Cut(JsonWriter.Write(value), MaxValueLength);
                default:
                    return Cut(Convert.ToString(value, CultureInfo.InvariantCulture), MaxValueLength);
            }
        }
    }
}
