using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Printly.Core;

namespace Printly.Host;

/// <summary>
/// The settings page and API on http://127.0.0.1 only. API calls need the bearer token stored in
/// %ProgramData%\Printly\admin.json; the Host header is checked to block DNS-rebinding pages.
/// </summary>
public sealed class AdminServer(PrintlyController controller, AppPaths paths) : BackgroundService
{
    public static readonly int[] Ports = [8639, 18639, 28639];
    private static readonly byte[] Page = LoadPage();
    private string token = "";
    private int port;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TcpListener? listener = null;
        foreach (int candidate in Ports)
        {
            var attempt = new TcpListener(IPAddress.Loopback, candidate);
            try { attempt.Start(16); listener = attempt; port = candidate; break; }
            catch (SocketException) { attempt.Stop(); }
        }
        if (listener is null) { controller.Log("ADMIN could not bind any settings port"); return; }
        token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        WriteEndpointFile();
        controller.Log($"ADMIN listening http://127.0.0.1:{port}/");
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => ServeAsync(client, stoppingToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
            try { File.Delete(paths.AdminFile); } catch { }
        }
    }

    private void WriteEndpointFile()
    {
        Directory.CreateDirectory(paths.Data);
        string temp = paths.AdminFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new AdminEndpoint(port, token), PrintlyJson.Default.AdminEndpoint));
        File.Move(temp, paths.AdminFile, true);
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stream = client.GetStream();
            try
            {
                var head = await IppHttpServer.ReadHeadAsync(stream, timeout.Token);
                if (head is null) return;
                var (status, type, body) = await RouteAsync(head, stream, timeout.Token);
                await IppHttpServer.WriteResponseAsync(stream, status, type, body, false, timeout.Token, extraHeaders:
                    "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\n" +
                    "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data:\r\n");
            }
            catch (Printly.Core.HttpProtocolException ex)
            {
                try { await IppHttpServer.WriteResponseAsync(stream, ex.Status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message), false, CancellationToken.None); } catch { }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
            catch (Exception ex) { controller.Log("ADMIN-ERROR " + ex.Message); }
        }
    }

    private async Task<(int Status, string Type, byte[] Body)> RouteAsync(HttpRequestHead head, Stream stream, CancellationToken token)
    {
        string host = head.Host.ToLowerInvariant();
        if (host != $"127.0.0.1:{port}" && host != $"localhost:{port}") return Text(403, "Open Printly settings from the tray icon.");
        string path = head.Target.Split('?')[0];

        if (head.Method == "GET" && path == "/") return (200, "text/html; charset=utf-8", Page);
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) return Text(404, "Not found.");

        string auth = head.Headers.GetValueOrDefault("authorization", "");
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(auth[7..].Trim()), Encoding.ASCII.GetBytes(this.token)))
            return Text(401, "The settings link has expired. Open settings again from the Printly tray icon.");

        byte[] body = head.Method == "POST" ? await IppHttpServer.ReadBodyAsync(stream, head, path == "/api/scan-work/done" ? 300L * 1024 * 1024 : 64 * 1024, token) : [];
        if (head.Method == "POST" && !head.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return Text(400, "Expected JSON.");
        try
        {
            switch (head.Method, path)
            {
                case ("GET", "/api/state"):
                    if (head.Headers.GetValueOrDefault("x-printly-client", "") == "tray") controller.Desktop.Seen();
                    return Json(JsonSerializer.SerializeToUtf8Bytes(await controller.GetStateAsync(), PrintlyJson.Default.StateView));
                case ("POST", "/api/sharing"):
                    var sharing = JsonSerializer.Deserialize(body, PrintlyJson.Default.SharingRequest) ?? throw new JsonException();
                    await controller.SetSharingAsync(sharing.Enabled);
                    return (204, "text/plain", []);
                case ("GET", "/api/scan-work"):
                    return await controller.DesktopScans.TakeAsync(TimeSpan.FromSeconds(20), token) is { } work
                        ? Json(JsonSerializer.SerializeToUtf8Bytes(work, PrintlyJson.Default.ScanWork)) : (204, "text/plain", []);
                case ("POST", "/api/scan-work/done"):
                    var scanned = JsonSerializer.Deserialize(body, PrintlyJson.Default.ScanWorkResult) ?? throw new JsonException();
                    return controller.DesktopScans.Complete(scanned) ? (204, "text/plain", []) : Text(404, "Nobody is waiting for that scan.");
                case ("POST", "/api/scan"):
                    var scan = JsonSerializer.Deserialize(body, PrintlyJson.Default.SharingRequest) ?? throw new JsonException();
                    await controller.SetScanningAsync(scan.Enabled);
                    return (204, "text/plain", []);
                case ("POST", "/api/printer"):
                    var update = JsonSerializer.Deserialize(body, PrintlyJson.Default.PrinterUpdate) ?? throw new JsonException();
                    string? problem = await controller.UpdatePrinterAsync(update);
                    return problem is null ? (204, "text/plain", []) : Text(400, problem);
                case ("POST", "/api/test-print"):
                    var test = JsonSerializer.Deserialize(body, PrintlyJson.Default.TestPrintRequest) ?? throw new JsonException();
                    var (started, testProblem) = await controller.PrintTestPageAsync(test.Name);
                    return started is null ? Text(400, testProblem) : Json(JsonSerializer.SerializeToUtf8Bytes(started, PrintlyJson.Default.TestPrintStarted));
                case ("POST", "/api/save-folder"):
                    var folder = JsonSerializer.Deserialize(body, PrintlyJson.Default.SaveFolderUpdate) ?? throw new JsonException();
                    string? folderProblem = await controller.UpdateSaveFolderAsync(folder);
                    return folderProblem is null ? (204, "text/plain", []) : Text(400, folderProblem);
                case ("POST", "/api/handoff/claim"):
                    var claim = JsonSerializer.Deserialize(body, PrintlyJson.Default.HandoffClaim) ?? throw new JsonException();
                    return controller.Desktop.Claim(claim.Id) ? (204, "text/plain", []) : Text(404, "That job was already taken or canceled.");
                case ("GET", _) when path.StartsWith("/api/handoff/", StringComparison.Ordinal):
                {
                    string[] parts = path["/api/handoff/".Length..].Split('/');
                    if (controller.Desktop.Find(parts[0]) is not { } handoff) return Text(404, "No such job.");
                    handoff.Touch();
                    if (parts.Length == 2 && parts[1] == "state") return Json(JsonSerializer.SerializeToUtf8Bytes(new HandoffState(handoff.Canceled), PrintlyJson.Default.HandoffState));
                    var r = handoff.Request;
                    return Json(JsonSerializer.SerializeToUtf8Bytes(new HandoffJob(r.JobId, r.PrinterName, r.JobName, r.UserName, r.Format, r.Options, r.Document), PrintlyJson.Default.HandoffJob));
                }
                case ("POST", _) when path.StartsWith("/api/handoff/", StringComparison.Ordinal):
                {
                    string[] parts = path["/api/handoff/".Length..].Split('/');
                    if (parts.Length != 2) return Text(404, "Not found.");
                    bool ok = parts[1] switch
                    {
                        "status" => controller.Desktop.Status(parts[0], (JsonSerializer.Deserialize(body, PrintlyJson.Default.HandoffStatus) ?? throw new JsonException()).Message),
                        "done" => controller.Desktop.Complete(parts[0], JsonSerializer.Deserialize(body, PrintlyJson.Default.HandoffResult) ?? throw new JsonException()),
                        _ => false,
                    };
                    return ok ? (204, "text/plain", []) : Text(404, "No such job.");
                }
                case ("POST", "/api/flip"):
                    var flip = JsonSerializer.Deserialize(body, PrintlyJson.Default.FlipRequest) ?? throw new JsonException();
                    return controller.AnswerFlip(flip) ? (204, "text/plain", []) : Text(404, "That job is no longer waiting.");
                case ("POST", "/api/refresh"):
                    controller.RequestRefresh();
                    return (204, "text/plain", []);
                case ("GET", "/api/history.csv"):
                    return (200, "text/csv; charset=utf-8", Encoding.UTF8.GetBytes(controller.HistoryCsv()));
                case ("POST", "/api/history/clear"):
                    controller.ClearHistory();
                    return (204, "text/plain", []);
                case ("GET", "/api/diagnostics"):
                    return Text(200, await controller.DiagnosticsAsync());
                case ("GET", "/api/log"):
                    return Text(200, TailLog(300));
                default:
                    return Text(404, "Unknown API.");
            }
        }
        catch (JsonException) { return Text(400, "Malformed JSON."); }
    }

    private string TailLog(int lines)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(paths.Data, "protocol.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, stream.Length - 256 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var all = reader.ReadToEnd().Split('\n');
            return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
        }
        catch (IOException) { return "(no log yet)"; }
    }

    private static (int, string, byte[]) Text(int status, string text) => (status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
    private static (int, string, byte[]) Json(byte[] body) => (200, "application/json; charset=utf-8", body);

    private static byte[] LoadPage()
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("settings.html");
        if (resource is null) return "Printly settings page is missing from this build."u8.ToArray();
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        return memory.ToArray();
    }
}
