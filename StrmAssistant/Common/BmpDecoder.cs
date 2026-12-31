using System;
using System.IO;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Decodes an uncompressed BMP into a <see cref="LuminanceImage"/>.
    ///
    /// Black bar detection needs the pixels of the screenshot. Emby exposes no API that hands out
    /// decoded pixels, and shelling out to ffmpeg for the analysis would make the feature depend
    /// on an external process, so the plugin asks its image processor for a BMP and reads that
    /// here. BMP is the one format that needs no decompressor at all, which keeps the whole
    /// detection path inside this process.
    ///
    /// Only the uncompressed 24 and 32 bit layouts Emby writes are supported; anything else is
    /// reported as unsupported rather than misread.
    /// </summary>
    public static class BmpDecoder
    {
        private const int FileHeaderSize = 14;
        private const int MinimumInfoHeaderSize = 40;

        /// <summary>
        /// Decodes <paramref name="data"/>, or returns null when it is not an uncompressed BMP
        /// this decoder understands.
        /// </summary>
        public static LuminanceImage Decode(byte[] data)
        {
            if (data is null || data.Length < FileHeaderSize + MinimumInfoHeaderSize) return null;

            // "BM"
            if (data[0] != 0x42 || data[1] != 0x4D) return null;

            var pixelOffset = ReadInt32(data, 10);
            var infoHeaderSize = ReadInt32(data, 14);

            if (infoHeaderSize < MinimumInfoHeaderSize) return null;

            var width = ReadInt32(data, 18);
            var rawHeight = ReadInt32(data, 22);
            var bitsPerPixel = ReadInt16(data, 28);
            var compression = ReadInt32(data, 30);

            if (width <= 0 || rawHeight == 0) return null;

            // BI_RGB (0) is the only layout handled here; BI_BITFIELDS and RLE need a palette walk.
            if (compression != 0) return null;

            if (bitsPerPixel != 24 && bitsPerPixel != 32) return null;

            // A negative height means the rows are stored top down; otherwise they are bottom up.
            var bottomUp = rawHeight > 0;
            var height = Math.Abs(rawHeight);

            if (height <= 0) return null;

            var bytesPerPixel = bitsPerPixel / 8;

            // BMP rows are padded to a multiple of four bytes.
            var stride = ((width * bytesPerPixel + 3) / 4) * 4;

            var required = pixelOffset + (long)(height - 1) * stride + (long)width * bytesPerPixel;

            if (pixelOffset < 0 || required > data.Length) return null;

            var pixels = new byte[width * height];

            for (var y = 0; y < height; y++)
            {
                var sourceRow = bottomUp ? height - 1 - y : y;
                var rowStart = pixelOffset + (long)sourceRow * stride;
                var outputRow = y * width;

                for (var x = 0; x < width; x++)
                {
                    var offset = rowStart + x * bytesPerPixel;

                    // BMP stores BGR(A).
                    var b = data[offset];
                    var g = data[offset + 1];
                    var r = data[offset + 2];

                    pixels[outputRow + x] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                }
            }

            return new LuminanceImage(pixels, width, height, width);
        }

        /// <summary>
        /// Builds an uncompressed 24 bit BMP from packed RGB(A) pixels. Used by the verification
        /// project to synthesise test images; the plugin itself never writes a BMP.
        /// </summary>
        public static byte[] Encode(byte[] rgb, int width, int height, int bytesPerPixel)
        {
            if (rgb is null) throw new ArgumentNullException(nameof(rgb));
            if (bytesPerPixel != 3 && bytesPerPixel != 4)
            {
                throw new ArgumentOutOfRangeException(nameof(bytesPerPixel));
            }

            var outputBytesPerPixel = 3;
            var stride = ((width * outputBytesPerPixel + 3) / 4) * 4;
            var pixelOffset = FileHeaderSize + MinimumInfoHeaderSize;
            var imageSize = stride * height;
            var total = pixelOffset + imageSize;

            var data = new byte[total];

            // File header.
            data[0] = 0x42;
            data[1] = 0x4D;
            WriteInt32(data, 2, total);
            WriteInt32(data, 10, pixelOffset);

            // Info header (BITMAPINFOHEADER).
            WriteInt32(data, 14, MinimumInfoHeaderSize);
            WriteInt32(data, 18, width);
            WriteInt32(data, 22, height); // bottom up
            WriteInt16(data, 26, 1);      // planes
            WriteInt16(data, 28, 24);     // bits per pixel
            WriteInt32(data, 30, 0);      // BI_RGB
            WriteInt32(data, 34, imageSize);
            WriteInt32(data, 38, 2835);   // 72 dpi
            WriteInt32(data, 42, 2835);

            for (var y = 0; y < height; y++)
            {
                var sourceRow = height - 1 - y;
                var rowStart = pixelOffset + y * stride;

                for (var x = 0; x < width; x++)
                {
                    var source = (sourceRow * width + x) * bytesPerPixel;
                    var target = rowStart + x * outputBytesPerPixel;

                    data[target] = rgb[source + 2];     // B
                    data[target + 1] = rgb[source + 1]; // G
                    data[target + 2] = rgb[source];     // R
                }
            }

            return data;
        }

        private static int ReadInt32(byte[] data, int offset)
        {
            return data[offset] |
                   (data[offset + 1] << 8) |
                   (data[offset + 2] << 16) |
                   (data[offset + 3] << 24);
        }

        private static int ReadInt16(byte[] data, int offset)
        {
            return data[offset] | (data[offset + 1] << 8);
        }

        private static void WriteInt32(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
            data[offset + 2] = (byte)((value >> 16) & 0xFF);
            data[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteInt16(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
        }
    }
}
