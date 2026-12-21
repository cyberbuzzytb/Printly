using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Printly.Core;
using Printly.Host;

namespace Printly.Service;

/// <summary>
/// PrintlyService.exe --print-handoff ID, started by the tray helper on the signed-in desktop. Prints one job that
/// the service handed over, so that the printer driver's own windows (such as HP's two-sided flip guide) appear on
/// screen. Uses the same GDI printing code as the service.
/// </summary>
internal static class DesktopPrintMode
{
    public static async Task<int> RunAsync(string id)
    {
        if (id.Length is 0 or > 64 || !id.All(char.IsAsciiLetterOrDigit)) return 2;
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly");
        AdminEndpoint endpoint;
        try { endpoint = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(data, "admin.json")), PrintlyJson.Default.AdminEndpoint) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return 3; }

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{endpoint.Port}/"), Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);

        async Task Post<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        {
            try { using var _ = await http.PostAsync(path, new StringContent(JsonSerializer.Serialize(value, type), Encoding.UTF8, "application/json")); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        }

        // Another signed-in user's helper may have taken it first; then there is nothing to do.
        try
        {
            using var claimed = await http.PostAsync("api/handoff/claim", new StringContent(JsonSerializer.Serialize(new HandoffClaim(id), PrintlyJson.Default.HandoffClaim), Encoding.UTF8, "application/json"));
            if (!claimed.IsSuccessStatusCode) return 5;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return 4; }

        HandoffJob job;
        try { job = JsonSerializer.Deserialize(await http.GetByteArrayAsync($"api/handoff/{id}"), PrintlyJson.Default.HandoffJob) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return 4; }

        using var cancel = new CancellationTokenSource();
        // The phone or the settings page can cancel the job while it prints; the service flags it and this deletes it.
        var watch = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2000, cancel.Token);
                    var state = JsonSerializer.Deserialize(await http.GetByteArrayAsync($"api/handoff/{id}/state", cancel.Token), PrintlyJson.Default.HandoffState);
                    if (state?.Canceled == true) { cancel.Cancel(); break; }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (ex is HttpRequestException or JsonException) { cancel.Cancel(); break; } // service gone
            }
        });

        var request = new PrintJobRequest(job.JobId, job.Printer, job.JobName, job.User, job.Format, job.Document, job.Options)
        {
            Report = new()
            {
                WaitUntilPrinted = true,
                Status = message => _ = Post($"api/handoff/{id}/status", new HandoffStatus(message), PrintlyJson.Default.HandoffStatus),
            },
        };
        var printers = WindowsPrinters.Enumerate();
        var sink = new GdiPrintSink(name => printers.FirstOrDefault(p => p.Name == name), Path.GetTempPath(), _ => { });
        HandoffResult result;
        try
        {
            await sink.PrintAsync(request, cancel.Token);
            result = new HandoffResult(true, request.Report.Printed, null);
        }
        catch (OperationCanceledException) { result = new HandoffResult(false, false, "Canceled"); }
        catch (Exception ex) { result = new HandoffResult(false, false, ex.Message); }
        cancel.Cancel();
        await Post($"api/handoff/{id}/done", result, PrintlyJson.Default.HandoffResult);
        return result.Ok ? 0 : 1;
    }
}
