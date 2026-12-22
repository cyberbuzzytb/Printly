using System.Text;
using Printly.Core.Raster;

namespace Printly.Core;

/// <summary>
/// The "Save as PDF" printer: writes each job into a folder instead of printing it. PDF, JPEG and PNG are saved
/// as sent; Apple Raster is converted to PDF. Point the folder at OneDrive, Dropbox or Google Drive to sync it.
/// </summary>
public sealed class FolderPrintSink(Func<string> folder, Action<string>? log = null, Func<DateTime>? clock = null) : IPrintSink
{
    public async Task PrintAsync(PrintJobRequest job, CancellationToken token)
    {
        string directory = folder();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("The save folder is not set.");
        Directory.CreateDirectory(directory);

        string extension = job.Format switch
        {
            "application/pdf" or "image/urf" or "image/pwg-raster" => ".pdf",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            _ => throw new NotSupportedException($"Cannot save {job.Format} documents."),
        };
        string target = UniquePath(directory, FileName(job.JobName, clock?.Invoke() ?? DateTime.Now), extension);
        string partial = target + ".partial";
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                if (RasterDecoder.IsRasterFormat(job.Format)) await Task.Run(() => UrfToPdf.Convert(job.Document, output, new RasterLimits(), token), token);
                else await output.WriteAsync(job.Document, token);
            }
            File.Move(partial, target);
        }
        catch
        {
            try { File.Delete(partial); } catch { }
            throw;
        }
        log?.Invoke($"SAVED job={job.JobId} file={Path.GetFileName(target)}");
    }

    /// <summary>"2026-12-21 14.05.09 Boarding pass", safe on Windows, macOS and Linux file systems.</summary>
    public static string FileName(string jobName, DateTime time)
    {
        string name = jobName.Trim();
        int slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..]; // "C:\\Docs\\a.pdf" or "/tmp/a.pdf" → "a.pdf"
        foreach (string ext in new[] { ".pdf", ".jpg", ".jpeg", ".png", ".heic" })
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { name = name[..^ext.Length]; break; }
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*') sb.Append('_');
            else sb.Append(c);
            if (sb.Length >= 80) break;
        }
        string clean = sb.ToString().Trim().TrimEnd('.', ' ');
        if (clean.Length == 0 || clean.Equals("Print job", StringComparison.OrdinalIgnoreCase)) clean = "Printed";
        return time.ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture) + " " + clean;
    }

    private static string UniquePath(string directory, string stem, string extension)
    {
        string path = Path.Combine(directory, stem + extension);
        for (int i = 2; File.Exists(path) || File.Exists(path + ".partial"); i++)
            path = Path.Combine(directory, $"{stem} ({i}){extension}");
        return path;
    }
}
