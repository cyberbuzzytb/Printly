using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Printly.Core.Raster;

/// <summary>
/// Converts Apple Raster (URF) to a minimal PDF with one Flate-compressed image per page, sized to the
/// raster's physical dimensions. Used where the last hop understands PDF but not URF (CUPS without
/// cups-filters, "Print to PC" folders). Holds one page of pixels in memory at a time.
/// </summary>
public static class UrfToPdf
{
    public static void Convert(byte[] urf, Stream output, RasterLimits limits, CancellationToken token)
    {
        var offsets = new List<long>();
        var pageIds = new List<int>();
        var pdf = new CountingStream(output);
        Write(pdf, "%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        // Object 1: catalog, object 2: page tree (written last, once the page ids are known).
        int next = 3;
        offsets.Add(0); offsets.Add(0); // placeholders for objects 1 and 2
        foreach (var page in RasterDecoder.Decode(urf, limits, token))
        {
            token.ThrowIfCancellationRequested();
            int imageId = next++, contentId = next++, pageId = next++;
            double widthPt = page.Width * 72.0 / page.Dpi, heightPt = page.Height * 72.0 / page.Dpi;

            offsets.Add(pdf.Position);
            byte[] compressed = Deflate(page.Pixels);
            Write(pdf, $"{imageId} 0 obj\n<< /Type /XObject /Subtype /Image /Width {page.Width} /Height {page.Height} /ColorSpace /{(page.Format == RasterFormat.Gray8 ? "DeviceGray" : "DeviceRGB")} /BitsPerComponent 8 /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
            pdf.Write(compressed);
            Write(pdf, "\nendstream\nendobj\n");

            string content = string.Create(CultureInfo.InvariantCulture, $"q {widthPt:0.###} 0 0 {heightPt:0.###} 0 0 cm /Im0 Do Q");
            offsets.Add(pdf.Position);
            Write(pdf, $"{contentId} 0 obj\n<< /Length {content.Length} >>\nstream\n{content}\nendstream\nendobj\n");

            offsets.Add(pdf.Position);
            Write(pdf, string.Create(CultureInfo.InvariantCulture,
                $"{pageId} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {widthPt:0.###} {heightPt:0.###}] /Resources << /XObject << /Im0 {imageId} 0 R >> >> /Contents {contentId} 0 R >>\nendobj\n"));
            pageIds.Add(pageId);
        }
        offsets[0] = pdf.Position;
        Write(pdf, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[1] = pdf.Position;
        Write(pdf, $"2 0 obj\n<< /Type /Pages /Count {pageIds.Count} /Kids [{string.Join(' ', pageIds.Select(id => id + " 0 R"))}] >>\nendobj\n");
        long xref = pdf.Position;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        Write(pdf, sb.ToString());
        pdf.Flush();
    }

    private static byte[] Deflate(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var zlib = new ZLibStream(memory, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(data);
        return memory.ToArray();
    }

    private static void Write(Stream stream, string text) => stream.Write(Encoding.Latin1.GetBytes(text));

    private sealed class CountingStream(Stream inner) : Stream
    {
        public override long Position { get; set; }
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Position += count; }
        public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); Position += buffer.Length; }
        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Position;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
