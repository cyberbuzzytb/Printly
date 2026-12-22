using System.Globalization;
using System.Text;
using Printly.Core;

namespace Printly.Host;

/// <summary>
/// Keeps inkjet nozzles from drying out: when a printer has printed nothing for a chosen number of days, Printly
/// prints one page with a thin strip of each ink colour. Real prints reset the clock, so a printer in use never gets one.
/// </summary>
public static class InkCare
{
    public static readonly int[] Choices = [0, 7, 14, 30];
    public const string JobName = "Ink care page";

    /// <summary>Pages only print in the daytime, so nobody is woken by the printer.</summary>
    private const int FirstHour = 9, LastHour = 20;

    public static bool IsDue(int days, DateTimeOffset? lastPrinted, DateTimeOffset localNow) =>
        days > 0 && lastPrinted is { } last && localNow.Hour >= FirstHour && localNow.Hour < LastHour && localNow - last >= TimeSpan.FromDays(days);

    /// <summary>A one-page PDF with small cyan, magenta, yellow, red, green, blue and black strips (black only for mono printers).</summary>
    public static byte[] Page(MediaSize paper, bool color, DateTimeOffset now)
    {
        double w = paper.WidthHundredthsMm * 72 / 2540.0, h = paper.HeightHundredthsMm * 72 / 2540.0;
        double margin = Math.Min(36, w / 8), strip = Math.Min(14, h / 24);
        string[] inks = color ? ["0 1 1", "1 0 1", "1 1 0", "1 0 0", "0 1 0", "0 0 1", "0 0 0"] : ["0 0 0"];
        var content = new StringBuilder();
        double y = h - margin - strip;
        foreach (string ink in inks)
        {
            content.Append(CultureInfo.InvariantCulture, $"{ink} rg {margin:0.##} {y:0.##} {w - 2 * margin:0.##} {strip:0.##} re f\n");
            y -= strip * 1.4;
        }
        string date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        content.Append(CultureInfo.InvariantCulture, $"0 0 0 rg BT /F1 9 Tf {margin:0.##} {y:0.##} Td (Printly ink care, {date}) Tj 0 -12 Td (Change or turn this off in Printly settings.) Tj ET\n");

        string[] objects = [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w:0.##} {h:0.##}] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            $"<< /Length {content.Length} >>\nstream\n{content}endstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
