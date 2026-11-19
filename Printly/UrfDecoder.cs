using System.Buffers.Binary;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Printly;

/// <summary>Decodes the framed UNIRAST/Apple Raster stream used by AirPrint (IPP image/urf).</summary>
internal static class UrfDecoder
{
    private static ReadOnlySpan<byte> Magic => "UNIRAST\0"u8;
    private const int PageHeaderBytes = 32;
    private const int MaxPages = 50;
    private const long MaxPixels = 50_000_000;

    public static IReadOnlyList<BitmapSource> Decode(byte[] input, CancellationToken token)
    {
        if (input.Length < 12 || !input.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("The Apple Raster document header is invalid.");
        int position = 8;
        uint declaredPages = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position, 4)); position += 4;
        if (declaredPages > MaxPages) throw new InvalidDataException($"The Apple Raster document declares {declaredPages} pages; the limit is {MaxPages}.");

        var pages = new List<BitmapSource>(); long totalPixels = 0;
        while (position < input.Length && (declaredPages == 0 || pages.Count < declaredPages))
        {
            token.ThrowIfCancellationRequested();
            if (pages.Count >= MaxPages) throw new InvalidDataException($"The Apple Raster document exceeds Printly's {MaxPages}-page limit.");
            if (position + PageHeaderBytes > input.Length) throw new InvalidDataException("The Apple Raster page header is truncated.");
            byte bpp = input[position];
            uint width = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 12, 4));
            uint height = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 16, 4));
            uint dpi = BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(position + 20, 4));
            if (dpi is 0 or > 1200) dpi = 300;
            position += PageHeaderBytes;

            if (bpp is not (8 or 24 or 32)) throw new NotSupportedException($"Apple Raster color depth {bpp} is not supported.");
            if (width == 0 || height == 0 || width > 16_000 || height > 16_000) throw new InvalidDataException("The Apple Raster page dimensions are invalid.");
            long pixels = checked((long)width * height); totalPixels = checked(totalPixels + pixels);
            if (totalPixels > MaxPixels) throw new InvalidDataException("The Apple Raster job is too large to rasterize safely.");
            int bytesPerPixel = bpp / 8;
            int rowBytes = checked((int)width * bytesPerPixel);
            var raster = new byte[checked(rowBytes * (int)height)];
            DecodePageRows(input, ref position, raster, (int)width, (int)height, bytesPerPixel, token);

            BitmapSource source = bpp switch
            {
                8 => BitmapSource.Create((int)width, (int)height, dpi, dpi, PixelFormats.Gray8, null, raster, rowBytes),
                24 => BitmapSource.Create((int)width, (int)height, dpi, dpi, PixelFormats.Rgb24, null, raster, rowBytes),
                32 => CreateBgra((int)width, (int)height, dpi, raster),
                _ => throw new InvalidDataException("Unsupported Apple Raster pixel format.")
            };
            source.Freeze(); pages.Add(source);
        }
        if (pages.Count == 0) throw new InvalidDataException("The Apple Raster document contains no pages.");
        if (declaredPages != 0 && pages.Count != declaredPages) throw new InvalidDataException($"The Apple Raster header declares {declaredPages} pages, but only {pages.Count} were present.");
        if (position != input.Length) throw new InvalidDataException("The Apple Raster document contains unparsed trailing bytes.");
        return pages;
    }

    private static void DecodePageRows(byte[] input, ref int position, byte[] raster, int width, int height, int bytesPerPixel, CancellationToken token)
    {
        int rowBytes = checked(width * bytesPerPixel); int row = 0;
        while (row < height)
        {
            token.ThrowIfCancellationRequested();
            if (position >= input.Length) throw new InvalidDataException("The Apple Raster pixel stream ended before the declared page height.");
            int repeatedRows = input[position++] + 1;
            if (repeatedRows > height - row) throw new InvalidDataException("The Apple Raster line-repeat count exceeds the page height.");
            var packedRow = new byte[rowBytes]; int column = 0;
            while (column < rowBytes)
            {
                if (position >= input.Length) throw new InvalidDataException("The Apple Raster row data is truncated.");
                byte control = input[position++];
                if (control == 128)
                {
                    Array.Fill(packedRow, (byte)0xFF, column, rowBytes - column);
                    column = rowBytes;
                }
                else if (control <= 127)
                {
                    int count = control + 1;
                    if (position + bytesPerPixel > input.Length || checked(column + count * bytesPerPixel) > rowBytes)
                        throw new InvalidDataException("The Apple Raster repeated-pixel packet is invalid.");
                    for (int i = 0; i < bytesPerPixel; i++) packedRow[column + i] = input[position + bytesPerPixel - i - 1];
                    position += bytesPerPixel;
                    for (int n = 1; n < count; n++) Array.Copy(packedRow, column, packedRow, column + n * bytesPerPixel, bytesPerPixel);
                    column += count * bytesPerPixel;
                }
                else
                {
                    int count = 257 - control; int byteCount = checked(count * bytesPerPixel);
                    if (position + byteCount > input.Length || checked(column + byteCount) > rowBytes)
                        throw new InvalidDataException("The Apple Raster literal-pixel packet is invalid.");
                    for (int n = 0; n < count; n++)
                        for (int i = 0; i < bytesPerPixel; i++)
                            packedRow[column + n * bytesPerPixel + i] = input[position + n * bytesPerPixel + bytesPerPixel - i - 1];
                    position += byteCount; column += byteCount;
                }
            }
            for (int copy = 0; copy < repeatedRows; copy++)
                Buffer.BlockCopy(packedRow, 0, raster, (row + copy) * rowBytes, rowBytes);
            row += repeatedRows;
        }
    }

    private static BitmapSource CreateBgra(int width, int height, uint dpi, byte[] rgba)
    {
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = rgba[i + 3];
        }
        return BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, bgra, width * 4);
    }
}
