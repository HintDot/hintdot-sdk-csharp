using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// Counts a session's frames per second of play into a histogram: one counter per frame count from 0 to
    /// <see cref="MaxFps"/>, the last one for that many and more. Only a whole second counts, and only when every
    /// frame in it was clean (played, not loading). A second some part of which the game was unfocused, paused or
    /// loading, and one followed by a second without a single frame (a stall, a hidden window, a suspended
    /// machine), is left out.
    /// </summary>
    /// <remarks>Not thread-safe: <see cref="HintDotClient"/> calls it under its own lock.</remarks>
    public sealed class FrameStats
    {
        /// <summary>The highest frame count with its own counter. More frames in a second count as this many.</summary>
        public const int MaxFps = 240;

        /// <summary>A second with fewer frames than this is slow: 30 less 10%, so a game capped at 30 is not.</summary>
        public const int SlowFrames = 27;

        private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

        private long[] seconds = new long[MaxFps + 1];
        private DateTime? windowStart;
        private int frames;
        private bool spoiled;

        /// <summary>
        /// Counts one rendered frame at <paramref name="now"/>, device time UTC. <paramref name="clean"/> false (the
        /// game unfocused, paused or loading) leaves the second it falls in out.
        /// </summary>
        public void Frame(DateTime now, bool clean)
        {
            if (!windowStart.HasValue || now < windowStart.Value)
            {
                Open(now, clean);
                return;
            }

            TimeSpan since = now - windowStart.Value;
            if (since < Second)
            {
                frames++;
                spoiled |= !clean;
                return;
            }

            if (since < Second + Second && !spoiled)
            {
                seconds[Math.Min(frames, MaxFps)]++;
                Open(windowStart.Value + Second, clean);
                return;
            }

            /* A whole second without a frame, or a spoiled one: the next second starts at this frame. */
            Open(now, clean);
        }

        /// <summary>Leaves the second under way out: the game's focus, pause or loading changed in it.</summary>
        public void Spoil()
        {
            spoiled = true;
        }

        /// <summary>Forgets every second counted: a new session starts.</summary>
        public void Reset()
        {
            seconds = new long[MaxFps + 1];
            windowStart = null;
        }

        /// <summary>A copy of the histogram: index is frames in a second, value how many seconds had that many.</summary>
        public long[] Histogram()
        {
            return (long[])seconds.Clone();
        }

        /// <summary>
        /// The <c>session_end</c> properties of a histogram: <c>fps_median</c>, <c>fps_low</c> (the 5th
        /// percentile), <c>fps_seconds</c> and <c>fps_slow_seconds</c>. Nothing when no second was counted or
        /// <paramref name="histogram"/> is <c>null</c>. Pure.
        /// </summary>
        public static void AddProps(long[] histogram, IDictionary<string, object> props)
        {
            if (histogram == null)
            {
                return;
            }

            long total = 0;
            long slow = 0;
            for (int fps = 0; fps < histogram.Length; fps++)
            {
                total += histogram[fps];
                if (fps < SlowFrames)
                {
                    slow += histogram[fps];
                }
            }

            if (total == 0)
            {
                return;
            }

            props["fps_median"] = (long)Percentile(histogram, total, 0.5);
            props["fps_low"] = (long)Percentile(histogram, total, 0.05);
            props["fps_seconds"] = total;
            props["fps_slow_seconds"] = slow;
        }

        /* The lowest frame count that at least `share` of the seconds reach or fall under: the nearest-rank percentile. */
        private static int Percentile(long[] histogram, long total, double share)
        {
            long rank = Math.Max(1L, (long)Math.Ceiling(total * share));
            long seen = 0;
            for (int fps = 0; fps < histogram.Length; fps++)
            {
                seen += histogram[fps];
                if (seen >= rank)
                {
                    return fps;
                }
            }

            return histogram.Length - 1;
        }

        private void Open(DateTime at, bool clean)
        {
            windowStart = at;
            frames = 1;
            spoiled = !clean;
        }
    }
}
