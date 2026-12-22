using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Printly.Core;

/// <summary>A paper size known to Printly, keyed by its PWG 5101.1 self-describing name.</summary>
public sealed record MediaSize(string Key, string Label, string Pwg, int WidthHundredthsMm, int HeightHundredthsMm);

public static class MediaCatalog
{
    public static IReadOnlyList<MediaSize> All { get; } = [
        new("ISOA4", "A4 · 210 × 297 mm", "iso_a4_210x297mm", 21000, 29700),
        new("ISOA5", "A5 · 148 × 210 mm", "iso_a5_148x210mm", 14800, 21000),
        new("NorthAmericaLetter", "Letter · 8.5 × 11 in", "na_letter_8.5x11in", 21590, 27940),
        new("NorthAmericaLegal", "Legal · 8.5 × 14 in", "na_legal_8.5x14in", 21590, 35560),
        new("NorthAmerica4x6", "Photo · 4 × 6 in", "na_index-4x6_4x6in", 10160, 15240),
        new("NorthAmerica5x7", "Photo · 5 × 7 in", "na_5x7_5x7in", 12700, 17780),
        new("NorthAmerica8x10", "Photo · 8 × 10 in", "na_govt-letter_8x10in", 20320, 25400),
        new("JapanLPhoto", "Photo · 3.5 × 5 in", "oe_photo-l_3.5x5in", 8890, 12700),
        new("JapanHagakiPostcard", "Postcard · 100 × 148 mm", "jpn_hagaki_100x148mm", 10000, 14800),
        new("ISOA3", "A3 · 297 × 420 mm", "iso_a3_297x420mm", 29700, 42000),
        new("ISOA6", "A6 · 105 × 148 mm", "iso_a6_105x148mm", 10500, 14800),
        new("ISOB5", "B5 (ISO) · 176 × 250 mm", "iso_b5_176x250mm", 17600, 25000),
        new("JISB5", "B5 (JIS) · 182 × 257 mm", "jis_b5_182x257mm", 18200, 25700),
        new("NorthAmericaTabloid", "Tabloid · 11 × 17 in", "na_ledger_11x17in", 27940, 43180),
        new("NorthAmericaExecutive", "Executive · 7.25 × 10.5 in", "na_executive_7.25x10.5in", 18415, 26670),
        new("NorthAmericaStatement", "Statement · 5.5 × 8.5 in", "na_invoice_5.5x8.5in", 13970, 21590),
        new("OtherMetricFolio", "Folio · 8.5 × 13 in", "na_foolscap_8.5x13in", 21590, 33020),
        new("NorthAmericaNumber10Envelope", "Envelope #10 · 4.125 × 9.5 in", "na_number-10_4.125x9.5in", 10478, 24130),
        new("ISODLEnvelope", "Envelope DL · 110 × 220 mm", "iso_dl_110x220mm", 11000, 22000),
        new("ISOC5Envelope", "Envelope C5 · 162 × 229 mm", "iso_c5_162x229mm", 16200, 22900),
        new("Label100x150", "Label · 100 × 150 mm", "om_100x150mm_100x150mm", 10000, 15000),
    ];

    public const string FallbackPwg = "na_letter_8.5x11in";

    /// <summary>Finds a well-known size by Windows key or PWG name.</summary>
    public static MediaSize? FindKnown(string? keyOrPwg) =>
        keyOrPwg is null ? null : All.FirstOrDefault(m => m.Key.Equals(keyOrPwg, StringComparison.OrdinalIgnoreCase) || m.Pwg.Equals(keyOrPwg, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds a well-known size, or reads the dimensions out of any other PWG name (label printers have their own sizes).</summary>
    public static MediaSize? Find(string? keyOrPwg) => FindKnown(keyOrPwg) ?? Parse(keyOrPwg);

    /// <summary>PWG 5101.1 names describe themselves: class_name_WIDTHxHEIGHTunit, with unit "in" or "mm".</summary>
    private static MediaSize? Parse(string? pwg)
    {
        if (pwg is null || pwg.Length > 127 || pwg.Split('_') is not { Length: 3 } parts) return null;
        if (parts[0] == "custom" && parts[1] is "min" or "max") return null; // CUPS advertises its limits this way
        string size = parts[2];
        double unit = size.EndsWith("mm", StringComparison.Ordinal) ? 100 : size.EndsWith("in", StringComparison.Ordinal) ? 2540 : 0;
        if (unit == 0 || size[..^2].Split('x') is not { Length: 2 } sides) return null;
        if (!double.TryParse(sides[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double w)
            || !double.TryParse(sides[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double h)) return null;
        if (w * unit is < 500 or > 200_000 || h * unit is < 500 or > 200_000) return null;
        return new MediaSize(pwg, $"{sides[0]} × {sides[1]} {size[^2..]}", pwg, (int)Math.Round(w * unit), (int)Math.Round(h * unit));
    }

    public const int MinCustom = 1000, MaxCustom = 120_000; // 1 cm to 120 cm

    /// <summary>A paper size typed by the owner. Unit is "in" or "cm"; returns null when it is not a sensible size.</summary>
    public static MediaSize? FromOwner(double width, double height, string unit)
    {
        double factor = unit switch { "in" => 2540, "cm" => 1000, _ => 0 };
        if (factor == 0 || !double.IsFinite(width) || !double.IsFinite(height)) return null;
        double w = width * factor, h = height * factor;
        if (w is < MinCustom or > MaxCustom || h is < MinCustom or > MaxCustom) return null;
        int wide = (int)Math.Round(w), high = (int)Math.Round(h);
        if (All.FirstOrDefault(m => Math.Abs(m.WidthHundredthsMm - wide) <= 50 && Math.Abs(m.HeightHundredthsMm - high) <= 50) is { } known) return known;
        if (unit == "cm") return Custom(wide, high);
        string size = string.Create(CultureInfo.InvariantCulture, $"{width:0.###}x{height:0.###}in");
        return Parse($"oe_{size}_{size}");
    }

    /// <summary>A self-describing name for a driver's own paper size.</summary>
    public static MediaSize Custom(int widthHundredthsMm, int heightHundredthsMm)
    {
        string size = string.Create(CultureInfo.InvariantCulture, $"{widthHundredthsMm / 100.0:0.##}x{heightHundredthsMm / 100.0:0.##}mm");
        return Parse($"om_{size}_{size}") ?? new MediaSize(size, size, $"om_{size}_{size}", widthHundredthsMm, heightHundredthsMm);
    }

    /// <summary>
    /// A queue with fewer well-known sizes than this is treated as a label or receipt printer, and its own sizes are
    /// offered too. Ordinary printers list dozens of odd sizes that would only clutter the phone.
    /// </summary>
    public const int FewKnownSizes = 3;
    public const int MaxOwnSizes = 40;

    /// <summary>Finds which of the offered sizes has the given dimensions, within 1 mm.</summary>
    public static MediaSize? Match(IEnumerable<string> offered, int width, int height)
    {
        if (FindByDimensions(width, height) is { } known && offered.Contains(known.Pwg)) return known;
        return offered.Select(Find).OfType<MediaSize>()
            .Where(m => Math.Abs(m.WidthHundredthsMm - width) <= 100 && Math.Abs(m.HeightHundredthsMm - height) <= 100)
            .MinBy(m => Math.Abs(m.WidthHundredthsMm - width) + Math.Abs(m.HeightHundredthsMm - height));
    }

    /// <summary>Finds the size within 1 mm of the given dimensions, in either orientation.</summary>
    public static MediaSize? FindByDimensions(int width, int height)
    {
        static bool Near(int a, int b) => Math.Abs(a - b) <= 100;
        return All.FirstOrDefault(m => Near(m.WidthHundredthsMm, width) && Near(m.HeightHundredthsMm, height)
            || Near(m.WidthHundredthsMm, height) && Near(m.HeightHundredthsMm, width));
    }
}

/// <summary>Choices the owner has taken away from phones: the printer's default is always used.</summary>
[Flags]
public enum PhoneLocks { None = 0, Paper = 1, Quality = 2, Color = 4, Sides = 8, Copies = 16, PagesPerSheet = 32 }

/// <summary>The protocol-facing description of one shared printer queue.</summary>
public sealed record SharedPrinter
{
    /// <summary>The operating system's queue name. Used for routing and job submission; never changes for a queue.</summary>
    public required string Name { get; init; }
    /// <summary>Pages printed on each side of a sheet when the phone doesn't choose: 1, 2 or 4.</summary>
    public int PagesPerSheet { get; init; } = 1;
    /// <summary>What phones can choose from: only the default when the owner locked it or the printer saves files.</summary>
    public IReadOnlyList<int> PagesPerSheetChoices => SavesFiles || Locks.HasFlag(PhoneLocks.PagesPerSheet) ? [PagesPerSheet] : [1, 2, 4];
    /// <summary>Jobs become files, saved the way the phone sent them.</summary>
    public bool SavesFiles { get; init; }
    /// <summary>What phones see. Defaults to the queue name; the owner can rename it on the settings page.</summary>
    public string? DisplayName { get; init; }
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;
    public string MakeAndModel { get; init; } = "Windows printer";
    public string Location { get; init; } = "";
    public bool IsColor { get; init; }
    public bool IsDuplex { get; init; }
    /// <summary>Two-sided by hand: fronts print, the owner flips the stack, then presses Continue for the backs.</summary>
    public bool ManualDuplex { get; init; }
    /// <summary>Manual two-sided: print the back sides last page first (most printers that stack face down need this).</summary>
    public bool BacksReversed { get; init; } = true;
    /// <summary>Manual two-sided: turn the back sides upside down (for printers that feed the flipped stack the other way).</summary>
    public bool BacksRotated { get; init; }

    /// <summary>
    /// The printer's own driver walks the owner through two-sided printing on a one-sided printer (for example HP's
    /// "print on both sides manually" window with a flip picture). It only shows on a signed-in desktop.
    /// </summary>
    public bool DriverFlipGuide { get; init; }
    /// <summary>PWG media names this queue accepts; the first entry is used if the default is missing.</summary>
    public IReadOnlyList<string> SupportedMedia { get; init; } = MediaCatalog.All.Select(m => m.Pwg).ToArray();
    public string DefaultMedia { get; init; } = MediaCatalog.FallbackPwg;
    public int DefaultCopies { get; init; } = 1;
    public string DefaultColorMode { get; init; } = "color";
    public string DefaultSides { get; init; } = "one-sided";
    public int DefaultQuality { get; init; } = 4;
    /// <summary>A human-readable status (for printer-state-message); never blocks printing.</summary>
    public string StatusMessage { get; init; } = "";

    /// <summary>
    /// Only the default is advertised for these, and a job that asks for something else still gets the default:
    /// not every phone reads what a printer supports.
    /// </summary>
    public PhoneLocks Locks { get; init; }

    public string EffectiveDefaultMedia => SupportedMedia.Contains(DefaultMedia) ? DefaultMedia : SupportedMedia.FirstOrDefault() ?? MediaCatalog.FallbackPwg;
    public string EffectiveColorMode => IsColor && DefaultColorMode == "color" ? "color" : "monochrome";
    public string EffectiveSides => IsDuplex && DefaultSides is "two-sided-long-edge" or "two-sided-short-edge" ? DefaultSides : "one-sided";

    /// <summary>A stable RFC 4122 name-based UUID for this queue on this host.</summary>
    public Guid StableId(string host)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes("printly:" + host.ToLowerInvariant() + ":" + Name));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}

/// <summary>Job ticket values after merging client choices with the queue defaults.</summary>
public sealed record PrintOptions(
    int Copies = 1,
    string Sides = "one-sided",
    string ColorMode = "color",
    string Media = MediaCatalog.FallbackPwg,
    int? Orientation = null,
    int Quality = 4,
    string Scaling = "auto",
    IReadOnlyList<PageRange>? PageRanges = null,
    bool ManualDuplex = false,
    DuplexPass Pass = DuplexPass.All,
    bool BacksReversed = true,
    bool BacksRotated = false,
    bool DriverFlipGuide = false,
    int PagesPerSheet = 1)
{
    /// <summary>
    /// The binding edge to ask the printer for. Two pages per sheet turns the sheet sideways, so the edge swaps to keep
    /// the pages turning the way the phone asked for.
    /// </summary>
    public string SheetSides() => PagesPerSheet != 2 ? Sides : Sides switch
    {
        "two-sided-long-edge" => "two-sided-short-edge",
        "two-sided-short-edge" => "two-sided-long-edge",
        _ => Sides,
    };
}

/// <summary>Arranges pages on sheets when several pages share a sheet.</summary>
public static class SheetPlan
{
    /// <summary>Groups the chosen pages into sheet sides.</summary>
    public static IReadOnlyList<int[]> Sides(IReadOnlyList<int> pages, int pagesPerSheet) => pages.Chunk(Math.Max(1, pagesPerSheet)).ToList();

    /// <summary>Two pages per sheet lie side by side on a sheet turned the other way.</summary>
    public static bool SheetIsLandscape(bool pageIsLandscape, int pagesPerSheet) => pagesPerSheet == 2 ? !pageIsLandscape : pageIsLandscape;

    /// <summary>
    /// A phone's orientation describes its paper choice, not always the pages: Android says portrait for landscape
    /// PDFs too. A single page can be turned to fit, but turned cells would be read in the wrong order, so with
    /// several pages per sheet the pages themselves decide.
    /// </summary>
    public static bool SheetIsLandscape(int? orientation, bool pageIsLandscape, int pagesPerSheet) => pagesPerSheet > 1
        ? SheetIsLandscape(pageIsLandscape, pagesPerSheet)
        : orientation switch { 4 or 5 => true, 3 or 6 => false, _ => pageIsLandscape };

    public static (int Columns, int Rows) Grid(int pagesPerSheet, bool sheetIsLandscape) => pagesPerSheet switch
    {
        2 => sheetIsLandscape ? (2, 1) : (1, 2),
        4 => (2, 2),
        _ => (1, 1),
    };
}

/// <summary>Which sides a print pass covers when two-sided printing is done by hand.</summary>
public enum DuplexPass { All, Fronts, Backs }

/// <summary>Page order for manual two-sided printing. Page numbers are 1-based; null means a blank side.</summary>
public static class ManualDuplexPlan
{
    /// <summary>
    /// The pages to print in order, as sheet sides: each copy is padded to an even count so copies never share a sheet.
    /// Fronts are sides 1, 3, 5…; backs are sides 2, 4, 6…, reversed when the flipped stack comes back last page first.
    /// </summary>
    public static IReadOnlyList<int?> Pages(IReadOnlyList<int> selected, int copies, DuplexPass pass, bool backsReversed)
    {
        var sides = new List<int?>();
        for (int c = 0; c < Math.Max(1, copies); c++)
        {
            sides.AddRange(selected.Select(p => (int?)p));
            if (pass != DuplexPass.All && selected.Count % 2 == 1) sides.Add(null);
        }
        if (pass == DuplexPass.All) return sides;
        var fronts = new List<int?>();
        var backs = new List<int?>();
        for (int i = 0; i < sides.Count; i += 2) { fronts.Add(sides[i]); backs.Add(sides[i + 1]); }
        if (pass == DuplexPass.Fronts) return fronts;
        if (backsReversed) backs.Reverse();
        // Blank backs at the very end need no paper; blanks anywhere else keep the sheets paired.
        while (backs.Count > 0 && backs[^1] is null) backs.RemoveAt(backs.Count - 1);
        return backs;
    }

    public static int BackSides(IReadOnlyList<int> selected, int copies) => Pages(selected, copies, DuplexPass.Backs, false).Count(p => p is not null);
}

/// <summary>What a sink learned while printing, for decisions the job manager makes afterwards.</summary>
public sealed class PrintReport
{
    /// <summary>Back sides that still need printing after a front pass, or -1 when the sink can't tell.</summary>
    public int BackSides { get; set; } = -1;

    /// <summary>
    /// Set when the sink should not return until the printer has finished the pages (not just accepted them),
    /// as two-sided printing by hand needs: the owner must not flip a stack that is still coming out.
    /// </summary>
    public bool WaitUntilPrinted { get; init; }

    /// <summary>True when the sink saw the printer finish the pages; false when it could only hand them over.</summary>
    public bool Printed { get; set; }

    /// <summary>Set by a sink that only handed the job over: looks up where it is now, or null when that can't be read.</summary>
    public Func<CancellationToken, Task<QueueProgress?>>? Check { get; set; }

    /// <summary>Progress for the owner while the sink waits, such as "The printer is offline".</summary>
    public Action<string>? Status { get; init; }
}

/// <summary>An inclusive, 1-based page range from the IPP page-ranges attribute.</summary>
public readonly record struct PageRange(int First, int Last)
{
    public bool Contains(int page) => page >= First && page <= Last;

    /// <summary>True when the 1-based page should be printed under the given ranges (null means all pages).</summary>
    public static bool Includes(IReadOnlyList<PageRange>? ranges, int page) => ranges is null || ranges.Count == 0 || ranges.Any(r => r.Contains(page));

    public static string Describe(IReadOnlyList<PageRange>? ranges) =>
        ranges is null || ranges.Count == 0 ? "all" : string.Join(",", ranges.Select(r => r.First == r.Last ? r.First.ToString() : $"{r.First}-{r.Last}"));
}

public sealed record PrintJobRequest(int JobId, string PrinterName, string JobName, string UserName, string Format, byte[] Document, PrintOptions Options)
{
    public PrintReport Report { get; init; } = new();
}

/// <summary>The last hop: something that turns a document into output (a Windows queue, a PDF folder, a test double).</summary>
public interface IPrintSink
{
    Task PrintAsync(PrintJobRequest job, CancellationToken token);
}

/// <summary>Maps printer names to URL-safe resource paths that survive DNS-SD and iOS re-escaping.</summary>
public static class PrinterRoutes
{
    public const string Prefix = "ipp/print/";

    public static IReadOnlyDictionary<string, SharedPrinter> Build(IEnumerable<SharedPrinter> printers)
    {
        var result = new Dictionary<string, SharedPrinter>(StringComparer.OrdinalIgnoreCase);
        foreach (var printer in printers.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            string slug = Slug(printer.Name);
            if (result.ContainsKey(slug)) slug += "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(printer.Name)).AsSpan(0, 3)).ToLowerInvariant();
            result[slug] = printer;
        }
        return result;
    }

    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name.Normalize(NormalizationForm.FormKD))
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (c is >= 'A' and <= 'Z') sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 48) break;
        }
        string slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "printer" : slug;
    }

    public static string ResourcePath(IReadOnlyDictionary<string, SharedPrinter> routes, SharedPrinter printer) =>
        Prefix + routes.First(r => ReferenceEquals(r.Value, printer) || r.Value.Name == printer.Name).Key;
}
