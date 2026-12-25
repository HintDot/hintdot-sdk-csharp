using System;
using System.Diagnostics;
using System.Globalization;

namespace HintDotSdk.Core
{
    /// <summary>
    /// How long the game's process has run. The age is given once, as the operating system tells it, and counted on
    /// by a clock that only goes forward, so a change of the device clock while the game loads does not reach it.
    /// </summary>
    /// <remarks>Thread-safe: nothing changes after construction.</remarks>
    public sealed class ProcessAge
    {
        /* starttime is the 22nd field of /proc/self/stat, the 20th after the name. */
        private const int LinuxStartField = 19;

        private readonly long? atRead;
        private readonly Func<long> forwardMs;
        private readonly long readAt;

        /// <param name="ageMs">
        /// the process's age now, in milliseconds. <c>null</c> or below 0 when the system does not tell it
        /// </param>
        public ProcessAge(long? ageMs)
            : this(ageMs, StopwatchMs)
        {
        }

        /* Tests pass the forward clock. */
        internal ProcessAge(long? ageMs, Func<long> forwardMs)
        {
            atRead = ageMs >= 0 ? ageMs : null;
            this.forwardMs = forwardMs;
            readAt = forwardMs();
        }

        /// <summary>The process's age in milliseconds. <c>null</c> when the system did not tell it.</summary>
        public long? Ms => atRead.HasValue ? atRead.Value + (forwardMs() - readAt) : (long?)null;

        /// <summary>
        /// The process's age in milliseconds from what Linux tells: <paramref name="stat"/> is
        /// <c>/proc/self/stat</c>, <paramref name="uptime"/> is <c>/proc/uptime</c>,
        /// <paramref name="ticksPerSecond"/> the kernel's clock ticks. <c>null</c> when either is not as expected. Pure.
        /// </summary>
        public static long? FromLinux(string stat, string uptime, long ticksPerSecond)
        {
            if (stat == null || uptime == null || ticksPerSecond <= 0)
            {
                return null;
            }

            /* The second field is the program's name in brackets and may hold spaces and brackets itself. */
            string[] fields = stat.Substring(stat.LastIndexOf(')') + 1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string[] seconds = uptime.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length <= LinuxStartField || seconds.Length == 0
                || !long.TryParse(fields[LinuxStartField], NumberStyles.None, CultureInfo.InvariantCulture, out long started)
                || !double.TryParse(seconds[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double up))
            {
                return null;
            }

            long age = (long)Math.Round(up * 1000) - started * 1000 / ticksPerSecond;
            return age >= 0 ? age : (long?)null;
        }

        private static long StopwatchMs()
        {
            return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
        }
    }
}
