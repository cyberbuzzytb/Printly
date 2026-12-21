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
    public required PrintOptions Options { get; init; }
    public required long CreatedAt { get; init; }
    public string Format { get; private set; } = "application/octet-stream";
    public int State { get; private set; } = JobState.Pending;
    public string Reason { get; private set; } = "none";
    public string Message { get; private set; } = "";
    public long? ProcessingAt { get; private set; }
    public long? CompletedAt { get; private set; }
    /// <summary>True while a Create-Job is waiting for its Send-Document.</summary>
    public bool AwaitingDocument { get; private set; }
    internal byte[]? Document { get; private set; }
    internal CancellationToken CancellationToken => cancel.Token;

    internal static PrintJob Incoming(PrintJob job) { job.AwaitingDocument = true; job.Reason = "job-incoming"; return job; }

    internal bool TryAttachDocument(string format, byte[] document)
    {
        lock (gate)
        {
            if (!AwaitingDocument || State != JobState.Pending) return false;
            AwaitingDocument = false; Reason = "none"; Format = format; Document = document;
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

    public PrintJob? Get(int id) => jobs.TryGetValue(id, out var job) ? job : null;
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
                    await sink.PrintAsync(new PrintJobRequest(job.Id, job.PrinterName, job.Name, job.UserName, job.Format, document, job.Options), linked.Token);
                    job.Finish(JobState.Completed, "job-completed-successfully", "Sent to the printer", clock());
                    Changed?.Invoke(new(job, "Sent to the printer"));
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
