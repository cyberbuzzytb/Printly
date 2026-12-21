using System.Buffers.Binary;
using Printly.Core.Ipp;
using Printly.Core.Raster;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

/// <summary>Android's Default Print Service and Mopria print to IPP Everywhere printers with PWG Raster or PCLm.</summary>
public class AndroidTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";

    internal static byte[] PwgPage(uint colorSpace, uint bitsPerPixel, int width, int height, byte[] rows, uint dpi = 300)
    {
        var header = new byte[1796];
        void W(int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(offset), value);
        W(276, dpi); W(280, dpi);
        W(372, (uint)width); W(376, (uint)height);
        W(384, 8); W(388, bitsPerPixel); W(392, (uint)(width * bitsPerPixel / 8)); W(396, 0); W(400, colorSpace);
        return [.. header, .. rows];
    }

    internal static byte[] Pwg(params byte[][] pages) => [.. "RaS2"u8.ToArray(), .. pages.SelectMany(p => p)];

    [Fact]
    public void DecodesSrgbAndSgrayPages()
    {
        // srgb_8 4x2: row repeated twice, red x2 then literal green, blue.
        byte[] rgbRows = [0x01, 0x01, 0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0x00, 0xFF];
        // sgray_8 3x1: one 0x10 pixel then fill (white).
        byte[] grayRows = [0x00, 0x00, 0x10, 0x80];
        var pages = PwgRasterDecoder.Decode(Pwg(PwgPage(19, 24, 4, 2, rgbRows), PwgPage(18, 8, 3, 1, grayRows, 600)), new(), default).ToList();
        Assert.Equal(2, pages.Count);
        Assert.Equal(RasterFormat.Rgb24, pages[0].Format);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 }, pages[0].Pixels[..12]);
        Assert.Equal(pages[0].Pixels[..12], pages[0].Pixels[12..]);
        Assert.Equal(RasterFormat.Gray8, pages[1].Format);
        Assert.Equal(600, pages[1].Dpi);
        Assert.Equal(new byte[] { 0x10, 0xFF, 0xFF }, pages[1].Pixels);
    }

    [Fact]
    public void InvertsBlackColourSpaceSoZeroIsWhite()
    {
        var page = PwgRasterDecoder.Decode(Pwg(PwgPage(3, 8, 3, 1, [0x00, 0x00, 0xFF, 0x80])), new(), default).Single();
        Assert.Equal(new byte[] { 0x00, 0xFF, 0xFF }, page.Pixels);
    }

    [Fact]
    public void RasterDecoderPicksFormatByMagic()
    {
        Assert.Single(RasterDecoder.Decode(Pwg(PwgPage(18, 8, 3, 1, [0x00, 0x80])), new(), default));
        Assert.Single(RasterDecoder.Decode(UrfTests.Document(UrfTests.Page(8, 3, 1, [0x00, 0x80])), new(), default));
    }

    [Theory]
    [InlineData(6u, 32u)]   // CMYK
    [InlineData(19u, 8u)]   // bpp does not match sRGB
    public void RejectsUnsupportedPages(uint colorSpace, uint bpp) =>
        Assert.ThrowsAny<Exception>(() => PwgRasterDecoder.Decode(Pwg(PwgPage(colorSpace, bpp, 3, 1, [0x00, 0x80])), new(), default).ToList());

    [Fact]
    public void RandomCorruptionNeverEscapesAsUnexpectedException()
    {
        var valid = Pwg(PwgPage(19, 24, 4, 2, [0x01, 0x01, 0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0x00, 0xFF]));
        var random = new Random(9);
        for (int i = 0; i < 5_000; i++)
        {
            var bytes = (byte[])valid.Clone();
            // Corrupt the fields that matter (sizes, depth, colour space) and the pixel data.
            int index = random.Next(2) == 0 ? 4 + 276 + random.Next(128) : 4 + 1796 + random.Next(bytes.Length - 1800);
            bytes[index] = (byte)random.Next(256);
            try { PwgRasterDecoder.Decode(bytes, new(MaxPixels: 10_000_000), default).ToList(); }
            catch (InvalidDataException) { }
            catch (NotSupportedException) { }
            catch (OverflowException) { }
        }
    }

    [Fact]
    public void AdvertisesIppEverywhereFormats()
    {
        var (service, _) = Service();
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        var formats = response.Find("document-format-supported")!.Strings;
        Assert.Contains("image/pwg-raster", formats);
        Assert.Contains("application/PCLm", formats);
        Assert.Equal(["sgray_8", "srgb_8"], response.Find("pwg-raster-document-type-supported")!.Strings);
        Assert.NotNull(response.Find("pclm-strip-height-preferred"));
        var txt = Mdns.AirPrintTxt.Build(Color, "ipp/print/hp-ink-tank-310-series", "testhost.local", 631);
        string pdl = txt.Single(t => t.StartsWith("pdl=", StringComparison.Ordinal));
        Assert.Contains("image/pwg-raster", pdl);
        Assert.Contains("application/PCLm", pdl);
        Assert.All(txt, t => Assert.True(System.Text.Encoding.UTF8.GetByteCount(t) <= 255));
    }

    [Fact]
    public async Task PrintsPwgRasterAndPclmJobs()
    {
        var (service, sink) = Service();
        var pwg = Pwg(PwgPage(18, 8, 3, 1, [0x00, 0x80]));
        var first = Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: op => op.Add("document-format", IppValue.Str(IppTag.MimeMediaType, "image/pwg-raster"))), pwg);
        Assert.Equal(IppStatus.Ok, first.Code);
        // PCLm is a PDF subset: printed by the PDF path, and phone-side page selection is not applied again.
        var second = Send(service, Request(IppOperation.PrintJob, Uri, id: 2,
            operationAttributes: op => op.Add("document-format", IppValue.Str(IppTag.MimeMediaType, "application/PCLm")),
            jobAttributes: job => job.Add("page-ranges", IppValue.Range(2, 3))), Pdf);
        Assert.Equal(IppStatus.Ok, second.Code);
        await Eventually(() => sink.Jobs.Count, c => c == 2);
        lock (sink.Jobs)
        {
            Assert.Contains(sink.Jobs, j => j.Format == "image/pwg-raster");
            var pclm = Assert.Single(sink.Jobs, j => j.Format == "application/pdf");
            Assert.Null(pclm.Options.PageRanges);
        }
    }

    [Fact]
    public void DetectsPwgRasterSentAsOctetStream() =>
        Assert.Equal("image/pwg-raster", IppPrinterService.DetectFormat(Pwg(PwgPage(18, 8, 3, 1, [0x00, 0x80]))));
}
