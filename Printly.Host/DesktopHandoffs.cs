using System.Collections.Concurrent;
using System.Security.Cryptography;
using Printly.Core;

namespace Printly.Host;

/// <summary>A job waiting for (or being printed by) the desktop helper.</summary>
public sealed class Handoff(string id, PrintJobRequest request)
{
    public string Id { get; } = id;
    public PrintJobRequest Request { get; } = request;
    internal TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<HandoffResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool Canceled;
    private long lastContact = Environment.TickCount64;
    /// <summary>The helper checks in every couple of seconds while it prints; silence means it crashed or was closed.</summary>
    public void Touch() => Interlocked.Exchange(ref lastContact, Environment.TickCount64);
    internal TimeSpan Silence => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref lastContact));
}

/// <summary>
/// Windows hides printer-driver windows from services, so a driver's own two-sided guide (its flip picture and
/// Continue button) never shows when the service prints. Such jobs are handed to the tray helper, which runs on
/// the signed-in desktop and prints them there with the same code. When nobody is signed in, the caller falls back.
/// </summary>
public sealed class DesktopHandoffs(Action<string> log)
{
    private static readonly TimeSpan Presence = TimeSpan.FromSeconds(20);
    private readonly ConcurrentDictionary<string, Handoff> items = new(StringComparer.Ordinal);
    private long lastSeen;

    /// <summary>How long the helper may stay silent while printing before the job is failed.</summary>
    public TimeSpan HelperSilence { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a handoff waits for the helper to pick it up before Printly's own flip flow is used.</summary>
    public TimeSpan ClaimTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Called whenever the tray helper checks in.</summary>
    public void Seen() => Interlocked.Exchange(ref lastSeen, Environment.TickCount64);

    public bool Available => Environment.TickCount64 - Interlocked.Read(ref lastSeen) < Presence.TotalMilliseconds && Interlocked.Read(ref lastSeen) != 0;

    /// <summary>Jobs no helper has taken yet.</summary>
    public IReadOnlyList<string> Waiting => items.Values.Where(h => !h.Claimed.Task.IsCompleted && !h.Canceled).Select(h => h.Id).ToList();

    public async Task<bool> PrintAsync(PrintJobRequest request, CancellationToken token)
    {
        if (!Available) return false;
        var handoff = new Handoff(NewId(), request);
        items[handoff.Id] = handoff;
        try
        {
            request.Report.Status?.Invoke("Starting on this PC's desktop");
            var claimed = await Task.WhenAny(handoff.Claimed.Task, Task.Delay(ClaimTimeout, token));
            token.ThrowIfCancellationRequested();
            if (claimed != handoff.Claimed.Task)
            {
                handoff.Canceled = true;
                log($"DESKTOP job={request.JobId} not picked up by the tray; using Printly's flip prompt");
                return false;
            }
            log($"DESKTOP job={request.JobId} printing from the signed-in desktop, perSheet={request.Options.PagesPerSheet}");
            request.Report.Status?.Invoke("Printing. When the fronts are done, the printer's own window on the PC shows how to flip the pages.");
            HandoffResult result;
            handoff.Touch();
            try
            {
                while (true)
                {
                    try { result = await handoff.Done.Task.WaitAsync(TimeSpan.FromSeconds(5), token); break; }
                    catch (TimeoutException) when (handoff.Silence < HelperSilence) { }
                    catch (TimeoutException) { throw new InvalidOperationException("The Printly helper on the desktop stopped before the job finished. Check the printer's queue in Windows."); }
                }
            }
            catch (OperationCanceledException)
            {
                handoff.Canceled = true; // the helper sees this and deletes its Windows job
                try { await handoff.Done.Task.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
                throw;
            }
            if (!result.Ok) throw new InvalidOperationException(result.Message ?? "Printing from the desktop failed.");
            request.Report.Printed = result.Printed;
            return true;
        }
        finally { items.TryRemove(handoff.Id, out _); }
    }

    public Handoff? Find(string id) => items.TryGetValue(id, out var h) ? h : null;

    public bool Claim(string id)
    {
        if (Find(id) is not { Canceled: false } h) return false;
        return h.Claimed.TrySetResult();
    }

    public bool Status(string id, string message)
    {
        if (Find(id) is not { } h || message.Length is 0 or > 300) return false;
        h.Touch();
        h.Request.Report.Status?.Invoke(message);
        return true;
    }

    public bool Complete(string id, HandoffResult result) => Find(id) is { } h && h.Done.TrySetResult(result);

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

public sealed record HandoffResult(bool Ok, bool Printed, string? Message);
public sealed record HandoffStatus(string Message);
public sealed record HandoffClaim(string Id);
public sealed record HandoffState(bool Canceled);

/// <summary>What the desktop helper needs to print a job exactly as the service would have.</summary>
public sealed record HandoffJob(int JobId, string Printer, string JobName, string User, string Format, PrintOptions Options, byte[] Document);
