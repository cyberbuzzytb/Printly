using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Printing;
using System.Windows;
using System.Windows.Threading;

namespace Printly;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<PrinterEntry> printers = [];
    private readonly ObservableCollection<JobEntry> jobs = [];
    private readonly UserSettings settings = SettingsStore.Load();
    private PrintService? service;
    private bool initialized;

    public MainWindow()
    {
        InitializeComponent();
        PrinterGrid.ItemsSource = printers;
        JobsGrid.ItemsSource = jobs;
        HostText.Text = Environment.MachineName + ".local  ·  IPP :631";
        RefreshPrinters();
        initialized = true;
        InitializeDesktopExperience();
        if (settings.AutoStartSharing || Environment.GetCommandLineArgs().Contains("--start")) Loaded += (_, _) => StartService();
    }

    private void UpdateFirewallStatus()
    {
        string executable = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
        FirewallWarningPanel.Visibility = service is not null && !string.IsNullOrWhiteSpace(executable) && FirewallSetup.HasRequiredRules(executable, service.Port)
            ? Visibility.Collapsed
            : service is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void FirewallFix_Click(object sender, RoutedEventArgs e)
    {
        string? script = FirewallSetup.FindInstallerScript();
        string? executable = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (script is null || executable is null)
        {
            MessageBox.Show(this, "The firewall setup script could not be found. Extract the complete Printly release folder and run Printly.exe from it.", "Printly firewall setup", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetStatus("Waiting for Windows Firewall permission…", false);
        try
        {
            using Process? installer = FirewallSetup.StartElevatedInstaller(script, executable, service?.Port ?? 631);
            if (installer is null) return;
            await Task.Run(() => installer.WaitForExit());
            if (installer.ExitCode == 0)
            {
                // The elevated installer is the source of truth here. The legacy COM
                // rule collection can fail to enumerate on some Windows builds.
                FirewallWarningPanel.Visibility = Visibility.Collapsed;
                SetStatus("Firewall ready · iPhone and iPad devices can connect on this network", true);
            }
            else
            {
                UpdateFirewallStatus();
                SetStatus($"Firewall setup failed (PowerShell exit code {installer.ExitCode}). See %LOCALAPPDATA%\\Printly\\firewall-setup.log for details.", false);
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            SetStatus("Windows Firewall permission was cancelled", false);
        }
        catch (Exception ex)
        {
            SetStatus("Could not update Windows Firewall: " + ex.Message, false);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshPrinters();

    private void RefreshPrinters()
    {
        var remembered = settings.SharedPrinters.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var current = new List<PrinterEntry>();
        try
        {
            using var server = new LocalPrintServer();
            foreach (var queue in server.GetPrintQueues())
            {
                try
                {
                    queue.Refresh();
                    string name = queue.Name;
                    var ticket = queue.DefaultPrintTicket;
                    string paper = ticket?.PageMediaSize?.PageMediaSizeName?.ToString() ?? "Driver default";
                    var caps = queue.GetPrintCapabilities(ticket);
                    var supported = caps.PageMediaSizeCapability.Select(m => m.PageMediaSizeName?.ToString()).ToHashSet();
                    var choices = PaperCatalog.All.Where(p => supported.Contains(p.Key)).ToList();
                    if (choices.Count == 0) choices = PaperCatalog.All.ToList();
                    if (!choices.Any(p => p.Key == paper)) paper = choices[0].Key;
                    if (settings.DefaultPaperSizes.TryGetValue(name, out var saved) && choices.Any(p => p.Key == saved)) paper = saved;
                    var entry = new PrinterEntry
                    {
                        Name = name,
                        Driver = queue.QueueDriver?.Name ?? "Windows driver",
                        State = QueueState(queue.QueueStatus),
                        Paper = paper,
                        Quality = settings.DefaultQualities.GetValueOrDefault(name, 4),
                        PaperChoices = choices,
                        IppState = IppQueueState(queue.QueueStatus),
                        IppStateReasons = IppQueueReasons(queue.QueueStatus),
                        IsColor = caps.OutputColorCapability?.Any(x => x == OutputColor.Color) ?? false,
                        IsDuplex = caps.DuplexingCapability?.Any(x => x != Duplexing.OneSided) ?? false,
                        Shared = settings.HasConfiguredPrinters ? remembered.Contains(name) : IsPhysicalQueue(name)
                    };
                    if (settings.PrinterPreferences.TryGetValue(name, out var preferences))
                    {
                        entry.Copies = preferences.Copies;
                        entry.ColorMode = entry.ColorChoices.Any(c => c.Value == preferences.ColorMode) ? preferences.ColorMode : entry.ColorChoices[0].Value;
                        entry.Sides = entry.SidesChoices.Any(c => c.Value == preferences.Sides) ? preferences.Sides : "one-sided";
                    }
                    else entry.ColorMode = entry.IsColor ? "color" : "monochrome";
                    entry.PropertyChanged += (_, e) =>
                    {
                        if (!initialized) return;
                        PersistSettings();
                        if (e.PropertyName == nameof(PrinterEntry.Shared) && service is not null) _ = RestartServiceAsync();
                    };
                    current.Add(entry);
                }
                catch { }
            }
        }
        catch (Exception ex) { StatusText.Text = "Could not read Windows printers: " + ex.Message; }

        printers.Clear(); foreach (var item in current.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)) printers.Add(item);
        if (printers.Count > 0) PrinterGrid.SelectedIndex = 0;
        if (initialized) PersistSettings();
        if (service is not null)
        {
            _ = StopServiceAsync().ContinueWith(_ => Dispatcher.Invoke(StartService), TaskScheduler.Default);
        }
    }

    private static bool IsPhysicalQueue(string name)
    {
        string n = name.ToLowerInvariant();
        return !n.Contains("print to pdf") && !n.Contains("onenote") && !n.Contains("xps") && !n.Contains("fax") && !n.Contains("send to") && !n.Contains("document writer");
    }
    private static string QueueState(PrintQueueStatus status)
    {
        if (status.HasFlag(PrintQueueStatus.Offline)) return "Offline";
        if (status.HasFlag(PrintQueueStatus.Paused)) return "Paused";
        if (status.HasFlag(PrintQueueStatus.Error)) return "Error";
        if (status.HasFlag(PrintQueueStatus.PaperOut)) return "Paper out";
        if (status.HasFlag(PrintQueueStatus.Busy)) return "Busy";
        return "Ready";
    }
    // Advertise the bridge as ready. Physical-device conditions remain visible
    // in the Windows queue; they must not make iOS discard this shared queue.
    private static int IppQueueState(PrintQueueStatus status) => 3;
    private static IReadOnlyList<string> IppQueueReasons(PrintQueueStatus status) => ["none"];
    private void PrinterGrid_CellEditEnding(object? sender, System.Windows.Controls.DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(PersistSettings, DispatcherPriority.Background);
        if (service is not null) Dispatcher.BeginInvoke(() => { _ = RestartServiceAsync(); }, DispatcherPriority.Background);
    }
    private void PersistSettings()
    {
        settings.HasConfiguredPrinters = true;
        settings.SharedPrinters = printers.Where(p => p.Shared).Select(p => p.Name).ToList();
        settings.PrinterPreferences = printers.ToDictionary(p => p.Name, p => new PrinterPreferences(p.Copies, p.ColorMode, p.Sides));
        settings.DefaultQualities = printers.ToDictionary(p => p.Name, p => p.Quality);
        settings.DefaultPaperSizes = printers.ToDictionary(p => p.Name, p => p.Paper);
        SettingsStore.Save(settings);
    }

    private void Start_Click(object sender, RoutedEventArgs e) => StartService();
    private void Stop_Click(object sender, RoutedEventArgs e) => _ = StopServiceAsync();

    private void StartService()
    {
        if (service is not null) return;
        PersistSettings();
        if (!printers.Any(p => p.Shared)) { SetStatus("Select at least one printer to share", false); return; }
        try
        {
            service = new PrintService(() => printers.ToList());
            service.JobChanged += OnJobChanged;
            service.Faulted += OnServiceFaulted;
            service.Start();
            HostText.Text = $"{Environment.MachineName}.local  ·  IPP :{service.Port}";
            UpdateFirewallStatus();
            SetStatus(service.Port == 631 ? "Ready · iPhone and iPad devices on this network can see shared printers" : $"Ready · using IPP port {service.Port} because port 631 is busy", true);
            StartButton.IsEnabled = false; StopButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            service = null;
            SetStatus("Could not start: " + ex.Message, false);
            System.Windows.MessageBox.Show(this, "Printly could not start an IPP listener.\n\n" + ex.Message + "\n\nClose another print server or application using these ports and try again.", "Printly", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RestartServiceAsync()
    {
        await StopServiceAsync();
        if (printers.Any(p => p.Shared)) StartService();
    }
    private async Task StopServiceAsync()
    {
        var old = service; if (old is null) return;
        service = null;
        try { await old.DisposeAsync(); } catch { }
        if (!Dispatcher.HasShutdownStarted) Dispatcher.Invoke(() =>
        {
            StartButton.IsEnabled = true; StopButton.IsEnabled = false; FirewallWarningPanel.Visibility = Visibility.Collapsed; HostText.Text = $"{Environment.MachineName}.local  ·  IPP :631"; SetStatus("Stopped", false);
        });
    }
    private void OnJobChanged(JobEntry job)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() => { jobs.Insert(0, job); while (jobs.Count > 30) jobs.RemoveAt(jobs.Count - 1); }, DispatcherPriority.Normal);
    }
    private void OnServiceFaulted(string reason)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(async () =>
        {
            SetStatus("Bonjour stopped: " + reason, false);
            await StopServiceAsync();
        }, DispatcherPriority.Normal);
    }
    private void SetStatus(string text, bool active)
    {
        StatusText.Text = text; StatusDot.Fill = active ? System.Windows.Media.Brushes.SeaGreen : System.Windows.Media.Brushes.Gray;
    }
}
