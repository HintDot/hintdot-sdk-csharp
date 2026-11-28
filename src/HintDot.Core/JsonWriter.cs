using System;
using System.Collections;
using System.Globalization;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Writes values as compact JSON. Unity's <c>JsonUtility</c> cannot write dictionaries, and the
    /// SDK takes no third-party dependency.
    /// </summary>
    /// <remarks>
    /// Strings, booleans, numbers, <c>null</c>, <see cref="IDictionary"/> (keys written as text) and
    /// other <see cref="IEnumerable"/> values are written as JSON. NaN and infinities as <c>null</c>.
    /// Any other object as its invariant-culture text. Thread-safe: no shared state.
    /// </remarks>
    public static class JsonWriter
    {
        private const char LineSeparator = (char)0x2028;
        private const char ParagraphSeparator = (char)0x2029;

        /// <summary>The value as one line of JSON.</summary>
        public static string Write(object value)
        {
            var text = new StringBuilder();
            Append(text, value);
            return text.ToString();
        }

        /// <summary>Appends the value as JSON to <paramref name="text"/>.</summary>
        public static void Append(StringBuilder text, object value)
        {
            switch (value)
            {
                case null:
                    text.Append("null");
                    break;
                case string s:
                    AppendString(text, s);
                    break;
                case bool b:
                    text.Append(b ? "true" : "false");
                    break;
                case double d:
                    AppendDouble(text, d);
                    break;
                case float f:
                    AppendDouble(text, f);
                    break;
                case decimal m:
                    text.Append(m.ToString(CultureInfo.InvariantCulture));
                    break;
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                    text.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
                case Enum e:
                    AppendString(text, e.ToString());
                    break;
                case IDictionary map:
                    AppendObject(text, map);
                    break;
                case IEnumerable items:
                    AppendArray(text, items);
                    break;
                default:
                    AppendString(text, Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }

        /// <summary>Appends <paramref name="value"/> as a quoted, escaped JSON string.</summary>
        public static void AppendString(StringBuilder text, string value)
        {
            text.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"':
                        text.Append("\\\"");
                        break;
                    case '\\':
                        text.Append("\\\\");
                        break;
                    case '\n':
                        text.Append("\\n");
                        break;
                    case '\r':
                        text.Append("\\r");
                        break;
                    case '\t':
                        text.Append("\\t");
                        break;
                    default:
                        /* Line and paragraph separators are escaped too: a queue file is one event per line. */
                        if (c < 0x20 || c == LineSeparator || c == ParagraphSeparator)
                        {
                            text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            text.Append(c);
                        }

                        break;
                }
            }

            text.Append('"');
        }

        private static void AppendDouble(StringBuilder text, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                text.Append("null");
                return;
            }

            text.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void AppendObject(StringBuilder text, IDictionary map)
        {
            text.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in map)
            {
                if (!first)
                {
                    text.Append(',');
                }

                first = false;
                AppendString(text, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                text.Append(':');
                Append(text, entry.Value);
            }

            text.Append('}');
        }

        private static void AppendArray(StringBuilder text, IEnumerable items)
        {
            text.Append('[');
            bool first = true;
            foreach (object item in items)
            {
                if (!first)
                {
                    text.Append(',');
                }

                first = false;
                Append(text, item);
            }

            text.Append(']');
        }
    }
}
