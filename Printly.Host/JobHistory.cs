using System.Globalization;
using System.Text;

namespace Printly.Host;

/// <summary>
/// A print history kept as CSV (history.csv in the data folder) so it opens in Excel. Stores the time, printer,
/// document name, sender and result: no document contents and no device hardware addresses. Rotates at 5 MB.
/// </summary>
internal sealed class JobHistory(string directory)
{
    private const string Header = "Time,Printer,Document,From,Result";
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly object gate = new();
    private readonly string path = Path.Combine(directory, "history.csv");

    public void Append(JobView job, string printerTitle)
    {
        string line = string.Join(',',
            Csv(job.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            Csv(printerTitle), Csv(job.Name), Csv(job.User),
            Csv(job.State + (job.Message.Length > 0 && !job.State.Contains(job.Message, StringComparison.Ordinal) ? " - " + job.Message : "")));
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".previous", true);
                if (!File.Exists(path)) File.WriteAllText(path, Header + Environment.NewLine, new UTF8Encoding(true));
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public string ReadCsv()
    {
        lock (gate)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : Header + Environment.NewLine; }
            catch (IOException) { return Header + Environment.NewLine; }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            try { File.Delete(path); File.Delete(path + ".previous"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Quotes a field and defuses spreadsheet formulas (a document named "=cmd|..." must stay text).</summary>
    internal static string Csv(string value)
    {
        value = value.Replace("\r", " ").Replace("\n", " ");
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
