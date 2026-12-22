using System.Globalization;
using System.Text;

namespace Printly.Core;

/// <summary>
/// The document behind "Print a test page": numbered pages that make the usual printer problems easy to name
/// (cut-off edges, wrong size, wrong order, upside-down backs, missing colors).
/// </summary>
public static class TestPage
{
    /// <summary>Two full sheets when printing on both sides, so page order shows; otherwise one sheet.</summary>
    public static int PagesFor(PrintOptions options) => Math.Max(1, options.PagesPerSheet) * (options.Sides == "one-sided" ? 1 : 4);

    public static byte[] Build(MediaSize paper, int pages, string printer, string settings)
    {
        double width = paper.WidthHundredthsMm * 72 / 2540.0, height = paper.HeightHundredthsMm * 72 / 2540.0;
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(Encoding.ASCII.GetBytes(s));
        void Begin() { offsets.Add(pdf.Position); Text($"{offsets.Count} 0 obj\n"); }
        Text("%PDF-1.4\n");
        Begin(); Text("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        // Page n (from 0) uses objects 2n+4 (page) and 2n+5 (content); object 3 is the font.
        Begin(); Text($"<< /Type /Pages /Count {pages} /Kids [{string.Join(' ', Enumerable.Range(0, pages).Select(n => $"{2 * n + 4} 0 R"))}] >>\nendobj\n");
        Begin(); Text("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        for (int n = 0; n < pages; n++)
        {
            string content = Page(width, height, n + 1, pages, printer, settings);
            Begin(); Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(width)} {N(height)}] /Resources << /Font << /F1 3 0 R >> >> /Contents {2 * n + 5} 0 R >>\nendobj\n");
            Begin(); Text($"<< /Length {content.Length} >>\nstream\n{content}\nendstream\nendobj\n");
        }
        long xref = pdf.Position;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Text(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Text($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    private static string Page(double width, double height, int number, int count, string printer, string settings)
    {
        const double mm = 72 / 25.4;
        double edge = Math.Min(10 * mm, width * 0.1), left = edge + 5 * mm * Math.Min(1, width / 400), room = width - 2 * left;
        // Laid out for a column 400 points wide and shrunk to fit narrow paper and very short pages.
        double scale = Math.Min(1, Math.Min(room / 400, (height - 2 * edge) / 420));
        double y = height - edge - 40 * scale;
        var c = new StringBuilder();
        void Write(double size, string text, double drop)
        {
            c.Append($"BT /F1 {N(size * scale)} Tf {N(left)} {N(y)} Td ({Escape(text, (int)(room / (size * scale * 0.5)))}) Tj ET\n");
            y -= drop * scale;
        }

        c.Append($"0 g 0 G 1 w {N(edge)} {N(edge)} {N(width - 2 * edge)} {N(height - 2 * edge)} re S\n");
        Write(30, $"Page {number} of {count}", 24);
        Write(12, "Printly test page. This is the top of the page.", 16);
        Write(10, "The frame should be complete on all four sides.", 34);

        double bar = 400 * scale / 7, tall = 42 * scale;
        string[] colors = ["0 1 1", "1 0 1", "1 1 0", "1 0 0", "0 0.6 0", "0 0 1", "0 0 0"];
        for (int i = 0; i < colors.Length; i++) c.Append($"{colors[i]} rg {N(left + i * bar)} {N(y - tall + 20 * scale)} {N(bar)} {N(tall)} re f\n");
        y -= 40 * scale;
        c.Append("0 g\n");
        Write(9, "Cyan, magenta, yellow, red, green, blue, black", 30);
        for (int i = 0; i < 7; i++) c.Append($"{N(0.9 - i * 0.15)} g {N(left + i * bar)} {N(y - 6 * scale)} {N(bar)} {N(22 * scale)} re f\n");
        y -= 20 * scale;
        c.Append("0 g\n");
        Write(9, "Light gray to black in seven even steps", 34);

        int cm = Math.Clamp((int)(room / (10 * mm)), 1, 10);
        c.Append($"{N(left)} {N(y)} m {N(left + cm * 10 * mm)} {N(y)} l S\n");
        for (int i = 0; i <= cm; i++) c.Append($"{N(left + i * 10 * mm)} {N(y)} m {N(left + i * 10 * mm)} {N(y + 6 * scale)} l S\n");
        y -= 13 * scale;
        Write(9, $"This line is {cm} cm long when pages per sheet is 1", 30);
        foreach (int size in new[] { 6, 8, 11 }) Write(size, $"Small text should be sharp and easy to read. Size {size}.", size + 6);
        y -= 12 * scale;
        Write(9, "Printer: " + printer, 13);
        Write(9, "Settings: " + settings, 13);
        return c.ToString().TrimEnd('\n');
    }

    private static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The built-in font covers ASCII only here; anything else would break the page or its length.</summary>
    private static string Escape(string text, int longest)
    {
        var sb = new StringBuilder();
        foreach (char ch in text.Length > longest ? text[..longest] : text)
        {
            char safe = ch switch { '×' => 'x', '·' => '-', < ' ' or > '~' => '?', _ => ch };
            if (safe is '(' or ')' or '\\') sb.Append('\\');
            sb.Append(safe);
        }
        return sb.ToString();
    }
}
