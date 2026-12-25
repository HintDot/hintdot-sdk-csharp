using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>A session's memory as saved: what recovery needs when the game was killed.</summary>
    public sealed class MemorySnapshot
    {
        /// <summary>The highest reading, in MB.</summary>
        public long PeakMb;

        /// <summary>The highest reading of the committed memory, in MB. 0 when the platform gave none.</summary>
        public long CommittedPeakMb;

        /// <summary>
        /// How many readings fell in each step of <see cref="MemoryStats.StepMb"/> MB, by the step's number. Only
        /// steps with a reading are held. Never <c>null</c>.
        /// </summary>
        public Dictionary<int, long> Steps = new Dictionary<int, long>();
    }

    /// <summary>
    /// The game's memory over a session: one reading a second, kept as the highest one and a histogram in steps of
    /// <see cref="StepMb"/> MB. A second without a reading (a freeze, a suspended machine) is not counted.
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> calls it under its own lock.</remarks>
    public sealed class MemoryStats
    {
        /// <summary>The width of one step of the histogram, in MB: the median is known within it.</summary>
        public const int StepMb = 16;

        /// <summary>The last step of the histogram. A reading above it counts there.</summary>
        public const int MaxStep = 65535;

        private const long BytesPerMb = 1024 * 1024;
        private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

        private MemorySnapshot current = new MemorySnapshot();
        private DateTime? due;

        /// <summary>The highest reading so far, in MB. 0 before the first.</summary>
        public long PeakMb => current.PeakMb;

        /// <summary>
        /// Hands in a reading at <paramref name="now"/>, device time UTC. Counted at most once a second, so it may be
        /// called every frame. <paramref name="usedBytes"/> of 0 or less is no reading.
        /// <paramref name="committedBytes"/> of 0 or less leaves only the committed memory out. Returns whether the
        /// reading was counted.
        /// </summary>
        public bool Add(DateTime now, long usedBytes, long committedBytes)
        {
            if (usedBytes <= 0)
            {
                return false;
            }

            /* More than a second early is a clock set back: counting goes on from the new time. */
            if (due.HasValue && now < due.Value && due.Value - now <= Second)
            {
                return false;
            }

            /* On the second's own grid while readings are steady, so a late frame does not make every second longer. */
            due = due.HasValue && now >= due.Value && now - due.Value < Second ? due.Value + Second : now + Second;

            long used = Megabytes(usedBytes);
            current.PeakMb = Math.Max(current.PeakMb, used);
            if (committedBytes > 0)
            {
                current.CommittedPeakMb = Math.Max(current.CommittedPeakMb, Megabytes(committedBytes));
            }

            int step = (int)Math.Min(MaxStep, used / StepMb);
            current.Steps.TryGetValue(step, out long count);
            current.Steps[step] = count + 1;
            return true;
        }

        /// <summary>Forgets every reading: a new session starts.</summary>
        public void Reset()
        {
            current = new MemorySnapshot();
            due = null;
        }

        /// <summary>A copy of the readings so far. <c>null</c> when there are none.</summary>
        public MemorySnapshot Snapshot()
        {
            if (current.Steps.Count == 0)
            {
                return null;
            }

            return new MemorySnapshot
            {
                PeakMb = current.PeakMb,
                CommittedPeakMb = current.CommittedPeakMb,
                Steps = new Dictionary<int, long>(current.Steps),
            };
        }

        /// <summary>
        /// The <c>session_end</c> properties of <paramref name="memory"/>: <c>mem_peak_mb</c>, <c>mem_median_mb</c>
        /// (within <see cref="StepMb"/> MB), <c>mem_seconds</c>, the number of readings, and
        /// <c>mem_committed_peak_mb</c> where the platform gave it. Nothing for <c>null</c> or no reading. Pure.
        /// </summary>
        public static void AddProps(MemorySnapshot memory, IDictionary<string, object> props)
        {
            if (memory == null || memory.Steps.Count == 0)
            {
                return;
            }

            long total = 0;
            var steps = new List<int>(memory.Steps.Keys);
            steps.Sort();
            foreach (int step in steps)
            {
                total += memory.Steps[step];
            }

            props["mem_peak_mb"] = memory.PeakMb;
            /* The middle of the median's step, but no higher than the peak, which is exact. */
            props["mem_median_mb"] = Math.Min(memory.PeakMb, (long)MedianStep(memory, steps, total) * StepMb + StepMb / 2);
            props["mem_seconds"] = total;
            if (memory.CommittedPeakMb > 0)
            {
                props["mem_committed_peak_mb"] = memory.CommittedPeakMb;
            }
        }

        /* The nearest-rank median: the lowest step that half of the readings reach or fall under. */
        private static int MedianStep(MemorySnapshot memory, List<int> sorted, long total)
        {
            long rank = (total + 1) / 2;
            long seen = 0;
            foreach (int step in sorted)
            {
                seen += memory.Steps[step];
                if (seen >= rank)
                {
                    return step;
                }
            }

            return sorted[sorted.Count - 1];
        }

        /* Whole MB, at least 1: a reading never becomes the 0 that means "not measured". */
        private static long Megabytes(long bytes)
        {
            return Math.Max(1, bytes / BytesPerMb);
        }
    }
}
