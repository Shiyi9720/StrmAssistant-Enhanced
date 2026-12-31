using StrmAssistant.Common;
using System;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Black bar (letterbox / pillarbox) detection and the crop rectangle it produces, checked
    /// against synthetic images: an all-bar image, a full picture, top/bottom bars, left/right
    /// bars, noisy bars, and a dark scene that must not be mistaken for a bar.
    /// </summary>
    internal static class BlackBarTests
    {
        private const int Width = 160;
        private const int Height = 120;

        public static void Run(TestRunner runner)
        {
            NoBars(runner);
            TopAndBottomBars(runner);
            LeftAndRightBars(runner);
            PillarboxCanBeDisabled(runner);
            AllBlackIsNotCropped(runner);
            DarkSceneIsNotABar(runner);
            NoisyBarsStillDetected(runner);
            BarWithHighlightIsRejected(runner);
            MinContentGuard(runner);
            CropFilterAndDimensions(runner);
            SmallAndInvalidImages(runner);
            DefaultsAndOptions(runner);
            BmpRoundTrip(runner);
        }

        // ---------- builders ----------

        /// <summary>Builds a luminance image and fills a rectangle with a given value.</summary>
        private static LuminanceImage Build(int top, int bottom, int left, int right, byte barValue,
            byte contentValue)
        {
            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < top || y >= Height - bottom || x < left || x >= Width - right;

                    pixels[y * Width + x] = inBar ? barValue : contentValue;
                }
            }

            return new LuminanceImage(pixels, Width, Height, Width);
        }

        /// <summary>Builds a picture whose content varies, so it can never look like a bar.</summary>
        private static LuminanceImage BuildVaryingContent(int top, int bottom, int left, int right,
            byte barValue)
        {
            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < top || y >= Height - bottom || x < left || x >= Width - right;

                    // A deterministic gradient well above the bar thresholds.
                    pixels[y * Width + x] = inBar
                        ? barValue
                        : (byte)(90 + ((x * 3 + y * 5) % 120));
                }
            }

            return new LuminanceImage(pixels, Width, Height, Width);
        }

        // ---------- tests ----------

        private static void NoBars(TestRunner runner)
        {
            runner.Section("K1. a full picture has no bars");

            var image = BuildVaryingContent(0, 0, 0, 0, 0);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K1 no bars are found", !crop.HasBars);
            runner.EqualLong("K1 top is 0", 0, crop.Top);
            runner.EqualLong("K1 bottom is 0", 0, crop.Bottom);
            runner.EqualLong("K1 left is 0", 0, crop.Left);
            runner.EqualLong("K1 right is 0", 0, crop.Right);
            runner.EqualLong("K1 the width is unchanged", Width, crop.Width);
            runner.EqualLong("K1 the height is unchanged", Height, crop.Height);
            runner.Check("K1 no crop filter is produced", crop.ToCropFilter() is null);
        }

        private static void TopAndBottomBars(TestRunner runner)
        {
            runner.Section("K2. letterbox bars are detected and cropped");

            var image = BuildVaryingContent(20, 12, 0, 0, 4);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K2 bars are found", crop.HasBars);
            runner.EqualLong("K2 top bar", 20, crop.Top);
            runner.EqualLong("K2 bottom bar", 12, crop.Bottom);
            runner.EqualLong("K2 no left bar", 0, crop.Left);
            runner.EqualLong("K2 no right bar", 0, crop.Right);
            runner.EqualLong("K2 the offset is the top bar", 20, crop.Y);
            runner.EqualLong("K2 the offset x is 0", 0, crop.X);
            runner.EqualLong("K2 the kept height", Height - 20 - 12, crop.Height);
            runner.EqualLong("K2 the kept width is the full width", Width, crop.Width);
        }

        private static void LeftAndRightBars(TestRunner runner)
        {
            runner.Section("K3. pillarbox bars are detected and cropped");

            var image = BuildVaryingContent(0, 0, 24, 16, 4);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K3 bars are found", crop.HasBars);
            runner.EqualLong("K3 left bar", 24, crop.Left);
            runner.EqualLong("K3 right bar", 16, crop.Right);
            runner.EqualLong("K3 no top bar", 0, crop.Top);
            runner.EqualLong("K3 no bottom bar", 0, crop.Bottom);
            runner.EqualLong("K3 the offset x is the left bar", 24, crop.X);
            runner.EqualLong("K3 the kept width", Width - 24 - 16, crop.Width);
            runner.EqualLong("K3 the kept height is the full height", Height, crop.Height);
        }

        private static void PillarboxCanBeDisabled(TestRunner runner)
        {
            runner.Section("K4. pillarbox detection can be switched off");

            var image = BuildVaryingContent(10, 10, 24, 16, 4);

            var withPillarbox = BlackBarDetector.Detect(image, new BlackBarOptions
            {
                DetectPillarbox = true
            });

            runner.EqualLong("K4 pillarbox on keeps the left bar", 24, withPillarbox.Left);
            runner.EqualLong("K4 pillarbox on keeps the right bar", 16, withPillarbox.Right);

            var letterboxOnly = BlackBarDetector.Detect(image, new BlackBarOptions
            {
                DetectPillarbox = false
            });

            runner.EqualLong("K4 pillarbox off drops the left bar", 0, letterboxOnly.Left);
            runner.EqualLong("K4 pillarbox off drops the right bar", 0, letterboxOnly.Right);
            runner.EqualLong("K4 pillarbox off still finds the top bar", 10, letterboxOnly.Top);
            runner.EqualLong("K4 pillarbox off still finds the bottom bar", 10, letterboxOnly.Bottom);
            runner.EqualLong("K4 pillarbox off keeps the full width", Width, letterboxOnly.Width);
        }

        private static void AllBlackIsNotCropped(TestRunner runner)
        {
            runner.Section("K5. an all black image is left alone");

            // Every row and column is a bar, so the two sides would overlap.
            var image = Build(Height, 0, 0, 0, 2, 2);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K5 nothing is cropped", !crop.HasBars);
            runner.Check("K5 no crop filter is produced", crop.ToCropFilter() is null);
        }

        private static void DarkSceneIsNotABar(TestRunner runner)
        {
            runner.Section("K6. a dark but varying scene is not mistaken for a bar");

            // A night shot: low mean, but the pixels vary, so the variance test must reject it.
            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    pixels[y * Width + x] = (byte)(8 + ((x * 7 + y * 11) % 20));
                }
            }

            var image = new LuminanceImage(pixels, Width, Height, Width);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K6 no bars are found", !crop.HasBars);
            runner.EqualLong("K6 the top is untouched", 0, crop.Top);
            runner.EqualLong("K6 the left is untouched", 0, crop.Left);
        }

        private static void NoisyBarsStillDetected(TestRunner runner)
        {
            runner.Section("K7. a bar with compression noise is still a bar");

            // Encoded black is rarely a flat 0: give the bars a little noise that stays inside
            // the dark threshold.
            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < 20 || y >= Height - 20;

                    pixels[y * Width + x] = inBar
                        ? (byte)((x * 5 + y * 3) % 9)
                        : (byte)(90 + ((x * 3 + y * 5) % 120));
                }
            }

            var image = new LuminanceImage(pixels, Width, Height, Width);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K7 bars are found", crop.HasBars);
            runner.EqualLong("K7 the noisy top bar is detected", 20, crop.Top);
            runner.EqualLong("K7 the noisy bottom bar is detected", 20, crop.Bottom);
        }

        private static void BarWithHighlightIsRejected(TestRunner runner)
        {
            runner.Section("K8. a mostly dark row with a bright highlight is not a bar");

            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    pixels[y * Width + x] = (byte)(90 + ((x * 3 + y * 5) % 120));
                }
            }

            // A dark band whose first rows carry a bright stripe: the dark ratio test must stop
            // the scan before the band is accepted as a bar.
            for (var y = 0; y < 20; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    pixels[y * Width + x] = x < 8 ? (byte)200 : (byte)4;
                }
            }

            var image = new LuminanceImage(pixels, Width, Height, Width);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.EqualLong("K8 the highlighted rows are not counted as a bar", 0, crop.Top);
        }

        private static void MinContentGuard(TestRunner runner)
        {
            runner.Section("K9. a crop that would remove most of the picture is refused");

            // Bars that leave only a sliver: the minimum content share must reject the crop.
            var image = BuildVaryingContent(55, 55, 0, 0, 4);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions
            {
                MinContentPercent = 50
            });

            runner.Check("K9 the crop is refused", !crop.HasBars);

            // The same picture is cropped when the guard is relaxed.
            var relaxed = BlackBarDetector.Detect(image, new BlackBarOptions
            {
                MinContentPercent = 5
            });

            runner.Check("K9 a relaxed guard allows the crop", relaxed.HasBars);
            runner.EqualLong("K9 the relaxed crop keeps the top bar", 55, relaxed.Top);
        }

        private static void CropFilterAndDimensions(TestRunner runner)
        {
            runner.Section("K10. the crop filter and the resulting dimensions");

            var image = BuildVaryingContent(20, 12, 24, 16, 4);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.EqualString("K10 the filter is crop=w:h:x:y",
                "crop=" + (Width - 24 - 16) + ":" + (Height - 20 - 12) + ":24:20",
                crop.ToCropFilter());

            runner.EqualLong("K10 the kept width", Width - 24 - 16, crop.Width);
            runner.EqualLong("K10 the kept height", Height - 20 - 12, crop.Height);
            runner.EqualLong("K10 the offset x", 24, crop.X);
            runner.EqualLong("K10 the offset y", 20, crop.Y);

            // The kept rectangle must stay inside the original image.
            runner.Check("K10 the rectangle stays inside the image",
                crop.X >= 0 && crop.Y >= 0 &&
                crop.X + crop.Width <= Width &&
                crop.Y + crop.Height <= Height);

            // Both dimensions are kept even, matching the existing crop filters.
            runner.Check("K10 the width is even", crop.Width % 2 == 0);
            runner.Check("K10 the height is even", crop.Height % 2 == 0);
        }

        private static void SmallAndInvalidImages(TestRunner runner)
        {
            runner.Section("K11. images too small to judge are left alone");

            var tiny = new LuminanceImage(new byte[16], 4, 4, 4);
            var crop = BlackBarDetector.Detect(tiny, new BlackBarOptions());

            runner.Check("K11 a 4x4 image is not cropped", !crop.HasBars);

            runner.Check("K11 a null image yields no crop",
                !BlackBarDetector.Detect(null, new BlackBarOptions()).HasBars);

            runner.Check("K11 null options fall back to the defaults",
                !BlackBarDetector.Detect(BuildVaryingContent(0, 0, 0, 0, 0), null).HasBars);

            // A row shorter than the stride must be addressed correctly.
            var padded = new LuminanceImage(new byte[Height * (Width + 8)], Width, Height, Width + 8);
            runner.Check("K11 a padded stride is accepted",
                !BlackBarDetector.Detect(padded, new BlackBarOptions()).HasBars);
        }

        private static void DefaultsAndOptions(TestRunner runner)
        {
            runner.Section("K12. the thresholds and their defaults");

            var defaults = new BlackBarOptions();

            runner.EqualLong("K12 the default mean threshold", 16, defaults.MaxMeanLuminance);
            runner.Check("K12 the default variance threshold", Math.Abs(defaults.MaxVariance - 8.0) < 0.001,
                "actual " + defaults.MaxVariance);
            runner.EqualLong("K12 the default dark ratio", 98, defaults.MinDarkPixelPercent);
            runner.EqualLong("K12 the default minimum content", 50, defaults.MinContentPercent);
            runner.Check("K12 pillarbox is on by default", defaults.DetectPillarbox);

            // A bar brighter than the mean threshold is not a bar.
            var brightBars = BuildVaryingContent(20, 20, 0, 0, 40);
            var strict = BlackBarDetector.Detect(brightBars, new BlackBarOptions());

            runner.Check("K12 bars above the mean threshold are ignored", !strict.HasBars);

            // Raising the threshold makes the same bars count.
            var lenient = BlackBarDetector.Detect(brightBars, new BlackBarOptions
            {
                MaxMeanLuminance = 64,
                DarkPixelLuminance = 64,
                MaxVariance = 8.0
            });

            runner.Check("K12 a raised threshold detects them", lenient.HasBars);
        }

        private static void BmpRoundTrip(TestRunner runner)
        {
            runner.Section("K13. the in-process BMP decoder");

            // A 24 bit BMP of the letterbox image must decode back to the same bar layout.
            var rgb = new byte[Width * Height * 3];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < 20 || y >= Height - 20;
                    var value = inBar ? (byte)4 : (byte)(90 + ((x * 3 + y * 5) % 120));
                    var offset = (y * Width + x) * 3;

                    rgb[offset] = value;
                    rgb[offset + 1] = value;
                    rgb[offset + 2] = value;
                }
            }

            var bmp = BmpDecoder.Encode(rgb, Width, Height, 3);
            var decoded = BmpDecoder.Decode(bmp);

            runner.Check("K13 the BMP decodes", decoded != null);

            if (decoded == null) return;

            runner.EqualLong("K13 the width survives", Width, decoded.Width);
            runner.EqualLong("K13 the height survives", Height, decoded.Height);

            var crop = BlackBarDetector.Detect(decoded, new BlackBarOptions());

            runner.Check("K13 the decoded image still shows the bars", crop.HasBars);
            runner.EqualLong("K13 the top bar survives the round trip", 20, crop.Top);
            runner.EqualLong("K13 the bottom bar survives the round trip", 20, crop.Bottom);

            // Malformed input must be rejected rather than misread.
            runner.Check("K13 a null buffer is rejected", BmpDecoder.Decode(null) is null);
            runner.Check("K13 an empty buffer is rejected", BmpDecoder.Decode(Array.Empty<byte>()) is null);
            runner.Check("K13 a JPEG is rejected",
                BmpDecoder.Decode(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }) is null);
            runner.Check("K13 a PNG is rejected",
                BmpDecoder.Decode(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }) is null);
            runner.Check("K13 a truncated BMP is rejected",
                BmpDecoder.Decode(new byte[] { 0x42, 0x4D, 0, 0, 0, 0 }) is null);
        }
    }
}
