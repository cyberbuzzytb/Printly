using System.Buffers.Binary;

namespace Printly.Core.Raster;

public enum RasterFormat { Gray8, Rgb24 }

/// <summary>A decoded page: tightly packed rows, top to bottom.</summary>
public sealed record RasterPage(int Width, int Height, int Dpi, RasterFormat Format, byte[] Pixels)
{
    /// <summary>Where this page starts in the document, for <see cref="RasterDecoder.DecodeAt"/>.</summary>
    public int Offset { get; init; }
    public int Stride => Width * (Format == RasterFormat.Gray8 ? 1 : 3);
}

/// <summary>
/// Decodes Apple Raster (UNIRAST, MIME image/urf), the format iOS sends to AirPrint printers.
/// File: "UNIRAST\0" + u32 page count. Page: 32-byte header (bpp, colorspace, duplex, quality, ...,
/// width, height, dpi) followed by PackBits-like line-repeat compressed rows.
/// </summary>
public static class UrfDecoder
{
    private static ReadOnlySpan<byte> Magic => "UNIRAST\0"u8;
    private const int PageHeaderBytes = 32;

    public static IEnumerable<RasterPage> Decode(byte[] input, RasterLimits limits, CancellationToken token)
    {
        if (input.Length < 12 || !input.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("The Apple Raster document header is invalid.");
        uint declaredPages = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(8, 4));
        if (declaredPages > limits.MaxPages) throw new InvalidDataException($"The Apple Raster document declares {declaredPages} pages; the limit is {limits.MaxPages}.");
        return DecodePages(input, 12, declaredPages, limits, token);
    }

    internal static IEnumerable<RasterPage> DecodePages(byte[] input, int position, uint declaredPages, RasterLimits limits, CancellationToken token)
    {
        int count = 0;
        long totalPixels = 0;
        while (position < input.Length && (declaredPages == 0 || count < declaredPages))
        {
            token.ThrowIfCancellationRequested();
            if (count >= limits.MaxPages) throw new InvalidDataException($"The Apple Raster document exceeds the {limits.MaxPages}-page limit.");
            if (position + PageHeaderBytes > input.Length) throw new InvalidDataException("The Apple Raster page header is truncated.");
            int offset = position;
            byte bpp = input[position];
            byte colorSpace = input[position + 1];
            int width = checked((int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 12, 4))));
            int height = checked((int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 16, 4))));
            uint dpi = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 20, 4));
            position += PageHeaderBytes;
            // Printly advertises URF W8 (8-bit sGray) and SRGB24 only, so iOS never sends 16-bit or CMYK pages.
            if (bpp is not (8 or 24)) throw new NotSupportedException($"Apple Raster color depth {bpp} is not supported.");
            if (width <= 0 || height <= 0 || width > 20_000 || height > 20_000) throw new InvalidDataException("The Apple Raster page dimensions are invalid.");
            totalPixels = checked(totalPixels + (long)width * height);
            if (totalPixels > limits.MaxPixels) throw new InvalidDataException("The Apple Raster job is too large to print safely.");

            int bytesPerPixel = bpp / 8;
            var packed = DecodeRows(input, ref position, width, height, bytesPerPixel, 0xFF, token);
            // Pixels are stored in R,G,B order (8 bpp: luminance, 0 = black). Colour space byte is informational here.
            _ = colorSpace;
            var page = new RasterPage(width, height, Dpi(dpi), bytesPerPixel == 1 ? RasterFormat.Gray8 : RasterFormat.Rgb24, packed) { Offset = offset };
            count++;
            yield return page;
        }
        if (count == 0) throw new InvalidDataException("The Apple Raster document contains no pages.");
        if (declaredPages != 0 && count != declaredPages) throw new InvalidDataException($"The Apple Raster header declares {declaredPages} pages, but {count} were present.");
        if (position != input.Length) throw new InvalidDataException("The Apple Raster document has unexpected trailing data.");
    }

    private static int Dpi(uint dpi) => dpi is >= 72 and <= 1200 ? (int)dpi : 300;

    /// <summary>
    /// Decodes the line-repeat + PackBits-style row compression shared by Apple Raster and PWG Raster
    /// (PWG 5102.4 4.3.1.2): a repeat byte per line, then packets of 0..127 (repeat next pixel n+1 times),
    /// 129..255 (257-n literal pixels) or 128 (fill the rest of the line with <paramref name="fill"/>).
    /// </summary>
    internal static byte[] DecodeRows(byte[] input, ref int position, int width, int height, int bytesPerPixel, byte fill, CancellationToken token)
    {
        int rowBytes = checked(width * bytesPerPixel);
        var raster = new byte[checked((long)rowBytes * height) <= int.MaxValue ? rowBytes * height : throw new InvalidDataException("Page too large.")];
        var row = new byte[rowBytes];
        int y = 0;
        while (y < height)
        {
            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
            if (position >= input.Length) throw new InvalidDataException("The raster pixel data ended early.");
            int repeat = input[position++] + 1;
            if (repeat > height - y) throw new InvalidDataException("A raster line-repeat count exceeds the page height.");
            int column = 0;
            while (column < rowBytes)
            {
                if (position >= input.Length) throw new InvalidDataException("A raster row is truncated.");
                byte control = input[position++];
                if (control == 0x80)
                {
                    // Fill the rest of the line with the colour space's white.
                    Array.Fill(row, fill, column, rowBytes - column);
                    column = rowBytes;
                }
                else if (control < 0x80)
                {
                    int pixels = control + 1, bytes = pixels * bytesPerPixel;
                    if (position + bytesPerPixel > input.Length || column + bytes > rowBytes) throw new InvalidDataException("A raster repeat packet is invalid.");
                    for (int n = 0; n < pixels; n++) Buffer.BlockCopy(input, position, row, column + n * bytesPerPixel, bytesPerPixel);
                    position += bytesPerPixel; column += bytes;
                }
                else
                {
                    int pixels = 257 - control, bytes = pixels * bytesPerPixel;
                    if (position + bytes > input.Length || column + bytes > rowBytes) throw new InvalidDataException("A raster literal packet is invalid.");
                    Buffer.BlockCopy(input, position, row, column, bytes);
                    position += bytes; column += bytes;
                }
            }
            for (int r = 0; r < repeat; r++) Buffer.BlockCopy(row, 0, raster, (y + r) * rowBytes, rowBytes);
            y += repeat;
        }
        return raster;
    }
}

public sealed record RasterLimits(int MaxPages = 200, long MaxPixels = 600_000_000);
