using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Win32;

namespace Printly.Setup;

public partial class SetupWindow : Window
{
    private const string ServiceName = "Printly";
    private const string Version = "0.7.2";
    private static readonly string Target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Printly");
    private static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly");
    private static readonly string LegacyApp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Printly");
    private static readonly string CommonMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", "Printly");
    private static readonly string DesktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Printly.lnk");
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Printly";
    private static string ServiceExe => Path.Combine(Target, "PrintlyService.exe");
    private static string TrayExe => Path.Combine(Target, "PrintlyTray.exe");
    private bool finished, busy;
    private readonly bool uninstall = Environment.GetCommandLineArgs().Contains("--uninstall");

    public SetupWindow()
    {
        InitializeComponent();
        if (uninstall)
        {
            Heading.Text = "Remove Printly";
            Description.Text = "This stops sharing, removes the Printly service, tray icon, shortcuts and firewall rules. Your printer settings are kept.";
            Options.Visibility = Visibility.Collapsed;
            InstallButton.Content = "Uninstall Printly";
        }
        else Status.Text = "Installs for everyone on this PC. Printly runs as a background service, so printing works even before anyone signs in.";
        Closing += (_, e) => { if (busy) e.Cancel = true; };
        if (Environment.GetCommandLineArgs().Contains("--install")) Loaded += (_, _) => Install_Click(this, new RoutedEventArgs());
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (finished) { Close(); return; }
        busy = true; InstallButton.IsEnabled = false;
        try
        {
            if (uninstall)
            {
                await Task.Run(() => Uninstall(message => Dispatcher.Invoke(() => Status.Text = message)));
                busy = false;
                Close();
                return;
            }
            bool tray = StartupOption.IsChecked == true, desktop = DesktopOption.IsChecked == true;
            await Task.Run(() => Install(tray, desktop, message => Dispatcher.Invoke(() => Status.Text = message)));
            Heading.Text = "You’re ready to print.";
            Description.Text = "Open the print menu on your iPhone or iPad and pick your printer. Use the Printly icon in the notification area to change settings.";
            Status.Text = "Installed. Printly is sharing in the background.";
            Options.Visibility = Visibility.Collapsed;
            finished = true; InstallButton.Content = "Done";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { busy = false; InstallButton.IsEnabled = true; }
    }

    /// <summary>
    /// Installs or removes Printly without a window or any questions, for winget and other deployment tools
    /// (--silent, or --uninstall --silent). Returns the process exit code; details go to setup.log.
    /// </summary>
    internal static int RunSilently(bool uninstall)
    {
        try
        {
            Directory.CreateDirectory(Data);
            Log($"{(uninstall ? "Removing" : "Installing")} Printly {Version} silently");
            if (uninstall) Uninstall(Log);
            else
            {
                // An upgrade keeps the choices made last time; a first install uses the same defaults as the window.
                bool upgrade = RegistryKeyExists(UninstallKey);
                Install(!upgrade || TrayStartsAtSignIn(), !upgrade || File.Exists(DesktopLink), Log);
            }
            Log("Finished");
            return 0;
        }
        catch (Exception ex)
        {
            try { Log("Failed: " + ex); } catch (Exception log) when (log is IOException or UnauthorizedAccessException) { }
            return 1;
        }
    }

    private static void Log(string message) => File.AppendAllText(Path.Combine(Data, "setup.log"), $"{DateTimeOffset.Now:o} {message}{Environment.NewLine}");

    private static bool RegistryKeyExists(string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key is not null;
    }

    private static bool TrayStartsAtSignIn()
    {
        using var run = Registry.LocalMachine.OpenSubKey(RunKey);
        return run?.GetValue("Printly") is not null;
    }

    /// <summary>False when nobody is signed in to this session (for example a deployment tool running as SYSTEM).</summary>
    private static bool HasDesktop()
    {
        using var self = Process.GetCurrentProcess();
        return Process.GetProcessesByName("explorer").Any(p => p.SessionId == self.SessionId);
    }

    private static void Install(bool startTray, bool desktopShortcut, Action<string> status)
    {
        status("Closing older versions of Printly…");
        RemoveLegacyPerUserApp();
        StopTrays();
        if (ServiceExists()) { Sc($"stop {ServiceName}", allowFailure: true); WaitForServiceState("STOPPED", TimeSpan.FromSeconds(30)); }

        status("Copying files…");
        Directory.CreateDirectory(Target);
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("Printly.Payload.zip") ?? throw new IOException("This installer was built without its payload."))
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
            zip.ExtractToDirectory(Target, overwriteFiles: true);
        string self = Environment.ProcessPath!;
        string uninstaller = Path.Combine(Target, "Uninstall.exe");
        if (!self.Equals(uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(self, uninstaller, true);

        status("Preparing settings…");
        Directory.CreateDirectory(Data);
        // The service runs as LOCAL SERVICE (not SYSTEM) to limit what a malicious document could reach.
        Run("icacls.exe", $"\"{Data}\" /grant *S-1-5-19:(OI)(CI)M /T /Q");
        // Default folder of the "Save as PDF" printer: the service writes, signed-in users (S-1-5-32-545) open and tidy it.
        string saved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Printly");
        Directory.CreateDirectory(saved);
        Run("icacls.exe", $"\"{saved}\" /grant *S-1-5-19:(OI)(CI)M *S-1-5-32-545:(OI)(CI)M /Q");
        MigrateLegacySettings();

        status("Registering the Printly service…");
        string bin = $"\"{ServiceExe}\"";
        if (ServiceExists()) Sc($"config {ServiceName} binPath= {Quote(bin)} start= auto obj= \"NT AUTHORITY\\LocalService\" password= \"\" DisplayName= \"Printly\"");
        else Sc($"create {ServiceName} binPath= {Quote(bin)} start= auto obj= \"NT AUTHORITY\\LocalService\" password= \"\" DisplayName= \"Printly\"");
        Sc($"description {ServiceName} \"Shares this PC's printers with iPhone, iPad and other devices on the local network (AirPrint/IPP).\"");
        Sc($"failure {ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/60000");
        Sc($"failureflag {ServiceName} 1", allowFailure: true);

        status("Allowing local printing through Windows Firewall…");
        Run("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(Target, "install-firewall.ps1")}\" -ProgramPath \"{ServiceExe}\" -AllPorts -LogPath \"{Path.Combine(Data, "firewall-setup.log")}\"");

        status("Starting Printly…");
        Sc($"start {ServiceName}", allowFailure: true);
        if (!WaitForServiceState("RUNNING", TimeSpan.FromSeconds(30))) throw new InvalidOperationException($"The Printly service did not start. See {Path.Combine(Data, "protocol.log")}.");

        status("Adding shortcuts…");
        using (var run = Registry.LocalMachine.CreateSubKey(RunKey))
        {
            if (startTray) run.SetValue("Printly", $"\"{TrayExe}\"");
            else run.DeleteValue("Printly", false);
        }
        Directory.CreateDirectory(CommonMenu);
        Shortcut(Path.Combine(CommonMenu, "Printly.lnk"), TrayExe, "");
        Shortcut(Path.Combine(CommonMenu, "Uninstall Printly.lnk"), uninstaller, "--uninstall");
        if (desktopShortcut) Shortcut(DesktopLink, TrayExe, ""); else if (File.Exists(DesktopLink)) File.Delete(DesktopLink);
        using (var registration = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            registration.SetValue("DisplayName", "Printly");
            registration.SetValue("DisplayVersion", Version);
            registration.SetValue("Publisher", "MiniTools.Team");
            registration.SetValue("InstallLocation", Target);
            registration.SetValue("DisplayIcon", TrayExe);
            registration.SetValue("UninstallString", $"\"{uninstaller}\" --uninstall");
            registration.SetValue("QuietUninstallString", $"\"{uninstaller}\" --uninstall --silent");
            registration.SetValue("NoModify", 1);
            registration.SetValue("NoRepair", 1);
            registration.SetValue("EstimatedSize", (int)(Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024));
        }
        // Start the tray as the signed-in user, not elevated: explorer.exe launches it with the user's normal token.
        if (startTray && HasDesktop()) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{TrayExe}\"") { UseShellExecute = false });
    }

    private static void Uninstall(Action<string> status)
    {
        status("Stopping Printly…");
        StopTrays();
        if (ServiceExists())
        {
            Sc($"stop {ServiceName}", allowFailure: true);
            WaitForServiceState("STOPPED", TimeSpan.FromSeconds(30));
            Sc($"delete {ServiceName}", allowFailure: true);
        }
        status("Removing firewall rules and shortcuts…");
        string remover = Path.Combine(Target, "remove-firewall.ps1");
        if (File.Exists(remover)) Run("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{remover}\"", allowFailure: true);
        using (var run = Registry.LocalMachine.CreateSubKey(RunKey)) run.DeleteValue("Printly", false);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
        foreach (var link in new[] { Path.Combine(CommonMenu, "Printly.lnk"), Path.Combine(CommonMenu, "Uninstall Printly.lnk"), DesktopLink })
            if (File.Exists(link)) File.Delete(link);
        if (Directory.Exists(CommonMenu) && !Directory.EnumerateFileSystemEntries(CommonMenu).Any()) Directory.Delete(CommonMenu);

        // This fixed folder is the only recursive removal target; wait until this uninstaller (inside it) exits.
        string escaped = Target.Replace("'", "''");
        string command = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Remove-Item -LiteralPath '{escaped}' -Recurse -Force";
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command))) { UseShellExecute = false, CreateNoWindow = true });
    }

    /// <summary>Printly 0.2 was a per-user tray app. Quit it, remove its autostart and shortcuts, and delete its folder.</summary>
    private static void RemoveLegacyPerUserApp()
    {
        foreach (var process in Process.GetProcessesByName("Printly"))
        {
            string? path;
            try { path = process.MainModule?.FileName; } catch { continue; }
            if (path is null || !path.StartsWith(LegacyApp, StringComparison.OrdinalIgnoreCase)) continue;
            try { Process.Start(new ProcessStartInfo(path, "--quit") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(5000); } catch { }
            if (!process.WaitForExit(8000)) { try { process.Kill(); process.WaitForExit(3000); } catch { } }
        }
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) run.DeleteValue("Printly", false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Printly", false);
        string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Printly");
        foreach (var link in new[] { Path.Combine(menu, "Printly.lnk"), Path.Combine(menu, "Uninstall Printly.lnk"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Printly.lnk") })
            try { if (File.Exists(link)) File.Delete(link); } catch (IOException) { }
        try { if (Directory.Exists(menu) && !Directory.EnumerateFileSystemEntries(menu).Any()) Directory.Delete(menu); } catch (IOException) { }
        try { if (Directory.Exists(LegacyApp)) Directory.Delete(LegacyApp, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Carries 0.2's shared printers and defaults (stored per user) into the service settings, once.</summary>
    private static void MigrateLegacySettings()
    {
        string target = Path.Combine(Data, "settings.json");
        string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Printly", "settings.json");
        if (File.Exists(target) || !File.Exists(legacy)) return;
        try
        {
            var old = JsonNode.Parse(File.ReadAllText(legacy))!.AsObject();
            var shared = old["SharedPrinters"]?.AsArray().Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            var names = new HashSet<string>(shared, StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { "PrinterPreferences", "DefaultQualities", "DefaultPaperSizes" })
                if (old[key] is JsonObject map) foreach (var pair in map) names.Add(pair.Key);
            var printers = new JsonArray();
            foreach (string name in names)
            {
                var prefs = old["PrinterPreferences"]?[name];
                string? paper = old["DefaultPaperSizes"]?[name]?.GetValue<string>();
                printers.Add(new JsonObject
                {
                    ["name"] = name,
                    ["shared"] = shared.Contains(name),
                    ["media"] = paper switch { "ISOA4" => "iso_a4_210x297mm", "ISOA5" => "iso_a5_148x210mm", "NorthAmericaLetter" => "na_letter_8.5x11in", "NorthAmericaLegal" => "na_legal_8.5x14in", "NorthAmerica4x6" => "na_index-4x6_4x6in", "NorthAmerica5x7" => "na_5x7_5x7in", _ => null },
                    ["copies"] = prefs?["Copies"]?.GetValue<int>() ?? 1,
                    ["colorMode"] = prefs?["ColorMode"]?.GetValue<string>(),
                    ["sides"] = prefs?["Sides"]?.GetValue<string>(),
                    ["quality"] = old["DefaultQualities"]?[name]?.GetValue<int>() ?? 4,
                });
            }
            var settings = new JsonObject { ["version"] = 1, ["sharingEnabled"] = true, ["printers"] = printers };
            File.WriteAllText(target, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException) { }
    }

    private static void StopTrays()
    {
        foreach (var process in Process.GetProcessesByName("PrintlyTray"))
            try { process.Kill(); process.WaitForExit(3000); } catch { }
        // Desktop helpers (scanning, driver-guided printing) use the service's program file and would keep it locked. The service itself is in session 0.
        foreach (var process in Process.GetProcessesByName("PrintlyService"))
            try { if (process.SessionId != 0) { process.Kill(); process.WaitForExit(3000); } } catch { }
    }

    private static bool ServiceExists() => Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), $"query {ServiceName}", allowFailure: true).ExitCode == 0;

    private static bool WaitForServiceState(string state, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var (code, output) = Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), $"query {ServiceName}", allowFailure: true);
            if (code != 0) return state == "STOPPED"; // service gone counts as stopped
            if (output.Contains(state, StringComparison.Ordinal)) return true;
            Thread.Sleep(500);
        }
        return false;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static void Sc(string arguments, bool allowFailure = false) => Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments, allowFailure);

    private static (int ExitCode, string Output) Run(string file, string arguments, bool allowFailure = false)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException($"Could not run {Path.GetFileName(file)}.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !allowFailure)
            throw new InvalidOperationException($"{Path.GetFileName(file)} {arguments.Split(' ')[0]} failed ({process.ExitCode}): {output.Trim()}");
        return (process.ExitCode, output);
    }

    private static void Shortcut(string path, string executable, string args)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = executable; link.Arguments = args; link.WorkingDirectory = Path.GetDirectoryName(executable); link.IconLocation = executable + ",0"; link.Save();
        System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
    }
}
