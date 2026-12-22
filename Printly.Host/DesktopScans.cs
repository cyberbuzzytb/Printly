using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Printly.Core;

namespace Printly.Host;

/// <summary>One thing for the scan helper to do: list the scanners (no scanner id) or scan a page.</summary>
public sealed record ScanWork(string Id, string? ScannerId, bool Color, int Dpi);

public sealed record ScanWorkResult(string Id, string? Error, IReadOnlyList<ScannerInfo>? Scanners, byte[]? Jpeg, int Dpi);

/// <summary>
/// Windows only lets signed-in users and administrators use scanners, not a low-privilege service. So the service
/// queues scan work here, the tray starts a helper on the signed-in desktop, and the helper asks for the work.
/// </summary>
public sealed class DesktopScans(Func<bool> trayPresent) : IScannerBackend
{
    private sealed class Item(ScanWork work)
    {
        public ScanWork Work { get; } = work;
        public TaskCompletionSource Taken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ScanWorkResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, Item> items = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim arrived = new(0);

    /// <summary>How long a helper has to pick work up; the tray notices new work within about five seconds.</summary>
    public TimeSpan TakeTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan WorkTimeout { get; set; } = TimeSpan.FromMinutes(4.5);

    /// <summary>True when work is waiting and no helper is running, so the tray should start one.</summary>
    public bool Waiting => items.Values.Any(i => !i.Taken.Task.IsCompleted);

    public async Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token) =>
        (await DoAsync(new ScanWork(NewId(), null, false, 0), token)).Scanners ?? [];

    public async Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token)
    {
        var result = await DoAsync(new ScanWork(NewId(), options.ScannerId, options.Color, options.Dpi), token);
        return result.Jpeg is { Length: > 0 } jpeg ? new ScanImage(jpeg, result.Dpi) : throw new ScanException("The scanner sent an empty page. Try again.");
    }

    private async Task<ScanWorkResult> DoAsync(ScanWork work, CancellationToken token)
    {
        if (!trayPresent()) throw new ScanException("To scan, someone must be signed in to the PC with the Printly icon showing near the clock.");
        var item = new Item(work);
        items[work.Id] = item;
        arrived.Release();
        try
        {
            try { await item.Taken.Task.WaitAsync(TakeTimeout, token); }
            catch (TimeoutException) { throw new ScanException("Printly on the PC did not start the scan. Restart the Printly tray icon, then try again."); }
            ScanWorkResult result;
            try { result = await item.Done.Task.WaitAsync(WorkTimeout, token); }
            catch (TimeoutException) { throw new ScanException("The scanner took too long to answer. Check it, then try again."); }
            return result.Error is null ? result : throw new ScanException(result.Error);
        }
        finally { items.TryRemove(work.Id, out _); }
    }

    /// <summary>Gives the helper its next work, waiting a while for some to arrive.</summary>
    public async Task<ScanWork?> TakeAsync(TimeSpan wait, CancellationToken token)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            foreach (var item in items.Values) if (item.Taken.TrySetResult()) return item.Work;
            var left = until - DateTime.UtcNow;
            // The count can include work that was already taken or given up, so always look again after a signal.
            if (left <= TimeSpan.Zero || !await arrived.WaitAsync(left, token)) return null;
        }
    }

    public bool Complete(ScanWorkResult result) => items.TryGetValue(result.Id, out var item) && item.Done.TrySetResult(result);

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

/// <summary>
/// The helper the tray starts on the signed-in desktop. It stays for a couple of minutes after the last scan, so the
/// next page starts at once, then exits.
/// </summary>
public static class ScanHelper
{
    public static async Task RunAsync(string adminFile, IScannerBackend scanner, TimeSpan idle, CancellationToken token = default)
    {
        AdminEndpoint endpoint;
        try { endpoint = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(adminFile, token), PrintlyJson.Default.AdminEndpoint) ?? throw new JsonException(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; }
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{endpoint.Port}/"), Timeout = TimeSpan.FromMinutes(1) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);

        var last = DateTime.UtcNow;
        while (DateTime.UtcNow - last < idle)
        {
            ScanWork? work;
            try
            {
                using var reply = await http.GetAsync("api/scan-work", token);
                if (!reply.IsSuccessStatusCode) return;
                if (reply.StatusCode == HttpStatusCode.NoContent) continue;
                work = JsonSerializer.Deserialize(await reply.Content.ReadAsByteArrayAsync(token), PrintlyJson.Default.ScanWork);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return; } // the service stopped
            if (work is null) return;
            ScanWorkResult result;
            try
            {
                if (work.ScannerId is null) result = new(work.Id, null, await scanner.ListAsync(token), null, 0);
                else
                {
                    var image = await scanner.ScanAsync(new ScanOptions(work.ScannerId, work.Color, work.Dpi), token);
                    result = new(work.Id, null, null, image.Jpeg, image.Dpi);
                }
            }
            catch (ScanException ex) { result = new(work.Id, ex.Message, null, null, 0); }
            catch (Exception ex) when (ex is not OperationCanceledException) { result = new(work.Id, "The scan failed: " + ex.Message, null, null, 0); }
            try
            {
                using var content = new StringContent(JsonSerializer.Serialize(result, PrintlyJson.Default.ScanWorkResult), Encoding.UTF8, "application/json");
                using var _ = await http.PostAsync("api/scan-work/done", content, token);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return; }
            last = DateTime.UtcNow;
        }
    }
}
