using Microsoft.Extensions.Hosting;
using Printly.Core;
using Printly.Core.Mdns;

namespace Printly.Host;

/// <summary>
/// Owns the running print server: reads Windows queues, applies saved settings, starts/stops sharing,
/// and restarts advertising when the shared set changes (so phones get goodbye packets for removed queues).
/// </summary>
public sealed class PrintlyController : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SettingsStore store;
    private readonly ProtocolLog log;
    private readonly string spool;
    private readonly LinkedList<JobView> recentJobs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> lastPrints = new(StringComparer.OrdinalIgnoreCase);
    private ServiceSettings settings;
    private readonly IPrinterPlatform platform;
    private List<PlatformPrinter> localPrinters = [];
    private IReadOnlyList<SharedPrinter> shared = [];
    private string sharedSignature = "";
    private PrintlyServer? server;
    private string? error;
    private string? warning;
    private readonly SemaphoreSlim refreshSignal = new(0);
    private readonly AppPaths paths;
    private readonly JobHistory history;

    /// <summary>Internal queue name of the built-in "Save as PDF" printer. Real queues can't use it (it routes to the folder).</summary>
    public const string SaveFolderQueue = "Printly Save as PDF";

    public string HostName { get; } = MdnsResponder.LocalHostName(Environment.MachineName);

    public PrintlyController(AppPaths paths, IPrinterPlatform platform)
    {
        this.paths = paths;
        this.platform = SimulatedPlatform.Requested ? new SimulatedPlatform(platform.IppPorts) : platform;
        store = new SettingsStore(paths.Data);
        log = new ProtocolLog(paths.Data);
        spool = Path.Combine(paths.Data, "spool");
        history = new JobHistory(paths.Data);
        settings = store.Load();
        Desktop = new DesktopHandoffs(Log);
        CleanSpool();
    }

    public void Log(string message) => log.Write(message);

    /// <summary>Jobs handed to the tray helper so they print from the signed-in desktop.</summary>
    public DesktopHandoffs Desktop { get; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log($"SERVICE start version={typeof(PrintlyController).Assembly.GetName().Version} platform={platform.Name} host={HostName}");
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
        var found = await platform.EnumerateAsync(Log, token);
        await gate.WaitAsync(token);
        try
        {
            localPrinters = found;
            bool changed = MergeNewPrinters();
            changed |= RecordPrints();
            if (changed) store.Save(settings);
            await ApplyAsync();
            PrintInkCarePages();
        }
        finally { gate.Release(); }
    }

    /// <summary>Moves print times noted by finished jobs into the saved settings. Caller holds the gate.</summary>
    private bool RecordPrints()
    {
        bool changed = false;
        foreach (var saved in settings.Printers)
        {
            if (!lastPrints.TryRemove(saved.Name, out var time) || saved.InkCareDays == 0) continue;
            saved.LastPrinted = time;
            changed = true;
        }
        return changed;
    }

    /// <summary>Prints an ink care page on each printer that has been idle for too long. Caller holds the gate.</summary>
    private void PrintInkCarePages()
    {
        if (server is not { } live) return;
        foreach (var saved in settings.Printers)
        {
            if (!InkCare.IsDue(saved.InkCareDays, saved.LastPrinted, DateTimeOffset.Now)) continue;
            // Extra printers share the queue; the printer itself is the one with the queue's own name.
            if (shared.FirstOrDefault(p => p.Name.Equals(saved.Name, StringComparison.OrdinalIgnoreCase)) is not { } printer) continue;
            if (printer.StatusMessage is "Offline" or "Out of paper" or "Paper jam" or "Door open" or "Paused" or "Error" || printer.StatusMessage.StartsWith("Stopped", StringComparison.Ordinal)) continue;
            // Count the attempt before printing, so a failing printer gets one page per period instead of one every refresh.
            saved.LastPrinted = DateTimeOffset.Now;
            store.Save(settings);
            string media = printer.EffectiveDefaultMedia;
            var paper = MediaCatalog.Find(media) ?? MediaCatalog.Find(MediaCatalog.FallbackPwg)!;
            Log($"INK-CARE printer={printer.Name} after {saved.InkCareDays} days without printing");
            live.Printer.Jobs.Submit(printer, InkCare.JobName, "application/pdf", InkCare.Page(paper, printer.IsColor, DateTimeOffset.Now),
                new PrintOptions(ColorMode: printer.IsColor ? "color" : "monochrome", Media: media));
        }
    }

    /// <summary>The extra printers the owner turned on: the same queue with black and white or pages per sheet already chosen.</summary>
    private IEnumerable<SharedPrinter> Extras(SharedPrinter printer, PrinterSettings saved)
    {
        // Black and white is offered as a printer without colour, so the phone can't switch colour back on.
        if (saved.ExtraMonochrome && printer.IsColor) yield return Extra("B&W") with { IsColor = false, DefaultColorMode = "monochrome" };
        if (saved.ExtraTwoPerSheet) yield return Extra("2 per sheet") with { PagesPerSheet = 2 };
        if (saved.ExtraFourPerSheet) yield return Extra("4 per sheet") with { PagesPerSheet = 4 };

        SharedPrinter Extra(string suffix) => printer with
        {
            Name = $"{printer.Name} ({suffix})",
            QueueName = printer.Name,
            DisplayName = string.IsNullOrWhiteSpace(printer.DisplayName) ? null : $"{printer.DisplayName.Trim()} ({suffix})",
        };
    }

    /// <summary>Adds settings for queues seen for the first time: physical printers are shared by default.</summary>
    private bool MergeNewPrinters()
    {
        bool first = settings.Printers.Count == 0;
        bool changed = false;
        foreach (var printer in localPrinters)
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
        foreach (var printer in localPrinters)
        {
            var saved = settings.Printers.FirstOrDefault(p => p.Name.Equals(printer.Name, StringComparison.OrdinalIgnoreCase));
            if (saved is null || !saved.Shared) continue;
            var media = printer.Media.Count > 0 ? printer.Media.ToArray() : MediaCatalog.All.Select(m => m.Pwg).ToArray();
            var main = new SharedPrinter
            {
                Name = printer.Name,
                MakeAndModel = printer.Driver,
                Location = saved.Location ?? printer.Location,
                IsColor = printer.IsColor,
                DisplayName = saved.DisplayName,
                IsDuplex = printer.IsDuplex && saved.AllowTwoSided || saved.ManualTwoSided,
                ManualDuplex = saved.ManualTwoSided,
                DriverFlipGuide = printer.DriverFlipGuide,
                BacksReversed = saved.BacksReversed,
                BacksRotated = saved.BacksRotated,
                SupportedMedia = media,
                DefaultMedia = saved.Media is not null && media.Contains(saved.Media) ? saved.Media : printer.DefaultMedia,
                DefaultCopies = Math.Clamp(saved.Copies, 1, 99),
                DefaultColorMode = saved.ColorMode ?? (printer.IsColor ? "color" : "monochrome"),
                DefaultSides = saved.Sides ?? "one-sided",
                DefaultQuality = saved.Quality is >= 3 and <= 5 ? saved.Quality : 4,
                StatusMessage = printer.Status,
                ReverseOrder = saved.ReverseOrder,
            };
            list.Add(main);
            // A real queue that happens to have the same name wins.
            list.AddRange(Extras(main, saved).Where(e => !localPrinters.Any(p => p.Name.Equals(e.Name, StringComparison.OrdinalIgnoreCase))));
        }
        if (settings.SaveFolder.Enabled && !localPrinters.Any(p => p.Name == SaveFolderQueue))
        {
            list.Add(new SharedPrinter
            {
                Name = SaveFolderQueue,
                DisplayName = settings.SaveFolder.DisplayName,
                MakeAndModel = "Printly Save as PDF",
                Location = SaveFolderPath,
                IsColor = true,
                IsDuplex = false,
                DefaultMedia = MediaCatalog.FallbackPwg,
                DefaultQuality = 5,
                StatusMessage = "Ready",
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
        IPrintSink queues = platform.CreateSink(name => localPrinters.FirstOrDefault(p => p.Name == name), spool, Log);
        IPrintSink sink = new RoutingSink(queues, new FolderPrintSink(() => SaveFolderPath, Log));
        var candidate = new PrintlyServer(() => shared, sink, HostName, Log);
        candidate.Printer.Jobs.DesktopPrint = Desktop.PrintAsync;
        candidate.Printer.Jobs.Changed += OnJobChanged;
        candidate.BonjourFaulted += ex => { error = "Bonjour advertising stopped: " + ex.Message; };
        try
        {
            candidate.Start(platform.IppPorts);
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

    private string Title(string queue) => shared.FirstOrDefault(p => p.Name == queue)?.Title ?? queue;

    public string HistoryCsv() => history.ReadCsv();
    public void ClearHistory() { history.Clear(); Log("HISTORY cleared"); }

    /// <summary>A plain-text report for bug reports. Contains no documents, tokens or job names.</summary>
    public async Task<string> DiagnosticsAsync()
    {
        var state = await GetStateAsync();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Printly {state.Version} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}), platform {platform.Name}");
        sb.AppendLine($"Host {state.Host}, sharing {(state.SharingEnabled ? "on" : "off")}, running {state.Running}, IPP port {state.Port}");
        if (state.Error is not null) sb.AppendLine("Error: " + state.Error);
        if (state.Warning is not null) sb.AppendLine("Warning: " + state.Warning);
        sb.AppendLine("Printers:");
        foreach (var p in state.Printers)
            sb.AppendLine($"  - {p.Name} | shared={p.Shared} | {p.Status} | color={p.IsColor} duplex={p.IsDuplex} twoSidedOffered={p.AllowTwoSided} virtual={p.IsVirtual} | paper={p.MediaChoices.Count} default={p.Media} | {p.Path}");
        sb.AppendLine($"Save as PDF: enabled={state.SaveFolder.Enabled} folder={state.SaveFolder.Folder} | {state.SaveFolder.Path}");
        sb.AppendLine("Network adapters:");
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                var ips = nic.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.Address.ToString());
                sb.AppendLine($"  - {nic.Name} ({nic.NetworkInterfaceType}, multicast={nic.SupportsMulticast}): {string.Join(", ", ips)}");
            }
        }
        catch (Exception ex) { sb.AppendLine("  (could not list: " + ex.Message + ")"); }
        sb.AppendLine("Recent problems in the log:");
        foreach (string line in log.Tail(400).Where(l => l.Contains("ERROR", StringComparison.Ordinal) || l.Contains("FAULT", StringComparison.Ordinal) || l.Contains("FAILED", StringComparison.OrdinalIgnoreCase)).TakeLast(25))
            sb.AppendLine("  " + line);
        return sb.ToString();
    }

    private string SaveFolderPath => string.IsNullOrWhiteSpace(settings.SaveFolder.Folder) ? paths.DefaultSaveFolder : settings.SaveFolder.Folder;

    private sealed class RoutingSink(IPrintSink queues, IPrintSink folder) : IPrintSink
    {
        public Task PrintAsync(PrintJobRequest job, CancellationToken token) =>
            (job.PrinterName == SaveFolderQueue ? folder : queues).PrintAsync(job, token);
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
        // Only colour prints keep the colour nozzles wet, so black and white pages don't reset a colour printer's clock.
        if (e.Job.State == JobState.Completed && (e.Job.Options.ColorMode == "color" || shared.FirstOrDefault(p => p.Name == e.Job.Queue) is { IsColor: false }))
            lastPrints[e.Job.Queue] = DateTimeOffset.Now;
        if (JobState.IsTerminal(e.Job.State)) history.Append(view, Title(e.Job.PrinterName));
    }

    // ---- Operations used by the settings page and tray ----

    public async Task<StateView> GetStateAsync()
    {
        await gate.WaitAsync();
        try
        {
            var routes = PrinterRoutes.Build(shared);
            var printers = localPrinters.Select(p =>
            {
                var s = settings.Printers.FirstOrDefault(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) ?? new PrinterSettings { Name = p.Name };
                var choices = (p.Media.Count > 0 ? p.Media : MediaCatalog.All.Select(m => m.Pwg))
                    .Select(m => new MediaChoice(m, MediaCatalog.Find(m)?.Label ?? m)).ToList();
                string route = routes.FirstOrDefault(r => r.Value.Name == p.Name).Key is { } key ? "/" + PrinterRoutes.Prefix + key : "";
                return new PrinterView(p.Name, p.Driver, p.Location, p.Status, p.IsColor, p.IsDuplex, p.IsVirtual, p.IsConnection, s.Shared,
                    s.Media ?? p.DefaultMedia, choices, s.Copies, s.ColorMode ?? (p.IsColor ? "color" : "monochrome"), (p.IsDuplex && s.AllowTwoSided || s.ManualTwoSided) ? s.Sides ?? "one-sided" : "one-sided", s.Quality, route, s.AllowTwoSided,
                    s.DisplayName, s.Location, InstanceName(p.Name, s.DisplayName), s.ManualTwoSided, s.BacksReversed, s.BacksRotated,
                    p.DriverFlipGuide, p.DriverAdvice,
                    s.ExtraMonochrome, s.ExtraTwoPerSheet, s.ExtraFourPerSheet, s.ReverseOrder, s.InkCareDays);
            }).ToList();
            JobView[] jobs; lock (recentJobs) jobs = recentJobs.ToArray();
            return new StateView(typeof(PrintlyController).Assembly.GetName().Version?.ToString(3) ?? "", settings.SharingEnabled, server is not null,
                HostName, server?.Port ?? 0, error, warning, printers, jobs, SaveFolderState(routes), Flips(), Desktop.Waiting);
        }
        finally { gate.Release(); }
    }

    private List<FlipView> Flips()
    {
        var live = server;
        if (live is null) return [];
        return live.Printer.Jobs.Flips.Pending.Select(f => new FlipView(f.Code, f.JobId, Title(f.Printer), f.JobName,
            $"http://{HostName}:{live.Port}/flip/{f.Code}", f.Expires)).ToList();
    }

    /// <summary>Continue or cancel the back sides of a manual two-sided job (tray, settings page).</summary>
    public bool AnswerFlip(FlipRequest request)
    {
        bool answered = server?.Printer.Jobs.Flips.Answer(request.Code, request.Proceed) ?? false;
        Log($"FLIP from this PC {(request.Proceed ? "continue" : "cancel")} {(answered ? "accepted" : "no such waiting job")}");
        return answered;
    }

    private string InstanceName(string queue, string? displayName) =>
        string.IsNullOrWhiteSpace(displayName) ? queue + " @ " + HostName.Replace(".local", "", StringComparison.OrdinalIgnoreCase) : displayName.Trim();

    private SaveFolderView SaveFolderState(IReadOnlyDictionary<string, SharedPrinter> routes)
    {
        var f = settings.SaveFolder;
        string route = routes.FirstOrDefault(r => r.Value.Name == SaveFolderQueue).Key is { } key ? "/" + PrinterRoutes.Prefix + key : "";
        return new SaveFolderView(f.Enabled, SaveFolderPath, paths.DefaultSaveFolder, f.DisplayName, InstanceName(SaveFolderQueue, f.DisplayName), route);
    }

    /// <summary>Validates a name typed on the settings page. Returns an error message or null.</summary>
    private string? CheckDisplayName(string queue, string name)
    {
        if (name.Length > 60) return "Names can be at most 60 characters.";
        if (name.Any(char.IsControl) || name.Contains('.') ) return "Names can't contain dots or control characters.";
        bool taken = shared.Any(p => p.QueueName is not null && p.Queue != queue && InstanceName(p.Name, p.DisplayName).Equals(name, StringComparison.OrdinalIgnoreCase))
            || settings.Printers.Any(p => p.Name != queue && p.Shared && InstanceName(p.Name, p.DisplayName).Equals(name, StringComparison.OrdinalIgnoreCase))
            || queue != SaveFolderQueue && settings.SaveFolder.Enabled && InstanceName(SaveFolderQueue, settings.SaveFolder.DisplayName).Equals(name, StringComparison.OrdinalIgnoreCase);
        return taken ? "Another shared printer already uses that name." : null;
    }

    public async Task<string?> UpdateSaveFolderAsync(SaveFolderUpdate update)
    {
        await gate.WaitAsync();
        try
        {
            var f = settings.SaveFolder;
            if (update.DisplayName is { } name)
            {
                name = name.Trim();
                if (name.Length > 0 && CheckDisplayName(SaveFolderQueue, name) is { } problem) return problem;
                f.DisplayName = name.Length == 0 ? null : name;
            }
            if (update.Folder is { } folder)
            {
                folder = folder.Trim().Trim('"');
                if (folder.Length == 0) f.Folder = null;
                else
                {
                    if (!Path.IsPathFullyQualified(folder)) return "Enter a full folder path, for example " + paths.DefaultSaveFolder + ".";
                    if (WriteProblem(folder) is { } problem) return problem;
                    f.Folder = folder;
                }
            }
            if (update.Enabled is bool on)
            {
                if (on && WriteProblem(SaveFolderPath) is { } problem) return problem;
                f.Enabled = on;
            }
            store.Save(settings);
            Log($"SETTINGS save-folder enabled={f.Enabled} folder={SaveFolderPath} name={f.DisplayName}");
            await ApplyAsync();
            return null;
        }
        finally { gate.Release(); }
    }

    /// <summary>Checks that the service account can create files in the folder, so jobs don't fail later.</summary>
    private static string? WriteProblem(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".printly-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return OperatingSystem.IsWindows()
                ? $"Printly can't write to that folder. Folders inside a user profile (like OneDrive) need permission for the Printly service: run  icacls \"{folder}\" /grant \"*S-1-5-19:(OI)(CI)M\"  as administrator, or pick a folder under C:\\Users\\Public."
                : $"Printly can't write to that folder ({ex.GetType().Name.Replace("Exception", "")}). Check that it exists and that the printly service user can write to it.";
        }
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
            var printer = localPrinters.FirstOrDefault(p => p.Name == update.Name);
            if (printer is null) return "That printer is not installed.";
            var saved = settings.Printers.FirstOrDefault(p => p.Name.Equals(update.Name, StringComparison.OrdinalIgnoreCase));
            if (saved is null) { saved = new PrinterSettings { Name = printer.Name }; settings.Printers.Add(saved); }
            if (update.Shared is bool on) saved.Shared = on;
            if (update.Media is { } media)
            {
                if (printer.Media.Count > 0 && !printer.Media.Contains(media) || MediaCatalog.Find(media) is null) return "That paper size is not available on this printer.";
                saved.Media = media;
            }
            if (update.Copies is int copies) { if (copies is < 1 or > 99) return "Copies must be between 1 and 99."; saved.Copies = copies; }
            if (update.ColorMode is { } color) { if (color is not ("color" or "monochrome") || color == "color" && !printer.IsColor) return "That color mode is not available."; saved.ColorMode = color; }
            if (update.Sides is { } sides) { if (sides is not ("one-sided" or "two-sided-long-edge" or "two-sided-short-edge") || sides != "one-sided" && !(printer.IsDuplex && saved.AllowTwoSided || saved.ManualTwoSided)) return "Two-sided printing is not available."; saved.Sides = sides; }
            if (update.ManualTwoSided is bool manual) saved.ManualTwoSided = manual;
            if (update.BacksReversed is bool reversed) saved.BacksReversed = reversed;
            if (update.BacksRotated is bool rotated) saved.BacksRotated = rotated;
            if (update.ExtraMonochrome is bool mono) saved.ExtraMonochrome = mono;
            if (update.ExtraTwoPerSheet is bool two) saved.ExtraTwoPerSheet = two;
            if (update.ExtraFourPerSheet is bool four) saved.ExtraFourPerSheet = four;
            if (update.ReverseOrder is bool lastFirst) saved.ReverseOrder = lastFirst;
            if (update.InkCareDays is int days)
            {
                if (!InkCare.Choices.Contains(days)) return "Choose one of the listed ink care periods.";
                if (days > 0 && saved.InkCareDays == 0) saved.LastPrinted = DateTimeOffset.Now; // count from today, not from an old print
                saved.InkCareDays = days;
            }
            if (update.AllowTwoSided is bool twoSided) saved.AllowTwoSided = twoSided;
            if (!(printer.IsDuplex && saved.AllowTwoSided || saved.ManualTwoSided)) saved.Sides = "one-sided";
            if (update.DisplayName is { } display)
            {
                display = display.Trim();
                if (display.Length > 0 && CheckDisplayName(printer.Name, display) is { } problem) return problem;
                saved.DisplayName = display.Length == 0 ? null : display;
            }
            if (update.Location is { } location)
            {
                location = location.Trim();
                if (location.Length > 100 || location.Any(char.IsControl)) return "Location can be at most 100 characters.";
                saved.Location = location.Length == 0 ? null : location;
            }
            if (update.Quality is int quality) { if (quality is < 3 or > 5) return "Quality must be draft, normal or high."; saved.Quality = quality; }
            store.Save(settings);
            Log($"SETTINGS printer={printer.Name} name={saved.DisplayName} location={saved.Location} shared={saved.Shared} twoSided={saved.AllowTwoSided} manualTwoSided={saved.ManualTwoSided} backsReversed={saved.BacksReversed} backsRotated={saved.BacksRotated} media={saved.Media} copies={saved.Copies} color={saved.ColorMode} sides={saved.Sides} quality={saved.Quality} extras={saved.ExtraMonochrome}/{saved.ExtraTwoPerSheet}/{saved.ExtraFourPerSheet} lastFirst={saved.ReverseOrder} inkCareDays={saved.InkCareDays}");
            await ApplyAsync();
            return null;
        }
        finally { gate.Release(); }
    }

    private void CleanSpool()
    {
        try { if (Directory.Exists(spool)) foreach (var file in Directory.EnumerateFiles(spool)) File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
