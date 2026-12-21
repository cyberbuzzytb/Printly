using Microsoft.Extensions.Hosting;
using Printly.Core;
using Printly.Core.Mdns;

namespace Printly.Service;

/// <summary>
/// Owns the running print server: reads Windows queues, applies saved settings, starts/stops sharing,
/// and restarts advertising when the shared set changes (so phones get goodbye packets for removed queues).
/// </summary>
internal sealed class PrintlyController : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SettingsStore store;
    private readonly ProtocolLog log;
    private readonly string spool;
    private readonly LinkedList<JobView> recentJobs = new();
    private ServiceSettings settings;
    private List<WindowsPrinter> windowsPrinters = [];
    private IReadOnlyList<SharedPrinter> shared = [];
    private string sharedSignature = "";
    private PrintlyServer? server;
    private string? error;
    private string? warning;
    private readonly SemaphoreSlim refreshSignal = new(0);

    public string HostName { get; } = MdnsResponder.LocalHostName(Environment.MachineName);

    public PrintlyController(AppPaths paths)
    {
        store = new SettingsStore(paths.Data);
        log = new ProtocolLog(paths.Data);
        spool = Path.Combine(paths.Data, "spool");
        settings = store.Load();
        CleanSpool();
    }

    public void Log(string message) => log.Write(message);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log($"SERVICE start version={typeof(PrintlyController).Assembly.GetName().Version} host={HostName}");
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Log("REFRESH-ERROR " + ex); }
            try { await refreshSignal.WaitAsync(RefreshInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
        await gate.WaitAsync(CancellationToken.None);
        try { await StopServerAsync(); }
        finally { gate.Release(); }
        Log("SERVICE stop");
    }

    public void RequestRefresh() => refreshSignal.Release();

    private async Task RefreshAsync(CancellationToken token)
    {
        var found = Simulated ? SimulatedPrinters() : await Task.Run(() => WindowsPrinters.Enumerate(Log), token);
        await gate.WaitAsync(token);
        try
        {
            windowsPrinters = found;
            bool changed = MergeNewPrinters();
            if (changed) store.Save(settings);
            await ApplyAsync();
        }
        finally { gate.Release(); }
    }

    /// <summary>Adds settings for queues seen for the first time: physical printers are shared by default.</summary>
    private bool MergeNewPrinters()
    {
        bool first = settings.Printers.Count == 0;
        bool changed = false;
        foreach (var printer in windowsPrinters)
        {
            if (settings.Printers.Any(p => p.Name.Equals(printer.Name, StringComparison.OrdinalIgnoreCase))) continue;
            settings.Printers.Add(new PrinterSettings
            {
                Name = printer.Name,
                Shared = !printer.IsVirtual && (first || !printer.IsConnection),
                Media = printer.DefaultMedia,
                ColorMode = printer.IsColor ? "color" : "monochrome",
                Sides = "one-sided",
            });
            changed = true;
        }
        return changed;
    }

    /// <summary>Rebuilds the shared printer list and starts, restarts or stops the server to match. Caller holds the gate.</summary>
    private async Task ApplyAsync()
    {
        var list = new List<SharedPrinter>();
        foreach (var printer in windowsPrinters)
        {
            var saved = settings.Printers.FirstOrDefault(p => p.Name.Equals(printer.Name, StringComparison.OrdinalIgnoreCase));
            if (saved is null || !saved.Shared) continue;
            var media = printer.PaperIds.Count > 0 ? printer.PaperIds.Keys.ToArray() : MediaCatalog.All.Select(m => m.Pwg).ToArray();
            list.Add(new SharedPrinter
            {
                Name = printer.Name,
                MakeAndModel = printer.Driver,
                Location = printer.Location,
                IsColor = printer.IsColor,
                IsDuplex = printer.IsDuplex,
                SupportedMedia = media,
                DefaultMedia = saved.Media is not null && media.Contains(saved.Media) ? saved.Media : printer.DefaultMedia,
                DefaultCopies = Math.Clamp(saved.Copies, 1, 99),
                DefaultColorMode = saved.ColorMode ?? (printer.IsColor ? "color" : "monochrome"),
                DefaultSides = saved.Sides ?? "one-sided",
                DefaultQuality = saved.Quality is >= 3 and <= 5 ? saved.Quality : 4,
                StatusMessage = printer.Status,
            });
        }
        // Capability changes matter to phones; Windows status text alone does not need a restart.
        string signature = string.Join("|", list.Select(p => (p with { StatusMessage = "" }).ToString() + string.Join(",", p.SupportedMedia)));
        shared = list;
        bool wanted = settings.SharingEnabled && list.Count > 0;
        warning = settings.SharingEnabled && list.Count == 0 ? "No printers are shared. Turn on at least one printer." : null;
        if (!wanted) { await StopServerAsync(); sharedSignature = signature; return; }
        if (server is not null && signature == sharedSignature) return;
        await StopServerAsync();
        sharedSignature = signature;
        await StartServerAsync();
    }

    private Task StartServerAsync()
    {
        IPrintSink sink = Simulated ? new FolderSink(spool) : new GdiPrintSink(name => windowsPrinters.FirstOrDefault(p => p.Name == name), spool, Log);
        var candidate = new PrintlyServer(() => shared, sink, HostName, Log);
        candidate.Printer.Jobs.Changed += OnJobChanged;
        candidate.BonjourFaulted += ex => { error = "Bonjour advertising stopped: " + ex.Message; };
        try
        {
            candidate.Start();
            server = candidate;
            error = null;
            Log($"SHARING on port={candidate.Port} printers={string.Join(", ", shared.Select(p => p.Name))}");
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log("START-ERROR " + ex.Message);
            _ = candidate.DisposeAsync().AsTask();
        }
        return Task.CompletedTask;
    }

    private async Task StopServerAsync()
    {
        var old = server;
        server = null;
        if (old is null) return;
        old.Printer.Jobs.Changed -= OnJobChanged;
        try { await old.DisposeAsync(); } catch (Exception ex) { Log("STOP-ERROR " + ex.Message); }
        Log("SHARING off");
    }

    private void OnJobChanged(JobEvent e)
    {
        var view = new JobView(e.Job.Id, e.Job.PrinterName, e.Job.Name, e.Job.UserName, e.Summary, e.Job.Message, DateTimeOffset.Now);
        lock (recentJobs)
        {
            var existing = recentJobs.FirstOrDefault(j => j.Id == view.Id && j.Printer == view.Printer);
            if (existing is not null) recentJobs.Remove(existing);
            recentJobs.AddFirst(view);
            while (recentJobs.Count > 50) recentJobs.RemoveLast();
        }
        Log($"JOB {e.Job.Id} printer={e.Job.PrinterName} state={e.Job.State} {e.Summary}");
    }

    // ---- Operations used by the settings page and tray ----

    public async Task<StateView> GetStateAsync()
    {
        await gate.WaitAsync();
        try
        {
            var routes = PrinterRoutes.Build(shared);
            var printers = windowsPrinters.Select(p =>
            {
                var s = settings.Printers.FirstOrDefault(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) ?? new PrinterSettings { Name = p.Name };
                var choices = (p.PaperIds.Count > 0 ? p.PaperIds.Keys : MediaCatalog.All.Select(m => m.Pwg))
                    .Select(m => new MediaChoice(m, MediaCatalog.Find(m)?.Label ?? m)).ToList();
                string route = routes.FirstOrDefault(r => r.Value.Name == p.Name).Key is { } key ? "/" + PrinterRoutes.Prefix + key : "";
                return new PrinterView(p.Name, p.Driver, p.Location, p.Status, p.IsColor, p.IsDuplex, p.IsVirtual, p.IsConnection, s.Shared,
                    s.Media ?? p.DefaultMedia, choices, s.Copies, s.ColorMode ?? (p.IsColor ? "color" : "monochrome"), s.Sides ?? "one-sided", s.Quality, route);
            }).ToList();
            JobView[] jobs; lock (recentJobs) jobs = recentJobs.ToArray();
            return new StateView(typeof(PrintlyController).Assembly.GetName().Version?.ToString(3) ?? "", settings.SharingEnabled, server is not null,
                HostName, server?.Port ?? 0, error, warning, printers, jobs);
        }
        finally { gate.Release(); }
    }

    public async Task SetSharingAsync(bool enabled)
    {
        await gate.WaitAsync();
        try
        {
            settings.SharingEnabled = enabled;
            store.Save(settings);
            Log("SETTINGS sharing=" + enabled);
            await ApplyAsync();
        }
        finally { gate.Release(); }
    }

    public async Task<string?> UpdatePrinterAsync(PrinterUpdate update)
    {
        await gate.WaitAsync();
        try
        {
            var printer = windowsPrinters.FirstOrDefault(p => p.Name == update.Name);
            if (printer is null) return "That printer is not installed.";
            var saved = settings.Printers.FirstOrDefault(p => p.Name.Equals(update.Name, StringComparison.OrdinalIgnoreCase));
            if (saved is null) { saved = new PrinterSettings { Name = printer.Name }; settings.Printers.Add(saved); }
            if (update.Shared is bool on) saved.Shared = on;
            if (update.Media is { } media)
            {
                if (printer.PaperIds.Count > 0 && !printer.PaperIds.ContainsKey(media) || MediaCatalog.Find(media) is null) return "That paper size is not available on this printer.";
                saved.Media = media;
            }
            if (update.Copies is int copies) { if (copies is < 1 or > 99) return "Copies must be between 1 and 99."; saved.Copies = copies; }
            if (update.ColorMode is { } color) { if (color is not ("color" or "monochrome") || color == "color" && !printer.IsColor) return "That color mode is not available."; saved.ColorMode = color; }
            if (update.Sides is { } sides) { if (sides is not ("one-sided" or "two-sided-long-edge" or "two-sided-short-edge") || sides != "one-sided" && !printer.IsDuplex) return "Two-sided printing is not available."; saved.Sides = sides; }
            if (update.Quality is int quality) { if (quality is < 3 or > 5) return "Quality must be draft, normal or high."; saved.Quality = quality; }
            store.Save(settings);
            Log($"SETTINGS printer={printer.Name} shared={saved.Shared} media={saved.Media} copies={saved.Copies} color={saved.ColorMode} sides={saved.Sides} quality={saved.Quality}");
            await ApplyAsync();
            return null;
        }
        finally { gate.Release(); }
    }

    // Developer mode for testing the settings page and protocol without Windows printers:
    // set PRINTLY_SIMULATE=1 and jobs are saved to the spool folder instead of printed.
    private static bool Simulated => Environment.GetEnvironmentVariable("PRINTLY_SIMULATE") == "1";

    private static List<WindowsPrinter> SimulatedPrinters()
    {
        var all = MediaCatalog.All.Select((m, i) => (m.Pwg, Id: (short)(i + 1))).ToDictionary(x => x.Pwg, x => x.Id);
        return [
            new("HP Ink Tank 310 series", "HP Ink Tank 310 series PCL-3", "Study", "Ready", true, false, false, false, all, "iso_a4_210x297mm"),
            new("Brother HL-L2350DW", "Brother Laser Type1 Class Driver", "", "Ink or toner low", false, true, false, false, all, "iso_a4_210x297mm"),
            new("Microsoft Print to PDF", "Microsoft Print To PDF", "", "Ready", true, false, true, false, all, "iso_a4_210x297mm"),
        ];
    }

    private sealed class FolderSink(string folder) : IPrintSink
    {
        public Task PrintAsync(PrintJobRequest job, CancellationToken token)
        {
            Directory.CreateDirectory(folder);
            return File.WriteAllBytesAsync(Path.Combine(folder, $"simulated-job-{job.JobId}.bin"), job.Document, token);
        }
    }

    private void CleanSpool()
    {
        try { if (Directory.Exists(spool)) foreach (var file in Directory.EnumerateFiles(spool)) File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
