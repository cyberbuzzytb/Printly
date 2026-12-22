using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Printly.Core;

public static class JobState
{
    public const int Pending = 3, PendingHeld = 4, Processing = 5, ProcessingStopped = 6, Canceled = 7, Aborted = 8, Completed = 9;
    public static bool IsTerminal(int state) => state is Canceled or Aborted or Completed;
}

/// <summary>A job as tracked by Printly. Mutable fields are guarded by the job's own lock.</summary>
public sealed class PrintJob
{
    private readonly object gate = new();
    private readonly CancellationTokenSource cancel = new();

    public required int Id { get; init; }
    public required string PrinterName { get; init; }
    public required string Name { get; init; }
    public required string UserName { get; init; }
    public required PrintOptions Options { get; set; }
    public required long CreatedAt { get; init; }
    public string Format { get; private set; } = "application/octet-stream";
    public int State { get; private set; } = JobState.Pending;
    public string Reason { get; private set; } = "none";
    public string Message { get; private set; } = "";
    public long? ProcessingAt { get; private set; }
    public long? CompletedAt { get; private set; }
    /// <summary>True while a Create-Job is waiting for its Send-Document.</summary>
    public bool AwaitingDocument { get; private set; }
    /// <summary>The number of copies is settled, whatever kind of document arrives later.</summary>
    internal bool CopiesDecided { get; set; }
    internal Func<CancellationToken, Task<QueueProgress?>>? Check { get; set; }
    internal byte[]? Document { get; private set; }
    internal CancellationToken CancellationToken => cancel.Token;

    internal static PrintJob Incoming(PrintJob job) { job.AwaitingDocument = true; job.Reason = "job-incoming"; return job; }

    internal bool TryAttachDocument(string format, byte[] document, bool oneCopy = false)
    {
        lock (gate)
        {
            if (!AwaitingDocument || State != JobState.Pending) return false;
            AwaitingDocument = false; Reason = "none"; Format = format; Document = document;
            if (oneCopy) Options = Options with { Copies = 1 };
            return true;
        }
    }
    internal bool TryExpireIncoming(long now)
    {
        lock (gate)
        {
            if (!AwaitingDocument || State != JobState.Pending) return false;
            State = JobState.Aborted; Reason = "aborted-by-system"; Message = "No document was received for this job."; CompletedAt = now; AwaitingDocument = false;
            return true;
        }
    }

    /// <summary>Updates the human-readable progress text while the job is still running.</summary>
    internal void Progress(string message) { lock (gate) { if (!JobState.IsTerminal(State)) Message = message; } }

    internal void SetDocument(string format, byte[] document) { lock (gate) { Format = format; Document = document; } }

    internal bool TryStart(long now)
    {
        lock (gate)
        {
            if (State != JobState.Pending || cancel.IsCancellationRequested) return false;
            State = JobState.Processing; Reason = "job-printing"; ProcessingAt = now;
            return true;
        }
    }

    internal void Finish(int state, string reason, string message, long now)
    {
        lock (gate)
        {
            if (JobState.IsTerminal(State)) return;
            State = state; Reason = reason; Message = message; CompletedAt = now; Document = null; AwaitingDocument = false;
        }
    }

    /// <summary>Requests cancellation. Returns false when the job has already finished.</summary>
    internal bool TryCancel(long now)
    {
        lock (gate)
        {
            if (JobState.IsTerminal(State)) return false;
            cancel.Cancel();
            if (State != JobState.Processing) { State = JobState.Canceled; Reason = "job-canceled-by-user"; CompletedAt = now; Document = null; AwaitingDocument = false; }
            return true;
        }
    }
}

public sealed record JobEvent(PrintJob Job, string Summary);

/// <summary>Owns job ids, retention and one serial worker per printer so jobs never interleave on a queue.</summary>
public sealed class JobManager : IAsyncDisposable
{
    private const int RetainedTerminalJobs = 200;
    public static readonly TimeSpan IncomingTimeout = TimeSpan.FromSeconds(120);
    private readonly ConcurrentDictionary<int, PrintJob> jobs = new();
    private readonly ConcurrentDictionary<string, Channel<PrintJob>> queues = new(StringComparer.Ordinal);
    private readonly List<Task> workers = [];
    private readonly object workerGate = new();
    private readonly IPrintSink sink;
    private readonly Func<long> clock;
    private readonly CancellationTokenSource shutdown = new();
    private int nextId;

    public event Action<JobEvent>? Changed;

    /// <summary>Manual two-sided jobs waiting for the stack to be flipped.</summary>
    public FlipBoard Flips { get; } = new();

    /// <summary>Builds the LAN address of the "Continue" page for a waiting job; set by the server once it knows its port.</summary>
    /// <summary>
    /// Prints a job from the signed-in user's desktop (Windows tray helper). Returns false when no desktop took the job.
    /// </summary>
    public Func<PrintJobRequest, CancellationToken, Task<bool>>? DesktopPrint { get; set; }

    public Func<string, string>? FlipUrl { get; set; }

    /// <summary>Called for a job that was handed over but not seen printing, with a way to look it up.</summary>
    public Action<PrintJob, Func<CancellationToken, Task<QueueProgress?>>>? Follow { get; set; }

    public JobManager(IPrintSink sink, Func<long> clock, int firstJobId = 1)
    {
        this.sink = sink; this.clock = clock; nextId = Math.Max(0, firstJobId - 1);
    }

    public PrintJob Create(string printer, string name, string user, PrintOptions options, bool awaitingDocument)
    {
        var job = new PrintJob { Id = Interlocked.Increment(ref nextId), PrinterName = printer, Name = name, UserName = user, Options = options, CreatedAt = clock() };
        jobs[job.Id] = job;
        if (awaitingDocument)
        {
            PrintJob.Incoming(job);
            // multiple-operation-time-out: abandon a Create-Job whose document never arrives.
            _ = Task.Delay(IncomingTimeout, shutdown.Token).ContinueWith(_ =>
            {
                if (job.TryExpireIncoming(clock())) Changed?.Invoke(new(job, "Timed out waiting for the document"));
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        Trim();
        return job;
    }

    /// <summary>Prints a document that is already here, such as the test page.</summary>
    public PrintJob Print(string printer, string name, string user, PrintOptions options, string format, byte[] document)
    {
        var job = Create(printer, name, user, options, awaitingDocument: false);
        job.SetDocument(format, document);
        Enqueue(job);
        return job;
    }

    public PrintJob? Get(int id) => jobs.TryGetValue(id, out var job) ? job : null;
    /// <summary>
    /// True while a document is printing and for a moment after. Android waits to see the printer busy before it calls a
    /// job done, but asks only once a second, so a job handed over faster than that would leave it waiting for 45 seconds.
    /// A job waiting for the owner to turn the paper over does not count: the phone should be free to print again.
    /// </summary>
    public bool IsBusy(string printer)
    {
        var flips = Flips.Pending;
        long now = clock();
        return ForPrinter(printer).Any(j => JobState.IsTerminal(j.State) ? j.ProcessingAt is not null && now - j.CompletedAt <= 3
            : !j.AwaitingDocument && flips.All(f => f.JobId != j.Id));
    }

    public IEnumerable<PrintJob> ForPrinter(string printer) => jobs.Values.Where(j => j.PrinterName == printer);

    public void Enqueue(PrintJob job)
    {
        var channel = queues.GetOrAdd(job.PrinterName, name =>
        {
            var created = Channel.CreateUnbounded<PrintJob>(new UnboundedChannelOptions { SingleReader = true });
            lock (workerGate) workers.Add(Task.Run(() => WorkAsync(created.Reader)));
            return created;
        });
        if (!channel.Writer.TryWrite(job)) job.Finish(JobState.Aborted, "aborted-by-system", "Printly is shutting down.", clock());
        else Changed?.Invoke(new(job, "Queued"));
    }

    public bool Cancel(PrintJob job)
    {
        bool ok = job.TryCancel(clock());
        if (ok) Changed?.Invoke(new(job, "Canceled"));
        return ok;
    }

    private async Task WorkAsync(ChannelReader<PrintJob> reader)
    {
        try
        {
            await foreach (var job in reader.ReadAllAsync(shutdown.Token))
            {
                if (!job.TryStart(clock())) continue;
                Changed?.Invoke(new(job, "Printing"));
                var document = job.Document;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, shutdown.Token);
                try
                {
                    if (document is null || document.Length == 0) throw new InvalidDataException("The job has no document data.");
                    bool twoSided = job.Options.Sides != "one-sided";
                    string done = twoSided && job.Options.DriverFlipGuide && await PrintWithDriverGuideAsync(job, document, linked.Token) is { } guided
                        ? guided
                        : twoSided && job.Options.ManualDuplex
                            ? await PrintByHandAsync(job, document, linked.Token)
                            : await PrintOnceAsync(job, document, job.Options, linked.Token);
                    job.Finish(JobState.Completed, "job-completed-successfully", done, clock());
                    Changed?.Invoke(new(job, done));
                    if (job.Check is { } check) Follow?.Invoke(job, check);
                }
                catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested)
                {
                    job.Finish(JobState.Canceled, "job-canceled-by-user", "Canceled", clock());
                    Changed?.Invoke(new(job, "Canceled"));
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    job.Finish(JobState.Aborted, "aborted-by-system", "Printly stopped before the job finished.", clock());
                    Changed?.Invoke(new(job, "Stopped"));
                    throw;
                }
                catch (Exception ex)
                {
                    string reason = ex is InvalidDataException or NotSupportedException ? "document-format-error" : "aborted-by-system";
                    job.Finish(JobState.Aborted, reason, ex.Message, clock());
                    Changed?.Invoke(new(job, "Failed: " + ex.Message));
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string> PrintOnceAsync(PrintJob job, byte[] document, PrintOptions options, CancellationToken token)
    {
        var request = new PrintJobRequest(job.Id, job.PrinterName, job.Name, job.UserName, job.Format, document, options);
        await sink.PrintAsync(request, token);
        job.Check = request.Report.Check;
        return "Sent to the printer";
    }

    /// <summary>
    /// Prints through the signed-in desktop so the printer driver's own two-sided guide (its flip picture and
    /// Continue button) appears on the PC's screen, exactly as when printing from a Windows app.
    /// Returns null when no desktop helper is available, so Printly's own flip flow is used instead.
    /// </summary>
    private async Task<string?> PrintWithDriverGuideAsync(PrintJob job, byte[] document, CancellationToken token)
    {
        if (DesktopPrint is not { } desktop) return null;
        void Status(string message) { job.Progress(message); Changed?.Invoke(new(job, message)); }
        var request = new PrintJobRequest(job.Id, job.PrinterName, job.Name, job.UserName, job.Format, document, job.Options)
        {
            Report = new() { WaitUntilPrinted = true, Status = Status },
        };
        if (!await desktop(request, token)) return null;
        return request.Report.Printed ? "Printed both sides" : "Sent to the printer (both sides)";
    }

    /// <summary>
    /// Two-sided printing on a one-sided printer: print the fronts, wait (with no time limit unless one is set) for the owner to put the
    /// stack back in, then print the backs. Other jobs for this printer wait, since the paper tray is in use.
    /// </summary>
    private async Task<string> PrintByHandAsync(PrintJob job, byte[] document, CancellationToken token)
    {
        void Status(string message) { job.Progress(message); Changed?.Invoke(new(job, message)); }
        var fronts = new PrintJobRequest(job.Id, job.PrinterName, job.Name, job.UserName, job.Format, document, job.Options with { Pass = DuplexPass.Fronts })
        {
            Report = new() { WaitUntilPrinted = true, Status = Status },
        };
        Status("Printing the front sides");
        await sink.PrintAsync(fronts, token);
        if (fronts.Report.BackSides == 0) return "Sent to the printer (nothing to print on the back)";

        var flip = Flips.Open(job.Id, job.PrinterName, job.Name);
        string where = FlipUrl is { } url ? " or on your phone at " + url("") : "";
        string done = fronts.Report.Printed ? "Fronts printed. Turn" : "Fronts sent to the printer. When they have all come out, turn";
        job.Progress($"{done} the stack over, put it back in the paper tray, then press Continue on the PC{where}.");
        Changed?.Invoke(new(job, "Waiting for you to flip the pages"));
        var decision = await Flips.WaitAsync(flip, token);
        if (decision != FlipDecision.Continue)
            return decision == FlipDecision.Cancel ? "Printed the front sides only (backs canceled)" : "Printed the front sides only (no Continue in time)";

        Status("Printing the back sides");
        var backs = fronts with { Options = job.Options with { Pass = DuplexPass.Backs }, Report = new() { WaitUntilPrinted = true, Status = Status } };
        await sink.PrintAsync(backs, token);
        return backs.Report.Printed ? "Printed both sides" : "Sent to the printer (both sides)";
    }

    private void Trim()
    {
        var terminal = jobs.Values.Where(j => JobState.IsTerminal(j.State)).OrderByDescending(j => j.Id).Skip(RetainedTerminalJobs).ToList();
        foreach (var job in terminal) jobs.TryRemove(job.Id, out _);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var queue in queues.Values) queue.Writer.TryComplete();
        shutdown.Cancel();
        Task[] running; lock (workerGate) running = workers.ToArray();
        try { await Task.WhenAll(running); } catch { }
        long now = clock();
        foreach (var job in jobs.Values) job.Finish(JobState.Aborted, "aborted-by-system", "Printly stopped before the job finished.", now);
        shutdown.Dispose();
    }
}
