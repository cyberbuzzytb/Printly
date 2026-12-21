using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Printly.Core;

public enum FlipDecision { Continue, Cancel, TimedOut }

/// <summary>A two-sided-by-hand job waiting for someone to flip the printed stack.</summary>
public sealed record PendingFlip(string Code, int JobId, string Printer, string JobName, DateTimeOffset Since, DateTimeOffset Expires);

/// <summary>
/// Jobs waiting between the front and back pass of manual two-sided printing. Each wait gets an unguessable
/// code, which is the only thing needed to continue it (from the PC, the settings page, or the phone's browser).
/// </summary>
public sealed class FlipBoard
{
    /// <summary>How long a job waits for Continue before skipping the back sides. By default it waits until someone answers.</summary>
    public TimeSpan Timeout { get; set; } = System.Threading.Timeout.InfiniteTimeSpan;
    private readonly ConcurrentDictionary<string, (PendingFlip Info, TaskCompletionSource<FlipDecision> Decision)> pending = new(StringComparer.Ordinal);

    public event Action? Changed;

    public IReadOnlyList<PendingFlip> Pending => pending.Values.Select(p => p.Info).OrderBy(p => p.Since).ToList();

    public PendingFlip? Find(string code) => pending.TryGetValue(code, out var p) ? p.Info : null;

    public async Task<FlipDecision> WaitAsync(PendingFlip flip, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<FlipDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[flip.Code] = (flip, tcs);
        Changed?.Invoke();
        try
        {
            var delay = flip.Expires == DateTimeOffset.MaxValue ? System.Threading.Timeout.InfiniteTimeSpan : flip.Expires - DateTimeOffset.Now;
            if (delay != System.Threading.Timeout.InfiniteTimeSpan && delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(delay, token));
            token.ThrowIfCancellationRequested();
            return finished == tcs.Task ? tcs.Task.Result : FlipDecision.TimedOut;
        }
        finally
        {
            pending.TryRemove(flip.Code, out _);
            Changed?.Invoke();
        }
    }

    public PendingFlip Open(int jobId, string printer, string jobName)
    {
        var now = DateTimeOffset.Now;
        return new PendingFlip(NewCode(), jobId, printer, jobName, now, Timeout == System.Threading.Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : now + Timeout);
    }

    /// <summary>Answers a waiting job. Returns false when the code is unknown or already answered.</summary>
    public bool Answer(string code, bool proceed) =>
        code.Length > 0 && pending.TryGetValue(code, out var p) && p.Decision.TrySetResult(proceed ? FlipDecision.Continue : FlipDecision.Cancel);

    public bool AnswerJob(int jobId, bool proceed) =>
        pending.Values.FirstOrDefault(p => p.Info.JobId == jobId) is { Info: not null } p && p.Decision.TrySetResult(proceed ? FlipDecision.Continue : FlipDecision.Cancel);

    /// <summary>About 128 random bits, URL safe and easy to read aloud: lowercase letters and digits only.</summary>
    internal static string NewCode()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        Span<byte> bytes = stackalloc byte[26];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }
}
