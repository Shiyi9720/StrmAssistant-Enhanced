using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace StrmAssistant.Common
{
    /// <summary>
    /// A single channel (luminance) view of an image. The detector works on this rather than on
    /// an encoder specific bitmap so that the algorithm is pure and testable, and so that the
    /// caller is free to obtain the pixels any way it likes.
    /// </summary>
    public sealed class LuminanceImage
    {
        public LuminanceImage(byte[] pixels, int width, int height, int stride)
        {
            if (pixels is null) throw new ArgumentNullException(nameof(pixels));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (stride < width) throw new ArgumentOutOfRangeException(nameof(stride));

            var required = (height - 1) * stride + width;

            if (pixels.Length < required)
            {
                throw new ArgumentException("the buffer holds " + pixels.Length + " bytes but " +
                                            required + " are required", nameof(pixels));
            }

            Pixels = pixels;
            Width = width;
            Height = height;
            Stride = stride;
        }

        /// <summary>The luminance bytes, row by row.</summary>
        public byte[] Pixels { get; }

        public int Width { get; }

        public int Height { get; }

        /// <summary>Bytes per row, which may exceed <see cref="Width"/> when the rows are padded.</summary>
        public int Stride { get; }

        public byte At(int x, int y)
        {
            return Pixels[y * Stride + x];
        }

        /// <summary>
        /// Builds a luminance image from packed 8 bit pixels. <paramref name="bytesPerPixel"/> is
        /// 4 for RGBA/BGRA and 3 for RGB; the alpha channel is ignored and the channel order does
        /// not matter because the weights are applied to the average of the colour channels only
        /// when the order is unknown, which is never the case for the two layouts supported here.
        /// </summary>
        public static LuminanceImage FromPacked(byte[] source, int width, int height, int stride,
            int bytesPerPixel, bool bgra)
        {
            if (source is null) throw new ArgumentNullException(nameof(source));
            if (bytesPerPixel != 3 && bytesPerPixel != 4)
            {
                throw new ArgumentOutOfRangeException(nameof(bytesPerPixel),
                    "only 3 (RGB) and 4 (RGBA/BGRA) bytes per pixel are supported");
            }

            var pixels = new byte[width * height];
            var outputStride = width;

            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;

                for (var x = 0; x < width; x++)
                {
                    var offset = rowStart + x * bytesPerPixel;

                    byte r;
                    byte g;
                    byte b;

                    if (bgra)
                    {
                        b = source[offset];
                        g = source[offset + 1];
                        r = source[offset + 2];
                    }
                    else
                    {
                        r = source[offset];
                        g = source[offset + 1];
                        b = source[offset + 2];
                    }

                    // Rec. 601 luma in fixed point: 0.299 R + 0.587 G + 0.114 B.
                    pixels[y * outputStride + x] =
                        (byte)((r * 77 + g * 150 + b * 29) >> 8);
                }
            }

            return new LuminanceImage(pixels, width, height, outputStride);
        }
    }

    /// <summary>Thresholds for <see cref="BlackBarDetector"/>.</summary>
    public sealed class BlackBarOptions
    {
        /// <summary>
        /// A row or column counts as a black bar when its mean luminance is at or below this
        /// value. Encoded black is rarely 0, so a small margin is needed.
        /// </summary>
        public int MaxMeanLuminance { get; set; } = 16;

        /// <summary>
        /// A row or column counts as a black bar when the variance of its luminance is at or
        /// below this value. This is what separates a real bar from a dark scene: a night shot has
        /// a low mean too, but its pixels vary.
        /// </summary>
        public double MaxVariance { get; set; } = 8.0;

        /// <summary>
        /// A single pixel counts as dark when its luminance is at or below this value. Slightly
        /// above <see cref="MaxMeanLuminance"/> so that a bar with a few brighter compression
        /// artefacts still passes the ratio test below.
        /// </summary>
        public int DarkPixelLuminance { get; set; } = 24;

        /// <summary>
        /// The share of dark pixels a row or column must have to count as a bar, in percent. A
        /// real bar is uniformly dark, so the default leaves room for a little noise only.
        /// </summary>
        public int MinDarkPixelPercent { get; set; } = 98;

        /// <summary>Whether pillarbox (left/right) bars are detected as well as letterbox.</summary>
        public bool DetectPillarbox { get; set; } = true;

        /// <summary>
        /// The smallest share of the original picture that must survive the crop, in percent.
        /// An image that is dark almost everywhere would otherwise be cropped to nothing.
        /// </summary>
        public int MinContentPercent { get; set; } = 50;
    }

    /// <summary>The rectangle that remains after the black bars are removed.</summary>
    public readonly struct BlackBarCrop
    {
        public BlackBarCrop(int x, int y, int width, int height, int top, int bottom, int left, int right)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
            Top = top;
            Bottom = bottom;
            Left = left;
            Right = right;
        }

        /// <summary>Left offset of the kept area.</summary>
        public int X { get; }

        /// <summary>Top offset of the kept area.</summary>
        public int Y { get; }

        public int Width { get; }

        public int Height { get; }

        /// <summary>Rows removed from the top.</summary>
        public int Top { get; }

        /// <summary>Rows removed from the bottom.</summary>
        public int Bottom { get; }

        /// <summary>Columns removed from the left.</summary>
        public int Left { get; }

        /// <summary>Columns removed from the right.</summary>
        public int Right { get; }

        /// <summary>True when at least one bar was found.</summary>
        public bool HasBars => Top > 0 || Bottom > 0 || Left > 0 || Right > 0;

        /// <summary>The ffmpeg crop filter for this rectangle, or null when there is nothing to crop.</summary>
        public string ToCropFilter()
        {
            return HasBars ? "crop=" + Width + ":" + Height + ":" + X + ":" + Y : null;
        }
    }

    /// <summary>
    /// Detects letterbox (top/bottom) and pillarbox (left/right) bars and returns the rectangle
    /// that remains.
    ///
    /// The algorithm is implemented here rather than delegated to ffmpeg's <c>cropdetect</c>
    /// filter, so that no external process is required and the behaviour is deterministic and
    /// unit testable. A row (or column) is treated as a bar when all three of these hold:
    ///   * its mean luminance is at or below <see cref="BlackBarOptions.MaxMeanLuminance"/>;
    ///   * the variance of its luminance is at or below
    ///     <see cref="BlackBarOptions.MaxVariance"/>, which rejects a dark scene that happens to
    ///     have a low mean;
    ///   * at least <see cref="BlackBarOptions.MinDarkPixelPercent"/> percent of its pixels are
    ///     individually dark, which rejects a mostly dark row with a bright highlight.
    /// Bars are counted from each edge inward and stop at the first row (or column) that is not a
    /// bar, so a dark band in the middle of the picture is never mistaken for a bar.
    /// </summary>
    public static class BlackBarDetector
    {
        /// <summary>
        /// Detects the bars of one image. Returns a crop whose <see cref="BlackBarCrop.HasBars"/>
        /// is false when nothing may be cropped, which is also the result for an image that is too
        /// small, entirely dark, or would lose more than
        /// <see cref="BlackBarOptions.MinContentPercent"/> of its area.
        /// </summary>
        public static BlackBarCrop Detect(LuminanceImage image, BlackBarOptions options)
        {
            var empty = new BlackBarCrop(0, 0, image?.Width ?? 0, image?.Height ?? 0, 0, 0, 0, 0);

            if (image is null) return empty;

            options = options ?? new BlackBarOptions();

            // A handful of pixels cannot tell a bar from the picture; require a usable size.
            if (image.Width < 8 || image.Height < 8) return empty;

            var top = CountBarRows(image, options, fromTop: true);
            var bottom = CountBarRows(image, options, fromTop: false);

            var left = 0;
            var right = 0;

            if (options.DetectPillarbox)
            {
                left = CountBarColumns(image, options, fromLeft: true);
                right = CountBarColumns(image, options, fromLeft: false);
            }

            // The two sides must not overlap, which can happen on an almost entirely black image.
            if (top + bottom >= image.Height) return empty;
            if (left + right >= image.Width) return empty;

            if (top == 0 && bottom == 0 && left == 0 && right == 0) return empty;

            var width = image.Width - left - right;
            var height = image.Height - top - bottom;

            // Keep the rectangle even on both axes, matching the existing crop filters, and never
            // smaller than two pixels. The extra pixel removed by rounding down is taken from the
            // far side, so the kept area stays inside the picture instead of growing past it.
            var evenWidth = Math.Max(2, width & ~1);
            var evenHeight = Math.Max(2, height & ~1);

            if (evenWidth < width) right += width - evenWidth;
            if (evenHeight < height) bottom += height - evenHeight;

            // Rounding must never leave the rectangle outside the picture or reach zero.
            if (evenWidth <= 0 || evenHeight <= 0 || left + evenWidth > image.Width ||
                top + evenHeight > image.Height)
            {
                return empty;
            }

            // Refuse a crop that would throw away most of the picture: a genuinely dark frame must
            // stay as it is rather than being cut down to a sliver.
            var keptArea = (long)evenWidth * evenHeight;
            var totalArea = (long)image.Width * image.Height;
            var minimumPercent = Math.Max(1, Math.Min(100, options.MinContentPercent));

            if (keptArea * 100 < totalArea * minimumPercent) return empty;

            return new BlackBarCrop(left, top, evenWidth, evenHeight, top, bottom, left, right);
        }

        private static int CountBarRows(LuminanceImage image, BlackBarOptions options, bool fromTop)
        {
            var count = 0;

            for (var i = 0; i < image.Height; i++)
            {
                var y = fromTop ? i : image.Height - 1 - i;

                if (!IsBarRow(image, options, y)) break;

                count++;
            }

            return count;
        }

        private static int CountBarColumns(LuminanceImage image, BlackBarOptions options, bool fromLeft)
        {
            var count = 0;

            for (var i = 0; i < image.Width; i++)
            {
                var x = fromLeft ? i : image.Width - 1 - i;

                if (!IsBarColumn(image, options, x)) break;

                count++;
            }

            return count;
        }

        /// <summary>
        /// The decision for one row or column: low mean, enough dark pixels, and low variance.
        /// </summary>
        private static bool IsBar(LuminanceImage image, BlackBarOptions options, int fixedIndex,
            bool isRow, int count)
        {
            var sum = 0L;
            var sumSquares = 0L;
            var dark = 0;

            for (var i = 0; i < count; i++)
            {
                var value = isRow ? image.At(i, fixedIndex) : image.At(fixedIndex, i);

                sum += value;
                sumSquares += (long)value * value;

                if (value <= options.DarkPixelLuminance) dark++;
            }

            if (count <= 0) return false;

            var mean = (double)sum / count;

            if (mean > options.MaxMeanLuminance) return false;

            var darkPercent = (long)dark * 100;

            if (darkPercent < (long)count * options.MinDarkPixelPercent) return false;

            // Population variance: E[X^2] - E[X]^2, floored at zero because the subtraction can
            // produce a tiny negative value for a constant row.
            var variance = (double)sumSquares / count - mean * mean;

            if (variance < 0) variance = 0;

            return variance <= options.MaxVariance;
        }

        private static bool IsBarRow(LuminanceImage image, BlackBarOptions options, int y)
        {
            return IsBar(image, options, y, true, image.Width);
        }

        private static bool IsBarColumn(LuminanceImage image, BlackBarOptions options, int x)
        {
            return IsBar(image, options, x, false, image.Height);
        }
    }
}
