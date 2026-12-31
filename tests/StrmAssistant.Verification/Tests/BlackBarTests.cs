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
            OddBarsStayInsideTheImage(runner);
            DarkSceneIsNotMistakenForABar(runner);
            SmallAndInvalidImages(runner);
            DefaultsAndOptions(runner);
            RawLuminanceFrame(runner);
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

        /// <summary>
        /// Rounding the kept rectangle down to even numbers removes one pixel, which must be taken
        /// from the far side. Taking it from the near side instead would move the rectangle one
        /// pixel past the end of the picture, so the filter would ask for pixels that do not
        /// exist. These odd bar widths and heights are the cases that trigger the rounding.
        /// </summary>
        private static void OddBarsStayInsideTheImage(TestRunner runner)
        {
            runner.Section("K10b. odd bar sizes keep the rectangle inside the picture");

            // Odd bars on every side: the kept area is odd on both axes and gets rounded down.
            var image = BuildVaryingContent(21, 11, 15, 9, 4);
            var crop = BlackBarDetector.Detect(image, new BlackBarOptions());

            runner.Check("K10b bars are found", crop.HasBars);
            runner.Check("K10b the width is even", crop.Width % 2 == 0);
            runner.Check("K10b the height is even", crop.Height % 2 == 0);

            runner.Check("K10b the rectangle stays inside the image",
                crop.X >= 0 && crop.Y >= 0 &&
                crop.X + crop.Width <= Width &&
                crop.Y + crop.Height <= Height,
                "x=" + crop.X + " y=" + crop.Y + " w=" + crop.Width + " h=" + crop.Height);

            // The reported sides must add up to the original size, so nothing is silently lost.
            runner.EqualLong("K10b the sides add up to the width", Width, crop.Left + crop.Width + crop.Right);
            runner.EqualLong("K10b the sides add up to the height", Height, crop.Top + crop.Height + crop.Bottom);

            // The offset must be exactly the near side, not one pixel more.
            runner.EqualLong("K10b the x offset is the left bar", 15, crop.X);
            runner.EqualLong("K10b the y offset is the top bar", 21, crop.Y);

            // A single odd bar on one axis only.
            var oddBottom = BuildVaryingContent(0, 13, 0, 0, 4);
            var oddCrop = BlackBarDetector.Detect(oddBottom, new BlackBarOptions());

            runner.Check("K10b an odd bottom bar is found", oddCrop.HasBars);
            runner.Check("K10b its rectangle stays inside the image",
                oddCrop.Y >= 0 && oddCrop.Y + oddCrop.Height <= Height,
                "y=" + oddCrop.Y + " h=" + oddCrop.Height);
            runner.EqualLong("K10b its sides add up to the height", Height,
                oddCrop.Top + oddCrop.Height + oddCrop.Bottom);

            // The minimum content guard must never be bypassed by the rounding.
            var guard = BlackBarDetector.Detect(image, new BlackBarOptions { MinContentPercent = 99 });

            runner.Check("K10b the content guard still applies", !guard.HasBars);
        }

        /// <summary>
        /// A night scene has a low mean luminance just like a bar, so the variance and dark pixel
        /// ratio are what must keep it from being cropped. The scan also stops at the first row
        /// that is not a bar, so a dark band in the middle of the picture is never reached.
        /// </summary>
        private static void DarkSceneIsNotMistakenForABar(TestRunner runner)
        {
            runner.Section("K10c. a dark scene is not a bar");

            // A uniformly very dark frame with a little variation: low mean, but not a uniform bar.
            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    pixels[y * Width + x] = (byte)(6 + ((x * 7 + y * 11) % 14));
                }
            }

            var darkScene = new LuminanceImage(pixels, Width, Height, Width);
            var crop = BlackBarDetector.Detect(darkScene, new BlackBarOptions());

            runner.Check("K10c a dark scene is not cropped", !crop.HasBars);

            // A dark band in the middle must not be reached, because the scan stops at the first
            // row that is not a bar.
            var banded = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBand = y >= 50 && y < 70;
                    banded[y * Width + x] = inBand ? (byte)2 : (byte)(90 + ((x * 3 + y * 5) % 120));
                }
            }

            var bandedImage = new LuminanceImage(banded, Width, Height, Width);
            var bandedCrop = BlackBarDetector.Detect(bandedImage, new BlackBarOptions());

            runner.Check("K10c a dark band in the middle is not cropped", !bandedCrop.HasBars);

            // A row with a single bright highlight is not a bar either.
            var highlighted = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < 20;
                    highlighted[y * Width + x] = inBar && x == Width / 2 ? (byte)200 : (byte)(inBar ? 4 : 120);
                }
            }

            var highlightedImage = new LuminanceImage(highlighted, Width, Height, Width);
            var highlightedCrop = BlackBarDetector.Detect(highlightedImage, new BlackBarOptions());

            runner.Check("K10c a bar row with a bright highlight is rejected", !highlightedCrop.HasBars);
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

        /// <summary>
        /// The production path reads a raw single channel frame straight from the encoder, whose
        /// length must equal width * height exactly. These checks pin the contract the reader
        /// relies on: a frame of the right size decodes to the same bar layout, and a buffer of
        /// the wrong size is rejected by <see cref="LuminanceImage"/> instead of being read as a
        /// picture.
        /// </summary>
        private static void RawLuminanceFrame(TestRunner runner)
        {
            runner.Section("K13. the raw luminance frame the encoder produces");

            var pixels = new byte[Width * Height];

            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var inBar = y < 20 || y >= Height - 20;
                    pixels[y * Width + x] = inBar ? (byte)4 : (byte)(90 + ((x * 3 + y * 5) % 120));
                }
            }

            // The frame the reader builds: stride equals width, exactly width * height bytes.
            var frame = new LuminanceImage(pixels, Width, Height, Width);

            runner.EqualLong("K13 the frame width", Width, frame.Width);
            runner.EqualLong("K13 the frame height", Height, frame.Height);
            runner.EqualLong("K13 the frame stride equals the width", Width, frame.Stride);

            var crop = BlackBarDetector.Detect(frame, new BlackBarOptions());

            runner.Check("K13 the raw frame still shows the bars", crop.HasBars);
            runner.EqualLong("K13 the top bar is found", 20, crop.Top);
            runner.EqualLong("K13 the bottom bar is found", 20, crop.Bottom);

            // A buffer shorter than the frame it claims to be must be refused.
            var truncated = false;

            try
            {
                new LuminanceImage(new byte[Width * Height - 1], Width, Height, Width);
            }
            catch (ArgumentException)
            {
                truncated = true;
            }

            runner.Check("K13 a short frame is rejected", truncated);

            // A stride narrower than the width would read rows out of bounds.
            var badStride = false;

            try
            {
                new LuminanceImage(pixels, Width, Height, Width - 1);
            }
            catch (ArgumentOutOfRangeException)
            {
                badStride = true;
            }

            runner.Check("K13 a stride below the width is rejected", badStride);

            runner.Check("K13 a null frame yields no crop",
                !BlackBarDetector.Detect(null, new BlackBarOptions()).HasBars);
        }
    }
}
