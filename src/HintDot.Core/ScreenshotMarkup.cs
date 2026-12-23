using System;
using System.Collections.Generic;

namespace HintDotSdk.Core
{
    /// <summary>
    /// The player's marks on a feedback screenshot before it is sent: pen strokes and boxes that hide a part of the
    /// picture, with Undo. Works on raw RGBA pixels, so an engine layer hands it its frame and shows
    /// <see cref="Pixels"/> back. Every mark is opaque, so nothing under a box shows through.
    /// </summary>
    /// <remarks>
    /// Coordinates are in the picture's pixels: <c>x</c> from 0 to <see cref="Width"/>, <c>y</c> from 0 to
    /// <see cref="Height"/>, where row 0 is the first row in the buffer. Pixel <c>(i, j)</c> covers
    /// <c>[i, i + 1)</c> by <c>[j, j + 1)</c>. Calls with a coordinate that is not a finite number are ignored.
    /// Not thread-safe: use one instance from one thread.
    /// </remarks>
    public sealed class ScreenshotMarkup
    {
        /* Half the thinnest pen: a thinner diagonal line would leave gaps between pixel centres. */
        private const float MinRadius = 0.75f;

        private readonly byte[] original;
        private readonly List<Mark> marks = new List<Mark>();

        /* The pen stroke ContinueLine extends, null after a box, an Undo or a Clear. */
        private Mark line;

        private ScreenshotMarkup(byte[] rgba, int width, int height)
        {
            Width = width;
            Height = height;
            original = (byte[])rgba.Clone();
            Pixels = (byte[])rgba.Clone();
        }

        /// <summary>The picture's width in pixels.</summary>
        public int Width { get; }

        /// <summary>The picture's height in pixels.</summary>
        public int Height { get; }

        /// <summary>
        /// The picture with its marks, 4 bytes (red, green, blue, alpha) per pixel, row 0 first. The same array for the
        /// instance's life, changed in place by every mark, <see cref="Undo"/> and <see cref="Clear"/>.
        /// </summary>
        public byte[] Pixels { get; }

        /// <summary>The number of strokes and boxes on the picture. 0 means it is the original.</summary>
        public int MarkCount => marks.Count;

        /// <summary>
        /// A markup over a copy of <paramref name="rgba"/>, or <c>null</c> when the buffer is missing or its length is
        /// not <c>width * height * 4</c>. The buffer is copied, never changed.
        /// </summary>
        public static ScreenshotMarkup Create(byte[] rgba, int width, int height)
        {
            if (rgba == null || width <= 0 || height <= 0 || (long)width * height * 4 != rgba.Length)
            {
                return null;
            }

            return new ScreenshotMarkup(rgba, width, height);
        }

        /// <summary>
        /// Starts a pen stroke at a point and paints a dot there. Every pixel whose centre lies within half of
        /// <paramref name="thickness"/> of the stroke's path is painted.
        /// </summary>
        /// <param name="x">in the picture's pixels</param>
        /// <param name="y">in the picture's pixels</param>
        /// <param name="thickness">the pen's width in the picture's pixels, at least 1.5</param>
        /// <param name="red">the colour's red</param>
        /// <param name="green">the colour's green</param>
        /// <param name="blue">the colour's blue</param>
        public void StartLine(float x, float y, float thickness, byte red, byte green, byte blue)
        {
            if (!Finite(x) || !Finite(y) || !Finite(thickness))
            {
                return;
            }

            line = new Mark(false, Math.Max(thickness / 2, MinRadius), red, green, blue);
            line.Points.Add(x);
            line.Points.Add(y);
            marks.Add(line);
            Segment(line, x, y, x, y);
        }

        /// <summary>
        /// Extends the stroke <see cref="StartLine"/> began to a point, painting the segment from the last point.
        /// Ignored without a stroke to extend.
        /// </summary>
        public void ContinueLine(float x, float y)
        {
            if (line == null || !Finite(x) || !Finite(y))
            {
                return;
            }

            List<float> points = line.Points;
            float fromX = points[points.Count - 2];
            float fromY = points[points.Count - 1];
            points.Add(x);
            points.Add(y);
            Segment(line, fromX, fromY, x, y);
        }

        /// <summary>
        /// Paints a box between two opposite corners, in any order. It covers every pixel it touches, even in part, so
        /// a name under it is gone whole. Ends the pen stroke.
        /// </summary>
        public void AddBox(float x0, float y0, float x1, float y1, byte red, byte green, byte blue)
        {
            if (!Finite(x0) || !Finite(y0) || !Finite(x1) || !Finite(y1))
            {
                return;
            }

            line = null;
            var box = new Mark(true, 0, red, green, blue);
            box.Points.Add(x0);
            box.Points.Add(y0);
            box.Points.Add(x1);
            box.Points.Add(y1);
            marks.Add(box);
            Box(box);
        }

        /// <summary>
        /// Removes the last stroke or box. The picture is then byte for byte as before it. False when there was none.
        /// </summary>
        public bool Undo()
        {
            line = null;
            if (marks.Count == 0)
            {
                return false;
            }

            marks.RemoveAt(marks.Count - 1);
            Redraw();
            return true;
        }

        /// <summary>Removes every mark: <see cref="Pixels"/> is the original again.</summary>
        public void Clear()
        {
            line = null;
            marks.Clear();
            Buffer.BlockCopy(original, 0, Pixels, 0, original.Length);
        }

        /// <summary>
        /// Maps a point on screen to the picture's pixels, given where the picture is shown. False, with both outputs 0,
        /// when the point is outside the shown picture or the input is not usable.
        /// </summary>
        /// <param name="pointX">the point, in the screen's units</param>
        /// <param name="pointY">the point, in the screen's units</param>
        /// <param name="shownX">the shown picture's left edge</param>
        /// <param name="shownY">the shown picture's edge where the screen's y is smallest</param>
        /// <param name="shownWidth">the shown picture's width, above 0</param>
        /// <param name="shownHeight">the shown picture's height, above 0</param>
        /// <param name="width">the picture's width in pixels</param>
        /// <param name="height">the picture's height in pixels</param>
        /// <param name="flipY">true when the screen's y runs the other way from the picture's rows, as Unity's GUI
        /// coordinates over a texture whose row 0 is the bottom</param>
        /// <param name="x">the point in the picture's pixels</param>
        /// <param name="y">the point in the picture's pixels</param>
        public static bool ToImage(float pointX, float pointY, float shownX, float shownY, float shownWidth,
            float shownHeight, int width, int height, bool flipY, out float x, out float y)
        {
            x = 0;
            y = 0;
            if (!Finite(pointX) || !Finite(pointY) || !Finite(shownX) || !Finite(shownY) || !(shownWidth > 0)
                || !(shownHeight > 0) || width <= 0 || height <= 0)
            {
                return false;
            }

            float u = (pointX - shownX) / shownWidth;
            float v = (pointY - shownY) / shownHeight;
            if (u < 0 || u > 1 || v < 0 || v > 1)
            {
                return false;
            }

            x = u * width;
            y = (flipY ? 1 - v : v) * height;
            return true;
        }

        /// <summary>
        /// A length on screen (a pen's thickness) in the picture's pixels, given the shown picture's width, so a stroke
        /// looks the same at any shown size. 0 when the input is not usable.
        /// </summary>
        public static float ToImageLength(float length, float shownWidth, int width)
        {
            if (!Finite(length) || !(shownWidth > 0) || width <= 0)
            {
                return 0;
            }

            return length * width / shownWidth;
        }

        private void Redraw()
        {
            Buffer.BlockCopy(original, 0, Pixels, 0, original.Length);
            foreach (Mark mark in marks)
            {
                if (mark.IsBox)
                {
                    Box(mark);
                    continue;
                }

                List<float> points = mark.Points;
                Segment(mark, points[0], points[1], points[0], points[1]);
                for (int i = 2; i + 1 < points.Count; i += 2)
                {
                    Segment(mark, points[i - 2], points[i - 1], points[i], points[i + 1]);
                }
            }
        }

        /* Paints every pixel whose centre is within the mark's radius of the segment. */
        private void Segment(Mark mark, float x0, float y0, float x1, float y1)
        {
            float radius = mark.Radius;
            int left = Column(Math.Floor(Math.Min(x0, x1) - radius));
            int right = Column(Math.Ceiling(Math.Max(x0, x1) + radius));
            int bottom = Row(Math.Floor(Math.Min(y0, y1) - radius));
            int top = Row(Math.Ceiling(Math.Max(y0, y1) + radius));
            /* In doubles: a point far off the picture would overflow a float's squared length. */
            double dx = (double)x1 - x0;
            double dy = (double)y1 - y0;
            double lengthSquared = dx * dx + dy * dy;
            double radiusSquared = (double)radius * radius;
            for (int row = bottom; row <= top; row++)
            {
                double cy = row + 0.5;
                for (int column = left; column <= right; column++)
                {
                    double cx = column + 0.5;
                    double t = lengthSquared > 0 ? ((cx - x0) * dx + (cy - y0) * dy) / lengthSquared : 0;
                    t = t < 0 ? 0 : t > 1 ? 1 : t;
                    double ex = cx - (x0 + t * dx);
                    double ey = cy - (y0 + t * dy);
                    if (ex * ex + ey * ey <= radiusSquared)
                    {
                        Paint(column, row, mark);
                    }
                }
            }
        }

        private void Box(Mark box)
        {
            List<float> p = box.Points;
            float minX = Math.Min(p[0], p[2]);
            float maxX = Math.Max(p[0], p[2]);
            float minY = Math.Min(p[1], p[3]);
            float maxY = Math.Max(p[1], p[3]);
            if (maxX < 0 || maxY < 0 || minX >= Width || minY >= Height)
            {
                return;
            }

            int left = Column(Math.Floor(minX));
            int right = Math.Max(left, Column(Math.Ceiling(maxX) - 1));
            int bottom = Row(Math.Floor(minY));
            int top = Math.Max(bottom, Row(Math.Ceiling(maxY) - 1));
            for (int row = bottom; row <= top; row++)
            {
                for (int column = left; column <= right; column++)
                {
                    Paint(column, row, box);
                }
            }
        }

        private void Paint(int column, int row, Mark mark)
        {
            int i = (row * Width + column) * 4;
            Pixels[i] = mark.Red;
            Pixels[i + 1] = mark.Green;
            Pixels[i + 2] = mark.Blue;
            Pixels[i + 3] = 255;
        }

        /* A pixel column for a coordinate, clamped to the picture before the cast so a huge value cannot overflow. */
        private int Column(double value)
        {
            return (int)Math.Max(0, Math.Min(Width - 1, value));
        }

        private int Row(double value)
        {
            return (int)Math.Max(0, Math.Min(Height - 1, value));
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private sealed class Mark
        {
            public Mark(bool isBox, float radius, byte red, byte green, byte blue)
            {
                IsBox = isBox;
                Radius = radius;
                Red = red;
                Green = green;
                Blue = blue;
            }

            public bool IsBox { get; }

            public float Radius { get; }

            public byte Red { get; }

            public byte Green { get; }

            public byte Blue { get; }

            /* A stroke's points as x, y pairs, or a box's two corners. */
            public List<float> Points { get; } = new List<float>();
        }
    }
}
