using Printly.Core.Mdns;

namespace Printly.Core;

/// <summary>Composes the IPP printer, its HTTP listener and Bonjour advertising into one start/stop unit.</summary>
public sealed class PrintlyServer : IAsyncDisposable
{
    private readonly Func<IReadOnlyList<SharedPrinter>> printers;
    private readonly Action<string> log;
    private readonly CancellationTokenSource stop = new();
    private IppHttpServer? http;
    private Task? mdnsTask;

    public IppPrinterService Printer { get; }
    public string HostName { get; }
    public int Port => http?.Port ?? 0;
    public bool AdvertiseBonjour { get; init; } = true;
    public ScanDesk? Scans { get; init; }
    /// <summary>Raised when Bonjour advertising stops unexpectedly (for example the UDP port is unavailable).</summary>
    public event Action<Exception>? BonjourFaulted;

    public PrintlyServer(Func<IReadOnlyList<SharedPrinter>> printers, IPrintSink sink, string hostName, Action<string>? log = null)
    {
        this.printers = printers;
        this.log = log ?? (_ => { });
        HostName = hostName;
        Printer = new IppPrinterService(printers, sink, hostName);
        Printer.Jobs.FlipUrl = code => code.Length == 0 ? $"http://{HostName}:{Port}/flip" : $"http://{HostName}:{Port}/flip/{code}";
    }

    public void Start(IReadOnlyList<int>? ports = null)
    {
        if (http is not null) throw new InvalidOperationException("Printly is already running.");
        http = new IppHttpServer(Printer, log) { Scans = Scans };
        http.Start(ports);
        log($"START version={typeof(PrintlyServer).Assembly.GetName().Version} host={HostName} port={http.Port}");
        if (!AdvertiseBonjour) return;
        var responder = new MdnsResponder(HostName, Advertisements, log);
        mdnsTask = Task.Run(() => responder.RunAsync(stop.Token));
        mdnsTask.ContinueWith(t =>
        {
            var error = t.Exception!.GetBaseException();
            log("MDNS-FAULT " + error.Message);
            BonjourFaulted?.Invoke(error);
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public IReadOnlyList<ServiceAdvertisement> Advertisements()
    {
        var routes = PrinterRoutes.Build(printers());
        return routes.Select(r => new ServiceAdvertisement(
            InstanceName(r.Value),
            Port,
            AirPrintTxt.Build(r.Value, PrinterRoutes.Prefix + r.Key, HostName, Port))).ToList();
    }

    /// <summary>"Queue @ HOST" by default, so two PCs sharing the same model stay distinct; a custom name is used as typed.</summary>
    public string InstanceName(SharedPrinter printer) => InstanceName(printer, HostName);

    internal static string InstanceName(SharedPrinter printer, string hostName) =>
        string.IsNullOrWhiteSpace(printer.DisplayName) ? printer.Name + " @ " + hostName.Replace(".local", "", StringComparison.OrdinalIgnoreCase) : printer.DisplayName.Trim();

    public async ValueTask DisposeAsync()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        if (http is not null) await http.DisposeAsync();
        if (mdnsTask is not null) { try { await mdnsTask; } catch { } }
        await Printer.Jobs.DisposeAsync();
        stop.Dispose();
    }
}

/// <summary>Size-capped protocol diagnostics. Never logs document contents.</summary>
public sealed class ProtocolLog(string directory)
{
    private readonly object gate = new();
    private readonly string path = Path.Combine(directory, "protocol.log");

    /// <summary>The last lines of the log (current file only).</summary>
    public IReadOnlyList<string> Tail(int lines)
    {
        try
        {
            lock (gate)
            {
                if (!File.Exists(path)) return [];
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(Math.Max(0, stream.Length - 256 * 1024), SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                var all = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                return all.Skip(Math.Max(0, all.Length - lines)).Select(l => l.TrimEnd('\r')).ToArray();
            }
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public void Write(string message)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024) File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
