using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Printly.Core;

public sealed record ScannerInfo(string Id, string Name);

public sealed record ScanOptions(string ScannerId, bool Color, int Dpi);

/// <summary>A problem worth showing to the person at the phone, in plain words.</summary>
public sealed class ScanException(string message) : Exception(message);

/// <summary>What an operating system provides: finding scanners and scanning one page to JPEG.</summary>
public interface IScannerBackend
{
    Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token);
    Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token);
}

/// <summary>A scanned JPEG and the resolution the scanner really used.</summary>
public sealed record ScanImage(byte[] Jpeg, int Dpi);

/// <summary>
/// Holds scans in memory just long enough for the phone to save them. Nothing is written to disk here, page ids are
/// unguessable, and pages are forgotten after a while.
/// </summary>
public sealed class ScanDesk(IScannerBackend backend, Func<bool> enabled, Func<DateTimeOffset>? clock = null)
{
    public static readonly int[] Resolutions = [150, 300, 600];
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(30);
    private const int MaxPages = 60;
    private const long MaxBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan ListAge = TimeSpan.FromMinutes(1);

    private sealed record Held(string Id, ScanImage Image, JpegInfo Info, DateTimeOffset Time);
    private readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, Held> pages = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim scanning = new(1, 1), listing = new(1, 1);
    private IReadOnlyList<ScannerInfo> scanners = [];
    private DateTimeOffset listed = DateTimeOffset.MinValue;

    public bool Enabled => enabled();

    public async Task<IReadOnlyList<ScannerInfo>> ScannersAsync(CancellationToken token)
    {
        await listing.WaitAsync(token);
        try
        {
            // Finding scanners takes seconds, so remember them; an empty answer is checked again every time.
            if (scanners.Count > 0 && clock() - listed < ListAge) return scanners;
            scanners = await backend.ListAsync(token);
            listed = clock();
            return scanners;
        }
        finally { listing.Release(); }
    }

    /// <summary>Scans one page and returns its id.</summary>
    public async Task<string> ScanAsync(ScanOptions options, CancellationToken token)
    {
        if (!Resolutions.Contains(options.Dpi)) throw new ScanException("Choose one of the listed qualities.");
        if (!(await ScannersAsync(token)).Any(s => s.Id == options.ScannerId)) throw new ScanException("That scanner is no longer connected. Reload this page.");
        if (!await scanning.WaitAsync(0, token)) throw new ScanException("The scanner is busy with another scan. Try again in a moment.");
        try
        {
            var image = await backend.ScanAsync(options, token);
            var info = JpegInfo.Read(image.Jpeg) ?? throw new ScanException("The scanner sent a picture Printly can't read.");
            var held = new Held(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), image, info, clock());
            pages[held.Id] = held;
            Trim();
            return held.Id;
        }
        finally { scanning.Release(); }
    }

    public byte[]? Page(string id) { Trim(); return pages.TryGetValue(id, out var p) ? p.Image.Jpeg : null; }

    public bool Forget(string id) => pages.TryRemove(id, out _);

    /// <summary>One PDF with the given pages in order, or null when any of them is gone.</summary>
    public byte[]? Pdf(IReadOnlyList<string> ids)
    {
        Trim();
        if (ids.Count is 0 or > MaxPages) return null;
        var chosen = ids.Select(id => pages.GetValueOrDefault(id)).ToList();
        return chosen.Contains(null) ? null : JpegPdf.Build(chosen.Select(p => (p!.Image, p.Info)).ToList());
    }

    private void Trim()
    {
        var now = clock();
        long bytes = 0; int count = 0;
        foreach (var page in pages.Values.OrderByDescending(p => p.Time))
        {
            bytes += page.Image.Jpeg.Length;
            // The newest page always stays, however large.
            if (now - page.Time > Keep || count++ > 0 && (count > MaxPages || bytes > MaxBytes)) pages.TryRemove(page.Id, out _);
        }
    }
}

/// <summary>Size and color channels from a JPEG's frame header.</summary>
public sealed record JpegInfo(int Width, int Height, int Components)
{
    public static JpegInfo? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        int i = 2;
        while (i + 4 <= data.Length)
        {
            if (data[i] != 0xFF) return null;
            byte marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; } // padding
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) { i += 2; continue; }
            if (marker is 0xD9 or 0xDA) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            if (length < 2) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (i + 10 > data.Length) return null;
                int height = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]), width = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]);
                byte components = data[i + 9];
                return width > 0 && height > 0 && components is 1 or 3 ? new JpegInfo(width, height, components) : null;
            }
            i += 2 + length;
        }
        return null;
    }
}

/// <summary>Wraps JPEG pages in a PDF without recompressing them.</summary>
public static class JpegPdf
{
    public static byte[] Build(IReadOnlyList<(ScanImage Image, JpegInfo Info)> pages)
    {
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(Encoding.ASCII.GetBytes(s));
        void Begin() { offsets.Add(pdf.Position); Text($"{offsets.Count} 0 obj\n"); }
        Text("%PDF-1.4\n");
        Begin(); Text("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        // Page n (from 0) uses objects 3n+3 (page), 3n+4 (content) and 3n+5 (image).
        Begin(); Text($"<< /Type /Pages /Count {pages.Count} /Kids [{string.Join(' ', pages.Select((_, n) => $"{3 * n + 3} 0 R"))}] >>\nendobj\n");
        for (int n = 0; n < pages.Count; n++)
        {
            var (image, info) = pages[n];
            int dpi = Math.Clamp(image.Dpi, 50, 2400);
            string w = (info.Width * 72.0 / dpi).ToString("0.##", CultureInfo.InvariantCulture), h = (info.Height * 72.0 / dpi).ToString("0.##", CultureInfo.InvariantCulture);
            string content = $"q {w} 0 0 {h} 0 0 cm /Im0 Do Q";
            Begin(); Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w} {h}] /Resources << /XObject << /Im0 {3 * n + 5} 0 R >> >> /Contents {3 * n + 4} 0 R >>\nendobj\n");
            Begin(); Text($"<< /Length {content.Length} >>\nstream\n{content}\nendstream\nendobj\n");
            Begin(); Text($"<< /Type /XObject /Subtype /Image /Width {info.Width} /Height {info.Height} /ColorSpace /{(info.Components == 1 ? "DeviceGray" : "DeviceRGB")} /BitsPerComponent 8 /Filter /DCTDecode /Length {image.Jpeg.Length} >>\nstream\n");
            pdf.Write(image.Jpeg);
            Text("\nendstream\nendobj\n");
        }
        long xref = pdf.Position;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Text(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Text($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}
