using System;
using System.Globalization;
using System.Security.Cryptography;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Time-ordered UUIDs (RFC 9562, version 7): the first 48 bits are Unix milliseconds, the rest
    /// random. Their text sorts by time, which orders the queue folder by age.
    /// </summary>
    /// <remarks>Thread-safe.</remarks>
    public static class UuidV7
    {
        private static readonly RandomNumberGenerator Random = RandomNumberGenerator.Create();
        private static readonly object Gate = new object();

        /// <summary>
        /// A new UUID for <paramref name="utcNow"/>, in the lowercase 8-4-4-4-12 form. Two made in the
        /// same millisecond, or across a clock stepping back, are not ordered between themselves.
        /// </summary>
        public static string New(DateTime utcNow)
        {
            var bytes = new byte[16];
            long millis = ToUnixMillis(utcNow);
            lock (Gate)
            {
                Random.GetBytes(bytes);
            }

            for (int i = 0; i < 6; i++)
            {
                bytes[i] = (byte)(millis >> (8 * (5 - i)));
            }

            bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            string hex = BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
            return hex.Substring(0, 8) + "-" + hex.Substring(8, 4) + "-" + hex.Substring(12, 4) + "-"
                   + hex.Substring(16, 4) + "-" + hex.Substring(20, 12);
        }

        /// <summary>
        /// The UTC time a version 7 UUID was made at, read from its first 48 bits. <c>null</c> when
        /// the text does not start like one.
        /// </summary>
        public static DateTime? TimeOf(string uuid)
        {
            if (uuid == null || uuid.Length < 13 || uuid[8] != '-')
            {
                return null;
            }

            string hex = uuid.Substring(0, 8) + uuid.Substring(9, 4);
            if (!long.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long millis))
            {
                return null;
            }

            return DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime;
        }

        private static long ToUnixMillis(DateTime utc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        }
    }
}
