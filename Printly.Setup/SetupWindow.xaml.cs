using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
namespace Printly.Setup;
public partial class SetupWindow : Window
{
    private readonly string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Printly");
    private bool finished;
    private bool busy;
    private bool uninstall = Environment.GetCommandLineArgs().Contains("--uninstall");
    public SetupWindow()
    {
        InitializeComponent();
        if (uninstall) { Heading.Text = "Remove Printly"; Description.Text = "This removes Printly, its startup entry, shortcuts, and firewall rules. Your saved printer preferences are kept."; Options.Visibility = Visibility.Collapsed; InstallButton.Content = "Uninstall Printly"; }
        else Status.Text = "Installs for your Windows account. Windows asks once to allow local printing through the firewall.";
        Closing += (_, e) => { if (busy) e.Cancel = true; };
        if (Environment.GetCommandLineArgs().Contains("--install")) Loaded += (_, _) => Install_Click(this, new RoutedEventArgs());
    }
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (finished) { Close(); return; }
        busy = true; InstallButton.IsEnabled = false;
        try
        {
            Status.Text = "Closing the running bridge…";
            foreach (var process in Process.GetProcessesByName("Printly"))
            {
                string? path; try { path = process.MainModule?.FileName; } catch { continue; }
                if (path != Path.Combine(target, "Printly.exe")) throw new InvalidOperationException("Quit the portable Printly app from its system tray, then try again.");
                using var signal = Process.Start(new ProcessStartInfo(path, "--quit") { UseShellExecute = false, CreateNoWindow = true });
                if (!await Task.Run(() => process.WaitForExit(8000))) throw new IOException("Printly is still running. Quit it from its system tray first.");
            }
            if (uninstall) { await UninstallAsync(); return; }
            Status.Text = "Installing Printly…";
            await Task.Run(() => {
                Directory.CreateDirectory(target);
                using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("Printly.Payload.zip") ?? throw new IOException("Installer payload is missing.");
                using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
                zip.ExtractToDirectory(target, overwriteFiles: true);
                string source = Environment.ProcessPath!;
                string uninstaller = Path.Combine(target, "Uninstall.exe");
                if (!source.Equals(uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(source, uninstaller, true);
            });
            using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (StartupOption.IsChecked == true) run.SetValue("Printly", $"\"{target}\\Printly.exe\" --start --background");
                else run.DeleteValue("Printly", false);
            }
            string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Printly"); Directory.CreateDirectory(menu);
            Shortcut(Path.Combine(menu, "Printly.lnk"), Path.Combine(target, "Printly.exe"), "");
            Shortcut(Path.Combine(menu, "Uninstall Printly.lnk"), Path.Combine(target, "Uninstall.exe"), "--uninstall");
            if (DesktopOption.IsChecked == true) Shortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Printly.lnk"), Path.Combine(target, "Printly.exe"), "");
            using (var registration = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Printly"))
            {
                registration.SetValue("DisplayName", "Printly"); registration.SetValue("DisplayVersion", "0.2.0"); registration.SetValue("Publisher", "Printly contributors"); registration.SetValue("InstallLocation", target);
                registration.SetValue("DisplayIcon", Path.Combine(target, "Printly.exe")); registration.SetValue("UninstallString", $"\"{target}\\Uninstall.exe\" --uninstall"); registration.SetValue("NoModify", 1); registration.SetValue("NoRepair", 1);
            }
            Status.Text = "Allow local printing in the Windows permission prompt…";
            bool firewall = await FirewallAsync("install-firewall.ps1", $"-ProgramPath \"{target}\\Printly.exe\" -AllPorts");
            Heading.Text = "You’re ready to print."; Description.Text = "Select your Windows printer in Printly, then find it in the print menu on your iPhone or iPad.";
            Status.Text = firewall ? "Installed. Firewall ready. Printly will keep sharing from your system tray." : "Installed. Firewall permission was declined or failed; use Allow local printing inside Printly to finish.";
            Options.Visibility = Visibility.Collapsed;
            Process.Start(new ProcessStartInfo(Path.Combine(target, "Printly.exe"), "--start") { UseShellExecute = true });
            finished = true; InstallButton.Content = "Done";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { busy = false; InstallButton.IsEnabled = true; }
    }
    private async Task<bool> FirewallAsync(string script, string args)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(target, script)}\" {args}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (process is null) return false;
            await process.WaitForExitAsync(); return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
    private async Task UninstallAsync()
    {
        Status.Text = "Removing firewall rules…";
        if (!await FirewallAsync("remove-firewall.ps1", "")) throw new IOException("Firewall removal was not approved or failed. Nothing has been uninstalled; retry when ready.");
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) run.DeleteValue("Printly", false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Printly", false);
        string menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Printly");
        foreach (var link in new[] { Path.Combine(menu, "Printly.lnk"), Path.Combine(menu, "Uninstall Printly.lnk"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Printly.lnk") }) if (File.Exists(link)) File.Delete(link);
        if (Directory.Exists(menu) && !Directory.EnumerateFileSystemEntries(menu).Any()) Directory.Delete(menu);
        // This fixed app directory is the only recursive removal target. Wait for
        // this uninstaller to exit before removing its own executable.
        string escaped = target.Replace("'", "''");
        string command = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Remove-Item -LiteralPath '{escaped}' -Recurse -Force";
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command))) { UseShellExecute = false, CreateNoWindow = true });
        CloseAfterUninstall();
    }
    private void CloseAfterUninstall() { busy = false; Close(); }
    private static void Shortcut(string path, string executable, string args)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(path); link.TargetPath = executable; link.Arguments = args; link.WorkingDirectory = Path.GetDirectoryName(executable); link.IconLocation = executable + ",0"; link.Save();
        System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
    }
}
