using System.Buffers.Binary;

namespace Printly.Core.Raster;

/// <summary>
/// Decodes PWG Raster (PWG 5102.4, MIME image/pwg-raster), the IPP Everywhere raster format that Android's
/// built-in Default Print Service and Mopria send. File: "RaS2" sync word, then per page a 1796-byte
/// big-endian header followed by rows compressed exactly like Apple Raster.
/// Printly advertises sgray_8 and srgb_8; the other 8-bit-per-colour gray and RGB spaces are accepted too.
/// </summary>
public static class PwgRasterDecoder
{
    private static ReadOnlySpan<byte> Magic => "RaS2"u8;
    private const int PageHeaderBytes = 1796;

    // cups_cspace_t values (PWG 5102.4 4.3.1.1 cupsColorSpace).
    private const uint ColorSpaceW = 0, ColorSpaceRgb = 1, ColorSpaceK = 3, ColorSpaceSw = 18, ColorSpaceSrgb = 19, ColorSpaceAdobeRgb = 20;

    public static bool IsPwgRaster(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    public static IEnumerable<RasterPage> Decode(byte[] input, RasterLimits limits, CancellationToken token)
    {
        if (input.Length < 4 || !IsPwgRaster(input)) throw new InvalidDataException("The PWG Raster document header is invalid.");
        return DecodePages(input, 4, limits, token);
    }

    internal static IEnumerable<RasterPage> DecodePages(byte[] input, int position, RasterLimits limits, CancellationToken token)
    {
        int count = 0;
        long totalPixels = 0;
        while (position < input.Length)
        {
            token.ThrowIfCancellationRequested();
            if (count >= limits.MaxPages) throw new InvalidDataException($"The PWG Raster document exceeds the {limits.MaxPages}-page limit.");
            if (position + PageHeaderBytes > input.Length) throw new InvalidDataException("The PWG Raster page header is truncated.");
            int start = position;
            uint U(int offset) => BinaryPrimitives.ReadUInt32BigEndian(input.AsSpan(start + offset, 4));
            uint xDpi = U(276), yDpi = U(280);
            uint width = U(372), height = U(376), bitsPerColor = U(384), bitsPerPixel = U(388), bytesPerLine = U(392), colorOrder = U(396), colorSpace = U(400);
            position += PageHeaderBytes;

            if (colorOrder != 0) throw new NotSupportedException("Only chunky (interleaved) PWG Raster pages are supported.");
            if (bitsPerColor != 8) throw new NotSupportedException($"PWG Raster with {bitsPerColor} bits per colour is not supported.");
            bool rgb = colorSpace is ColorSpaceRgb or ColorSpaceSrgb or ColorSpaceAdobeRgb;
            bool gray = colorSpace is ColorSpaceW or ColorSpaceSw or ColorSpaceK;
            if (!rgb && !gray) throw new NotSupportedException($"PWG Raster colour space {colorSpace} is not supported.");
            if (bitsPerPixel != (rgb ? 24u : 8u)) throw new InvalidDataException("The PWG Raster bits per pixel do not match the colour space.");
            if (width is 0 or > 20_000 || height is 0 or > 20_000) throw new InvalidDataException("The PWG Raster page dimensions are invalid.");
            int bytesPerPixel = rgb ? 3 : 1;
            if (bytesPerLine != width * (uint)bytesPerPixel) throw new InvalidDataException("The PWG Raster bytes per line do not match the page width.");
            if (xDpi != yDpi) throw new NotSupportedException("PWG Raster pages with different horizontal and vertical resolutions are not supported.");
            totalPixels = checked(totalPixels + (long)width * height);
            if (totalPixels > limits.MaxPixels) throw new InvalidDataException("The PWG Raster job is too large to print safely.");

            // Black (K) is the only accepted space where 0 means white; everything else uses 0xFF for white.
            bool black = colorSpace == ColorSpaceK;
            var pixels = UrfDecoder.DecodeRows(input, ref position, (int)width, (int)height, bytesPerPixel, black ? (byte)0x00 : (byte)0xFF, token);
            if (black) for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)~pixels[i];
            count++;
            yield return new RasterPage((int)width, (int)height, xDpi is >= 72 and <= 1200 ? (int)xDpi : 300, rgb ? RasterFormat.Rgb24 : RasterFormat.Gray8, pixels) { Offset = start };
        }
        if (count == 0) throw new InvalidDataException("The PWG Raster document contains no pages.");
    }
}

/// <summary>Decodes either raster format Printly accepts, chosen by the stream's magic bytes.</summary>
public static class RasterDecoder
{
    public static IEnumerable<RasterPage> Decode(byte[] input, RasterLimits limits, CancellationToken token) =>
        PwgRasterDecoder.IsPwgRaster(input) ? PwgRasterDecoder.Decode(input, limits, token) : UrfDecoder.Decode(input, limits, token);

    /// <summary>Decodes one page of an already validated document, given its <see cref="RasterPage.Offset"/>.</summary>
    public static RasterPage DecodeAt(byte[] input, int offset, RasterLimits limits, CancellationToken token) =>
        (PwgRasterDecoder.IsPwgRaster(input) ? PwgRasterDecoder.DecodePages(input, offset, limits, token) : UrfDecoder.DecodePages(input, offset, 0, limits, token)).First();

    /// <summary>True for the MIME types handled as raster pages.</summary>
    public static bool IsRasterFormat(string format) => format is "image/urf" or "image/pwg-raster";
}
