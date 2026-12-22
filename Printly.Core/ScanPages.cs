using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Printly.Core;

/// <summary>The scan page phones open at /scan, and the few requests it makes.</summary>
internal static class ScanPages
{
    private static readonly Lazy<byte[]> Page = new(() =>
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("scan.html") ?? throw new InvalidOperationException("scan.html is missing from this build.");
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        return memory.ToArray();
    });

    public static bool Handles(string path) => path == "/scan" || path.StartsWith("/scan/", StringComparison.Ordinal) || path.StartsWith("/scan?", StringComparison.Ordinal);

    public sealed record Reply(int Status, string Type, byte[] Body, string Extra = "");

    public static async Task<Reply> HandleAsync(ScanDesk? desk, HttpRequestHead head, string target, string hostName, Action<string> log, CancellationToken token)
    {
        if (desk is not { Enabled: true }) return Text(404, "Scanning is turned off. Turn it on in Printly's settings on the PC.");
        // Refuse names that aren't this PC, so a web site can't point its own name here and read scans.
        if (!IsThisPc(head.Host, hostName)) return Text(403, "Open this page with the address shown in Printly's settings.");
        var uri = new Uri("http://printly" + target);
        var query = Query(uri.Query);
        string path = uri.AbsolutePath.TrimEnd('/');
        bool read = head.Method is "GET" or "HEAD";
        // Other web sites can't set this header without permission, so they can't start scans.
        if (!read && !(head.Method == "POST" && head.Headers.GetValueOrDefault("x-printly", "") == "scan")) return Text(403, "Use the scan page to do that.");
        try
        {
            if (read && path == "/scan") return new(200, "text/html; charset=utf-8", Page.Value);
            if (read && path == "/scan/scanners") return new(200, "application/json; charset=utf-8", ScannersJson(await desk.ScannersAsync(token)));
            if (read && path.StartsWith("/scan/page/", StringComparison.Ordinal))
            {
                string id = path["/scan/page/".Length..].Replace(".jpg", "", StringComparison.Ordinal);
                return desk.Page(id) is { } jpeg ? new(200, "image/jpeg", jpeg, "Content-Disposition: inline; filename=\"Scan.jpg\"\r\n") : Text(404, "This scan has expired. Scan it again.");
            }
            if (read && path == "/scan/Scan.pdf")
                return desk.Pdf(query.GetValueOrDefault("pages", "").Split(',', StringSplitOptions.RemoveEmptyEntries)) is { } pdf
                    ? new(200, "application/pdf", pdf, "Content-Disposition: inline; filename=\"Scan.pdf\"\r\n") : Text(404, "Some of these pages have expired. Scan them again.");
            if (!read && path == "/scan/start")
            {
                var options = new ScanOptions(query.GetValueOrDefault("scanner", ""), query.GetValueOrDefault("color") != "0", int.TryParse(query.GetValueOrDefault("dpi"), out int dpi) ? dpi : 0);
                string id = await desk.ScanAsync(options, token);
                log($"SCAN done color={options.Color} asked-dpi={options.Dpi}");
                return Text(200, id);
            }
            if (!read && path.StartsWith("/scan/forget/", StringComparison.Ordinal)) { desk.Forget(path["/scan/forget/".Length..]); return Text(200, "ok"); }
            return Text(404, "Not found.");
        }
        catch (ScanException ex) { log("SCAN-ERROR " + ex.Message); return Text(409, ex.Message); }
    }

    internal static bool IsThisPc(string hostHeader, string hostName)
    {
        if (!Uri.TryCreate("http://" + hostHeader, UriKind.Absolute, out var uri)) return false;
        string host = uri.IdnHost.TrimEnd('.');
        string bare = hostName.Replace(".local", "", StringComparison.OrdinalIgnoreCase);
        return IPAddress.TryParse(host.Trim('[', ']'), out _) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals(hostName, StringComparison.OrdinalIgnoreCase) || host.Equals(bare, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> Query(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            if (equals > 0) result[Uri.UnescapeDataString(part[..equals])] = Uri.UnescapeDataString(part[(equals + 1)..].Replace('+', ' '));
        }
        return result;
    }

    private static byte[] ScannersJson(IReadOnlyList<ScannerInfo> scanners)
    {
        using var memory = new MemoryStream();
        using (var json = new Utf8JsonWriter(memory))
        {
            json.WriteStartArray();
            foreach (var s in scanners) { json.WriteStartObject(); json.WriteString("id", s.Id); json.WriteString("name", s.Name); json.WriteEndObject(); }
            json.WriteEndArray();
        }
        return memory.ToArray();
    }

    private static Reply Text(int status, string text) => new(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
}
