using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace Printly;

public partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private bool exiting;
    private void InitializeDesktopExperience()
    {
        ThemePicker.SelectedIndex = settings.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        BackgroundToggle.IsChecked = settings.CloseToTray;
        using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            StartupToggle.IsChecked = run?.GetValue("Printly") is string;
        AutoShareToggle.IsChecked = settings.AutoStartSharing;
        AccentPicker.SelectedIndex = settings.Accent switch { "Ocean" => 1, "Mint" => 2, "Rose" => 3, _ => 0 };
        ApplyTheme();
        tray = new Forms.NotifyIcon { Text = "Printly · AirPrint for Windows", Visible = true };
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/printly.ico"));
        if (resource is not null) { using var input = resource.Stream; tray.Icon = new System.Drawing.Icon(input); }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Printly", null, (_, _) => Dispatcher.Invoke(Reveal));
        menu.Items.Add("Start sharing", null, (_, _) => Dispatcher.Invoke(StartService));
        menu.Items.Add("Stop sharing", null, (_, _) => Dispatcher.InvokeAsync(async () => await StopServiceAsync()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Printly", null, (_, _) => Dispatcher.InvokeAsync(async () => await QuitAsync()));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(Reveal);
        Closing += OnWindowClosing;
        SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;
        if (Environment.GetCommandLineArgs().Contains("--background")) Loaded += (_, _) => Hide();
    }
    internal void Reveal() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        if (settings.CloseToTray) Hide();
        else _ = QuitAsync();
    }
    internal async Task QuitAsync()
    {
        exiting = true;
        SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
        tray?.Dispose();
        await StopServiceAsync();
        System.Windows.Application.Current.Shutdown();
    }
    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized) return;
        settings.Theme = (ThemePicker.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "System";
        ApplyTheme();
        SettingsStore.Save(settings);
    }
    private void Background_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        settings.CloseToTray = BackgroundToggle.IsChecked == true;
        SettingsStore.Save(settings);
    }
    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (StartupToggle.IsChecked == true) run.SetValue("Printly", $"\"{Environment.ProcessPath}\" --start --background");
            else run.DeleteValue("Printly", false);
        }
        catch (Exception ex) { SetStatus("Could not update startup: " + ex.Message, false); }
    }
    private void AutoShare_Changed(object sender, RoutedEventArgs e) { if (!initialized) return; settings.AutoStartSharing = AutoShareToggle.IsChecked == true; SettingsStore.Save(settings); }
    private void Accent_Changed(object sender, SelectionChangedEventArgs e) { if (!initialized) return; settings.Accent = (AccentPicker.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Violet"; ApplyTheme(); SettingsStore.Save(settings); }
    private void OnSystemThemeChanged(object sender, UserPreferenceChangedEventArgs e) => Dispatcher.BeginInvoke(ApplyTheme);
    private void ApplyTheme()
    {
        bool dark = settings.Theme == "Dark";
        if (settings.Theme == "System")
        {
            using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = personalize?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        var colors = new Dictionary<string, string> {
            ["Page"] = dark ? "#11131D" : "#F3F5FA", ["Surface"] = dark ? "#1B1E2D" : "#FFFFFF",
            ["Text"] = dark ? "#EEF0FA" : "#172033", ["Muted"] = dark ? "#A5AEC5" : "#68738A",
            ["Line"] = dark ? "#30364B" : "#E9ECF2", ["Subtle"] = dark ? "#222739" : "#F7F8FC",
            ["Tint"] = dark ? "#323057" : "#EEF0FF", ["AccentText"] = dark ? "#C5BEFF" : "#4D4FCC",
            ["SuccessBg"] = dark ? "#193B34" : "#EDF7F2", ["SuccessText"] = dark ? "#7DE5BA" : "#24674C"
        };
        colors["Accent"] = settings.Accent switch { "Ocean" => "#2869C7", "Mint" => "#117D6B", "Rose" => "#B23D70", _ => "#6257E8" };
        foreach (var color in colors) Resources[color.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color.Value));
    }
}
