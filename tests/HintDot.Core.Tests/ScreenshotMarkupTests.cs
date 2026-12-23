using HintDotSdk.Core;
using NUnit.Framework;

namespace HintDotSdk.Core.Tests
{
    /* The player's marks on a feedback screenshot: pen strokes, boxes, Undo and the mapping from the screen. */
    public class ScreenshotMarkupTests
    {
        private const int Width = 20;
        private const int Height = 10;

        /* A grey picture with an alpha below opaque, so a painted pixel is told apart by its colour and alpha. */
        private static byte[] Grey()
        {
            var pixels = new byte[Width * Height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 100;
                pixels[i + 1] = 100;
                pixels[i + 2] = 100;
                pixels[i + 3] = 200;
            }

            return pixels;
        }

        private static ScreenshotMarkup Markup()
        {
            return ScreenshotMarkup.Create(Grey(), Width, Height);
        }

        private static bool Painted(ScreenshotMarkup markup, int column, int row)
        {
            int i = (row * markup.Width + column) * 4;
            return markup.Pixels[i] == 255 && markup.Pixels[i + 1] == 0 && markup.Pixels[i + 2] == 0;
        }

        private static int PaintedCount(ScreenshotMarkup markup)
        {
            int count = 0;
            for (int row = 0; row < markup.Height; row++)
            {
                for (int column = 0; column < markup.Width; column++)
                {
                    if (Painted(markup, column, row))
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        /* Scenario P19. */
        [Test]
        public void APenStrokePaintsItsPathAndNothingFarther()
        {
            ScreenshotMarkup markup = Markup();

            /* A horizontal stroke along row 5's centres, 3 pixels thick: rows 4 to 6 from column 1 to 13. The round
               ends reach 1.5 past the end points: the next column's centres are 1 to 1.42 away, the one after 2. */
            markup.StartLine(2.5f, 5.5f, 3, 255, 0, 0);
            markup.ContinueLine(12.5f, 5.5f);

            for (int column = 1; column <= 13; column++)
            {
                Assert.That(Painted(markup, column, 4) && Painted(markup, column, 5) && Painted(markup, column, 6),
                    "column " + column);
            }

            Assert.That(Painted(markup, 2, 3), Is.False, "farther than half the thickness above");
            Assert.That(Painted(markup, 2, 7), Is.False, "farther than half the thickness below");
            Assert.That(Painted(markup, 0, 5) || Painted(markup, 14, 5), Is.False, "past the round ends");
            Assert.That(PaintedCount(markup), Is.EqualTo(13 * 3));
            Assert.That(markup.MarkCount, Is.EqualTo(1));
        }

        /* Scenario P19. */
        [Test]
        public void ATapPaintsADot()
        {
            ScreenshotMarkup markup = Markup();

            markup.StartLine(5.5f, 5.5f, 1, 255, 0, 0);

            Assert.That(Painted(markup, 5, 5), Is.True);
            Assert.That(PaintedCount(markup), Is.EqualTo(1), "the thinnest pen is 1.5 pixels: the centre's pixel only");
        }

        /* Scenario P19. */
        [Test]
        public void MarksPastTheEdgeAreCut()
        {
            ScreenshotMarkup markup = Markup();

            markup.StartLine(-50, 5.5f, 3, 255, 0, 0);
            markup.ContinueLine(1e30f, 5.5f);
            markup.AddBox(-5, -5, 2, 2, 255, 0, 0);
            markup.AddBox(100, 100, 200, 200, 255, 0, 0);
            markup.StartLine(float.NaN, 1, 3, 255, 0, 0);

            Assert.That(Painted(markup, 0, 5) && Painted(markup, Width - 1, 5), Is.True, "the stroke reaches both edges");
            Assert.That(Painted(markup, 0, 0) && Painted(markup, 1, 1), Is.True, "the box's part inside the picture");
            Assert.That(markup.MarkCount, Is.EqualTo(3), "a stroke at a point that is no number is ignored");
        }

        /* Scenario P19. */
        [Test]
        public void ABoxCoversEveryPixelItTouches()
        {
            ScreenshotMarkup markup = Markup();

            /* Corners given in any order. It touches columns 3 to 6 and rows 2 to 4, even where only in part. */
            markup.AddBox(6.2f, 4.1f, 3.9f, 2.8f, 255, 0, 0);

            Assert.That(PaintedCount(markup), Is.EqualTo(4 * 3));
            Assert.That(Painted(markup, 3, 2) && Painted(markup, 6, 4), Is.True);
            Assert.That(Painted(markup, 7, 4) || Painted(markup, 3, 5), Is.False);
        }

        /* Scenario P19. */
        [Test]
        public void MarksAreOpaque()
        {
            ScreenshotMarkup markup = Markup();

            markup.AddBox(0, 0, 2, 2, 255, 0, 0);
            markup.StartLine(10.5f, 5.5f, 2, 255, 0, 0);

            Assert.That(markup.Pixels[3], Is.EqualTo(255), "a box's alpha");
            Assert.That(markup.Pixels[(5 * Width + 10) * 4 + 3], Is.EqualTo(255), "a stroke's alpha");
        }

        /* Scenario P20. */
        [Test]
        public void UndoRestoresThePictureByteForByte()
        {
            ScreenshotMarkup markup = Markup();
            markup.AddBox(1, 1, 4, 4, 255, 0, 0);
            byte[] afterBox = (byte[])markup.Pixels.Clone();

            markup.StartLine(2.5f, 2.5f, 4, 0, 0, 0);
            markup.ContinueLine(15.5f, 8.5f);
            Assert.That(markup.Undo(), Is.True);

            Assert.That(markup.Pixels, Is.EqualTo(afterBox), "the stroke is gone, the box under it is back whole");
            markup.ContinueLine(18.5f, 1.5f);
            Assert.That(markup.Pixels, Is.EqualTo(afterBox), "Undo ended the stroke: nothing to extend");

            Assert.That(markup.Undo(), Is.True);
            Assert.That(markup.Pixels, Is.EqualTo(Grey()));
            Assert.That(markup.Undo(), Is.False, "nothing left to undo");
        }

        /* Scenario P20. */
        [Test]
        public void ClearRestoresTheOriginal()
        {
            byte[] original = Grey();
            ScreenshotMarkup markup = ScreenshotMarkup.Create(original, Width, Height);
            markup.AddBox(0, 0, Width, Height, 255, 0, 0);
            markup.StartLine(1, 1, 3, 0, 0, 0);

            markup.Clear();

            Assert.That(markup.Pixels, Is.EqualTo(Grey()));
            Assert.That(markup.MarkCount, Is.Zero);
            Assert.That(original, Is.EqualTo(Grey()), "the buffer it was made from is never changed");
        }

        /* Scenario P20. */
        [Test]
        public void AMismatchedBufferIsRefused()
        {
            Assert.That(ScreenshotMarkup.Create(null, Width, Height), Is.Null);
            Assert.That(ScreenshotMarkup.Create(new byte[Width * Height * 4 - 1], Width, Height), Is.Null);
            Assert.That(ScreenshotMarkup.Create(new byte[0], 0, 0), Is.Null);
            Assert.That(ScreenshotMarkup.Create(new byte[16], -2, -2), Is.Null);
        }

        /* Scenario P21. */
        [Test]
        public void APointOnScreenMapsToThePicturesPixels()
        {
            /* A 1280 x 720 picture shown at 2560 x 1440 from (100, 50), in GUI coordinates whose y runs down. */
            Assert.That(ScreenshotMarkup.ToImage(100 + 1280, 50 + 360, 100, 50, 2560, 1440, 1280, 720, true,
                out float x, out float y), Is.True);
            Assert.That(x, Is.EqualTo(640).Within(0.001));
            Assert.That(y, Is.EqualTo(540).Within(0.001), "a quarter down the screen is three quarters up the rows");

            Assert.That(ScreenshotMarkup.ToImage(100, 50, 100, 50, 2560, 1440, 1280, 720, false, out x, out y), Is.True);
            Assert.That(x, Is.Zero);
            Assert.That(y, Is.Zero, "without the flip the screen's top edge is row 0");

            Assert.That(ScreenshotMarkup.ToImageLength(12, 2560, 1280), Is.EqualTo(6).Within(0.001),
                "12 points on a picture shown twice its size are 6 of its pixels");
        }

        /* Scenario P21. */
        [Test]
        public void APointOutsideThePictureMapsToNone()
        {
            Assert.That(ScreenshotMarkup.ToImage(99, 60, 100, 50, 200, 100, 1280, 720, true, out float x, out float y),
                Is.False);
            Assert.That(x, Is.Zero);
            Assert.That(y, Is.Zero);
            Assert.That(ScreenshotMarkup.ToImage(150, 151, 100, 50, 200, 100, 1280, 720, true, out _, out _), Is.False);
            Assert.That(ScreenshotMarkup.ToImage(150, 60, 100, 50, 0, 100, 1280, 720, true, out _, out _), Is.False,
                "a picture shown at no size");
            Assert.That(ScreenshotMarkup.ToImageLength(12, 0, 1280), Is.Zero);
        }
    }
}
