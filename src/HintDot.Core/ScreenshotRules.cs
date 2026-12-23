namespace HintDotSdk.Core
{
    /// <summary>
    /// The server's rules for a message's screenshot, checked on the device so a picture the server would refuse is
    /// never uploaded and the developer sees why in the log. Pure and thread-safe.
    /// </summary>
    public static class ScreenshotRules
    {
        /// <summary>The largest picture the server takes, in bytes.</summary>
        public const int MaxBytes = 1024 * 1024;

        /// <summary>The longest side the server takes, in pixels.</summary>
        public const int MaxSide = 4096;

        /// <summary>
        /// Why the server would refuse <paramref name="jpeg"/>, or <c>null</c> when it would take it: not a JPEG, over
        /// <see cref="MaxBytes"/>, or a side over <see cref="MaxSide"/>. Reads only the header.
        /// </summary>
        public static string Problem(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || jpeg[2] != 0xFF)
            {
                return "A feedback screenshot is not a JPEG: it is not sent.";
            }

            if (jpeg.Length > MaxBytes)
            {
                return "A feedback screenshot is larger than " + MaxBytes / 1024 + " KB: it is not sent.";
            }

            if (!TrySize(jpeg, out int width, out int height))
            {
                return "A feedback screenshot is not a JPEG: it is not sent.";
            }

            if (width > MaxSide || height > MaxSide)
            {
                return "A feedback screenshot is larger than " + MaxSide + " pixels on a side: it is not sent.";
            }

            return null;
        }

        /// <summary>
        /// The size a JPEG's frame header (SOF) declares. False when the bytes hold no frame header before the image
        /// data.
        /// </summary>
        public static bool TrySize(byte[] jpeg, out int width, out int height)
        {
            width = 0;
            height = 0;
            int i = 2;
            while (i + 3 < jpeg.Length)
            {
                if (jpeg[i] != 0xFF)
                {
                    return false;
                }

                byte marker = jpeg[i + 1];
                if (marker == 0xFF)
                {
                    /* A fill byte before a marker. */
                    i++;
                    continue;
                }

                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    /* Markers without a length. */
                    i += 2;
                    continue;
                }

                if (marker == 0xD9 || marker == 0xDA)
                {
                    /* The end, or the image data before any frame header. */
                    return false;
                }

                int length = (jpeg[i + 2] << 8) | jpeg[i + 3];
                bool frame = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (frame)
                {
                    if (i + 8 >= jpeg.Length || length < 7)
                    {
                        return false;
                    }

                    height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                    width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                    return width > 0 && height > 0;
                }

                if (length < 2)
                {
                    return false;
                }

                i += 2 + length;
            }

            return false;
        }
    }
}
