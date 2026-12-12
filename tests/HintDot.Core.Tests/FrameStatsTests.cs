using System;
using System.Collections.Generic;
using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    public class FrameStatsTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        /* Frames at `fps` a second for `seconds` seconds from `from`, each clean or not. Returns the time after the last. */
        private static DateTime Play(FrameStats stats, DateTime from, int fps, int seconds, bool clean = true)
        {
            var step = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps);
            DateTime at = from;
            for (int i = 0; i < fps * seconds; i++)
            {
                stats.Frame(at, clean);
                at += step;
            }

            return at;
        }

        private static Dictionary<string, object> PropsOf(FrameStats stats)
        {
            var props = new Dictionary<string, object>();
            FrameStats.AddProps(stats.Histogram(), props);
            return props;
        }

        /* Scenario F1: each whole second counts once, the one under way does not. */
        [Test]
        public void EachWholeSecondCountsItsFrames()
        {
            var stats = new FrameStats();
            Play(stats, Start, 50, 10);

            long[] histogram = stats.Histogram();
            Assert.That(histogram[50], Is.EqualTo(9L), "the tenth second is still under way");
            Assert.That(PropsOf(stats)["fps_seconds"], Is.EqualTo(9L));
        }

        /* Scenario F1: a second with an unclean frame or a spoil in it is left out. */
        [Test]
        public void AnUncleanOrSpoiledSecondIsLeftOut()
        {
            var stats = new FrameStats();
            DateTime at = Play(stats, Start, 50, 3);
            at = Play(stats, at, 20, 3, clean: false);
            at = Play(stats, at, 50, 3);
            stats.Spoil();
            Play(stats, at, 50, 3);

            Dictionary<string, object> props = PropsOf(stats);
            Assert.That(props["fps_low"], Is.EqualTo(50L), "no 20-frame second counted");
            Assert.That((long)props["fps_seconds"], Is.LessThan(10L), "the spoiled second is out");
        }

        /* Scenario F1: a second followed by a whole second without a frame is a stall, not a slow second. */
        [Test]
        public void ASecondBeforeAGapIsLeftOut()
        {
            var stats = new FrameStats();
            DateTime at = Play(stats, Start, 50, 3);
            Play(stats, at + TimeSpan.FromSeconds(3), 50, 3);

            Assert.That(stats.Histogram()[0], Is.Zero, "no empty second counted");
            Assert.That(PropsOf(stats)["fps_low"], Is.EqualTo(50L));
            Assert.That(PropsOf(stats)["fps_seconds"], Is.EqualTo(4L), "two of each run, the one before the gap out");
        }

        /* Scenario F2: the median, the 5th percentile and the slow seconds from the histogram. */
        [Test]
        public void ThePercentilesAndSlowSecondsComeFromTheHistogram()
        {
            var histogram = new long[FrameStats.MaxFps + 1];
            histogram[10] = 5;
            histogram[26] = 3;
            histogram[27] = 42;
            histogram[60] = 50;
            var props = new Dictionary<string, object>();

            FrameStats.AddProps(histogram, props);

            Assert.That(props["fps_median"], Is.EqualTo(27L), "the 50th of 100 seconds");
            Assert.That(props["fps_low"], Is.EqualTo(10L), "the 5th of 100 seconds");
            Assert.That(props["fps_seconds"], Is.EqualTo(100L));
            Assert.That(props["fps_slow_seconds"], Is.EqualTo(8L), "fewer than 27 frames: 27 itself is not slow");
        }

        /* Scenario F2: 240 frames and more share one counter. */
        [Test]
        public void MoreThanTheMaximumCountsAsIt()
        {
            var stats = new FrameStats();
            Play(stats, Start, 400, 3);

            Assert.That(stats.Histogram()[FrameStats.MaxFps], Is.EqualTo(2L));
            Assert.That(PropsOf(stats)["fps_median"], Is.EqualTo((long)FrameStats.MaxFps));
        }

        /* Scenario F3: no second counted, no property. */
        [Test]
        public void NoSecondAddsNoProperty()
        {
            var props = new Dictionary<string, object>();
            FrameStats.AddProps(new FrameStats().Histogram(), props);
            FrameStats.AddProps(null, props);

            Assert.That(props, Is.Empty);
        }
    }
}
