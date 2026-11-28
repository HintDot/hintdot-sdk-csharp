using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Parses JSON text into plain values: <see cref="Dictionary{TKey,TValue}"/> of string to object,
    /// <see cref="List{T}"/> of object, <see cref="string"/>, <see cref="long"/> for integers that
    /// fit, <see cref="double"/> for other numbers, <see cref="bool"/> and <c>null</c>.
    /// </summary>
    /// <remarks>Used for the SDK's own files, which it wrote itself. Thread-safe: no shared state.</remarks>
    public sealed class JsonReader
    {
        private readonly string text;
        private int at;

        private JsonReader(string text)
        {
            this.text = text;
        }

        /// <summary>Parses one JSON value that fills the whole text, whitespace aside.</summary>
        /// <exception cref="FormatException">the text is not exactly one valid JSON value</exception>
        public static object Parse(string text)
        {
            if (text == null)
            {
                throw new FormatException("No JSON text.");
            }

            var reader = new JsonReader(text);
            reader.SkipSpace();
            object value = reader.ReadValue();
            reader.SkipSpace();
            if (reader.at != text.Length)
            {
                throw reader.Error("Unexpected text after the value");
            }

            return value;
        }

        /// <summary>
        /// The text as a JSON object, or <c>null</c> when it is not one: a torn line, another kind of
        /// value, or not JSON at all.
        /// </summary>
        public static Dictionary<string, object> TryParseObject(string text)
        {
            try
            {
                return Parse(text) as Dictionary<string, object>;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private object ReadValue()
        {
            if (at >= text.Length)
            {
                throw Error("Unexpected end");
            }

            char c = text[at];
            switch (c)
            {
                case '{':
                    return ReadObject();
                case '[':
                    return ReadArray();
                case '"':
                    return ReadString();
                case 't':
                    Expect("true");
                    return true;
                case 'f':
                    Expect("false");
                    return false;
                case 'n':
                    Expect("null");
                    return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9'))
                    {
                        return ReadNumber();
                    }

                    throw Error("Unexpected character");
            }
        }

        private Dictionary<string, object> ReadObject()
        {
            var map = new Dictionary<string, object>();
            at++;
            SkipSpace();
            if (Peek() == '}')
            {
                at++;
                return map;
            }

            while (true)
            {
                SkipSpace();
                if (Peek() != '"')
                {
                    throw Error("Expected a key");
                }

                string key = ReadString();
                SkipSpace();
                if (Peek() != ':')
                {
                    throw Error("Expected ':'");
                }

                at++;
                SkipSpace();
                map[key] = ReadValue();
                SkipSpace();
                char next = Peek();
                at++;
                if (next == '}')
                {
                    return map;
                }

                if (next != ',')
                {
                    throw Error("Expected ',' or '}'");
                }
            }
        }

        private List<object> ReadArray()
        {
            var list = new List<object>();
            at++;
            SkipSpace();
            if (Peek() == ']')
            {
                at++;
                return list;
            }

            while (true)
            {
                SkipSpace();
                list.Add(ReadValue());
                SkipSpace();
                char next = Peek();
                at++;
                if (next == ']')
                {
                    return list;
                }

                if (next != ',')
                {
                    throw Error("Expected ',' or ']'");
                }
            }
        }

        private string ReadString()
        {
            at++;
            var value = new StringBuilder();
            while (true)
            {
                if (at >= text.Length)
                {
                    throw Error("Unterminated string");
                }

                char c = text[at++];
                if (c == '"')
                {
                    return value.ToString();
                }

                if (c != '\\')
                {
                    if (c < 0x20)
                    {
                        throw Error("Control character in a string");
                    }

                    value.Append(c);
                    continue;
                }

                if (at >= text.Length)
                {
                    throw Error("Unterminated escape");
                }

                char escape = text[at++];
                switch (escape)
                {
                    case '"':
                    case '\\':
                    case '/':
                        value.Append(escape);
                        break;
                    case 'b':
                        value.Append('\b');
                        break;
                    case 'f':
                        value.Append('\f');
                        break;
                    case 'n':
                        value.Append('\n');
                        break;
                    case 'r':
                        value.Append('\r');
                        break;
                    case 't':
                        value.Append('\t');
                        break;
                    case 'u':
                        if (at + 4 > text.Length || !int.TryParse(text.Substring(at, 4), NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture, out int code))
                        {
                            throw Error("Bad \\u escape");
                        }

                        value.Append((char)code);
                        at += 4;
                        break;
                    default:
                        throw Error("Bad escape");
                }
            }
        }

        private object ReadNumber()
        {
            int start = at;
            if (Peek() == '-')
            {
                at++;
            }

            bool integral = true;
            while (at < text.Length)
            {
                char c = text[at];
                if (c >= '0' && c <= '9')
                {
                    at++;
                }
                else if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-')
                {
                    integral = false;
                    at++;
                }
                else
                {
                    break;
                }
            }

            string number = text.Substring(start, at - start);
            if (integral && long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole))
            {
                return whole;
            }

            if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double real))
            {
                return real;
            }

            throw Error("Bad number");
        }

        private void Expect(string word)
        {
            if (string.CompareOrdinal(text, at, word, 0, word.Length) != 0)
            {
                throw Error("Expected " + word);
            }

            at += word.Length;
        }

        private char Peek()
        {
            if (at >= text.Length)
            {
                throw Error("Unexpected end");
            }

            return text[at];
        }

        private void SkipSpace()
        {
            while (at < text.Length && (text[at] == ' ' || text[at] == '\t' || text[at] == '\n' || text[at] == '\r'))
            {
                at++;
            }
        }

        private FormatException Error(string what)
        {
            return new FormatException(what + " at " + at.ToString(CultureInfo.InvariantCulture) + ".");
        }
    }
}
