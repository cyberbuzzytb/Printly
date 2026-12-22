namespace Printly.Core;

/// <summary>Where a job is in the operating system's print queue.</summary>
/// <param name="Problem">What stops it, in words for the owner; null while all is well.</param>
/// <param name="Waiting">It has not started printing, which is only a problem when it lasts.</param>
public sealed record QueueProgress(bool Printed = false, bool Removed = false, string? Problem = null, bool Waiting = false);

/// <summary>
/// Keeps an eye on a job after the operating system has accepted it. "Sent to the printer" is not "printed": a printer
/// can be off, unplugged or stuck, and the job then sits in the queue without anybody being told.
/// </summary>
public sealed class JobFollower
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Printers report short-lived errors between pages, so a problem has to last this long.</summary>
    public TimeSpan ProblemAfter { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan WaitingAfter { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Reports each new state until the job has printed, was removed, or can no longer be read.</summary>
    public async Task FollowAsync(Func<CancellationToken, Task<QueueProgress?>> check, Action<string> report, CancellationToken token)
    {
        var start = DateTime.UtcNow;
        DateTime? troubleSince = null;
        string last = "Sent to the printer";
        void Say(string text) { if (text != last) { last = text; report(text); } }
        while (DateTime.UtcNow - start < GiveUpAfter)
        {
            if (await check(token) is not { } now) return;
            if (now.Printed) { Say("Printed"); return; }
            if (now.Removed) { Say("Removed from the print queue"); return; }
            if (now.Problem is null && !now.Waiting) { troubleSince = null; Say("Sent to the printer"); }
            else
            {
                troubleSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - troubleSince >= (now.Problem is null ? WaitingAfter : ProblemAfter))
                    Say("Not printed yet: " + (now.Problem ?? "it is still waiting in the print queue"));
            }
            await Task.Delay(Interval, token);
        }
    }
}
