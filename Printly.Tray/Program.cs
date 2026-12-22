using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static Printly.Tray.Native;

namespace Printly.Tray;

internal static unsafe class Program
{
    private const uint TrayMessage = WM_APP + 1, StateReady = WM_APP + 2;
    private const int CmdSettings = 1, CmdStart = 2, CmdStop = 3, CmdRefresh = 4, CmdLogs = 5, CmdStartService = 6, CmdExit = 7, CmdSaved = 8, CmdPrinterBase = 100, CmdQueueBase = 300, CmdFlipBase = 500;
    private static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static nint window, icon;
    private static uint taskbarCreated;
    private static volatile ServiceState? state;
    private static int polling;
    private static readonly HashSet<string> seenJobs = [];
    private static bool primed;
    private static readonly List<string> menuPrinters = [];
    private static readonly HashSet<string> announcedFlips = [];
    private static TrayFlip? balloonFlip;

    [STAThread]
    private static int Main()
    {
        using var single = new Mutex(true, @"Local\Printly.Tray", out bool first);
        if (!first) { OpenSettings(); return 0; }

        nint instance = GetModuleHandle(0);
        fixed (char* className = "PrintlyTrayWindow")
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = instance, lpszClassName = className };
            if (RegisterClassEx(wc) == 0) return 1;
        }
        window = CreateWindowEx(0, "PrintlyTrayWindow", "Printly", 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, 0, instance, 0);
        if (window == 0) return 2;
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        string iconPath = Path.Combine(AppContext.BaseDirectory, "printly.ico");
        icon = File.Exists(iconPath) ? LoadImage(0, iconPath, IMAGE_ICON, GetSystemMetrics(49), GetSystemMetrics(50), LR_LOADFROMFILE) : 0;
        AddIcon();
        SetTimer(window, 1, 5000, 0);
        Poll();

        while (GetMessage(out var msg, 0, 0, 0) > 0) { TranslateMessage(msg); DispatchMessage(msg); }
        RemoveIcon();
        return 0;
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (msg == TrayMessage)
            {
                uint evt = (uint)(lParam & 0xFFFF);
                if (evt is NIN_BALLOONUSERCLICK && balloonFlip is { } clicked) { balloonFlip = null; AnswerFlip(clicked, true); }
                else if (evt is WM_LBUTTONDBLCLK) OpenSettings();
                else if (evt is WM_RBUTTONUP or WM_CONTEXTMENU or WM_LBUTTONUP or NIN_SELECT or NIN_KEYSELECT) ShowMenu();
                return 0;
            }
            if (msg == StateReady) { UpdateTooltipAndNotify(); return 0; }
            if (msg == WM_TIMER) { Poll(); return 0; }
            if (msg == taskbarCreated && taskbarCreated != 0) { AddIcon(); return 0; } // Explorer restarted
            if (msg == WM_DESTROY) { PostQuitMessage(0); return 0; }
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ---------- Notification icon ----------

    private static NOTIFYICONDATAW IconData(uint flags)
    {
        var data = new NOTIFYICONDATAW { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = window, uID = 1, uFlags = flags, uCallbackMessage = TrayMessage, hIcon = icon, uVersion = 4 };
        Copy(Tooltip(), data.szTip, 128);
        return data;
    }

    private static void AddIcon()
    {
        var data = IconData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_ADD, ref data);
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    private static void RemoveIcon() { var data = IconData(0); Shell_NotifyIcon(NIM_DELETE, ref data); }

    private static string Tooltip()
    {
        var s = state;
        if (s is null) return "Printly";
        if (!s.Reachable) return "Printly: service not running";
        if (s.Error is not null) return "Printly: problem, open settings";
        if (!s.SharingEnabled) return "Printly: sharing is off";
        int shared = s.Printers.Count(p => p.Shared);
        return s.Running ? $"Printly: sharing {shared} printer{(shared == 1 ? "" : "s")}" : "Printly: waiting for a printer";
    }

    private static void Balloon(string title, string text, uint kind)
    {
        var data = IconData(NIF_INFO);
        Copy(title, data.szInfoTitle, 64);
        Copy(text, data.szInfo, 256);
        data.dwInfoFlags = kind;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private static void UpdateTooltipAndNotify()
    {
        var data = IconData(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
        var s = state;
        if (s is null || !s.Reachable) return;
        foreach (var job in s.Jobs)
        {
            // A job is announced as sent first; this comes later, once, if it gets stuck in the print queue.
            if (job.State.StartsWith("Not printed yet", StringComparison.Ordinal) && seenJobs.Add(job.Key + "|stuck") && primed)
                Balloon("Not printed yet", $"{job.Name} on {job.Printer}: {job.State[16..].Trim()}", NIIF_ERROR);
            bool finished = job.State.StartsWith("Sent", StringComparison.Ordinal) || job.State.StartsWith("Printed", StringComparison.Ordinal) || job.State.StartsWith("Failed", StringComparison.Ordinal);
            if (!finished || !seenJobs.Add(job.Key)) continue;
            if (!primed) continue;
            if (job.State.StartsWith("Failed", StringComparison.Ordinal)) Balloon("Printing failed", $"{job.Name} on {job.Printer}: {job.State[7..].Trim()}", NIIF_ERROR);
            else Balloon("Printed", $"{job.Name} was sent to {job.Printer}.", NIIF_INFO);
        }
        primed = true;
        // A dialog that stays open after the job was answered elsewhere (phone, settings page) is closed for the owner.
        if (askingFlip is { } asking && !s.Flips.Any(f => f.Code == asking.Code)) CloseFlipDialog();
        foreach (var flip in s.Flips)
        {
            if (!announcedFlips.Add(flip.Code)) continue;
            balloonFlip = flip;
            Balloon("Flip the pages", $"The fronts of {flip.Name} are printed. Turn the stack over, put it back in the tray, then click here to print the backs.", NIIF_INFO);
            // Notifications can be switched off or hidden by Focus, so also show the flip page (with its picture) on screen,
            // or at least a window that comes to the front.
            if (!OpenFlipPage(s) && askingFlip is null) AskFlip(flip);
        }
        foreach (string id in s.Handoffs)
            if (startedHandoffs.Add(id)) StartDesktopPrint(id);
        if (s.ScanWaiting && scanHelper is not { HasExited: false }) { scanHelper?.Dispose(); scanHelper = StartService("--scan-helper"); }
    }

    private static readonly HashSet<string> startedHandoffs = [];
    private static Process? scanHelper;

    /// <summary>
    /// Prints a job the service handed over, from this desktop, so the printer driver's own windows (such as HP's
    /// two-sided flip guide) appear here. The service exe does the printing; it claims the job itself, so only one
    /// signed-in user's helper prints it.
    /// </summary>
    private static void StartDesktopPrint(string id)
    {
        if (id.Length is 0 or > 64 || !id.All(char.IsAsciiLetterOrDigit)) return;
        StartService("--print-handoff", id)?.Dispose();
    }

    /// <summary>Runs the service program as the signed-in user, for work Windows only allows on the desktop.</summary>
    private static Process? StartService(params string[] arguments)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "PrintlyService.exe");
        if (!File.Exists(exe)) return null;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            return Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { Debug.WriteLine(ex); return null; }
    }

    private static bool OpenFlipPage(ServiceState s) =>
        s.IppPort > 0 && ShellExecute(0, "open", $"http://localhost:{s.IppPort}/flip", null, null, SW_SHOWNORMAL) > 32;

    private const string FlipDialogTitle = "Printly: flip the pages";
    private static TrayFlip? askingFlip;
    private static bool flipDialogClosedByUs;

    private static void AskFlip(TrayFlip flip)
    {
        askingFlip = flip;
        flipDialogClosedByUs = false;
        int answer;
        try
        {
            // No owner window: the tray's own window is message-only and can't bring a dialog to the front.
            answer = MessageBox(0, $"The front sides of \"{flip.Name}\" are printed on {flip.Printer}.\n\n1. Take the printed stack out without changing its order.\n2. Turn it over and put it back in the paper tray.\n3. Click OK to print the back sides.\n\nClick Cancel to skip the back sides.",
                FlipDialogTitle, MB_OKCANCEL | MB_ICONQUESTION | MB_SETFOREGROUND | MB_TOPMOST);
        }
        finally { askingFlip = null; }
        if (flipDialogClosedByUs || answer == 0) return;
        AnswerFlip(flip, answer == IDOK);
    }

    private static void CloseFlipDialog()
    {
        nint dialog = FindWindow("#32770", FlipDialogTitle);
        if (dialog == 0) return;
        flipDialogClosedByUs = true;
        PostMessage(dialog, WM_CLOSE, 0, 0);
    }

    /// <summary>The menu item and the notification are already a deliberate "Continue", so they answer straight away.</summary>
    private static void AnswerFlip(TrayFlip flip, bool proceed)
    {
        Post("/api/flip", JsonSerializer.Serialize(new FlipAnswer(flip.Code, proceed), TrayJson.Default.FlipAnswer));
        if (askingFlip?.Code == flip.Code) CloseFlipDialog();
        Poll();
    }

    // ---------- Menu ----------

    private static void ShowMenu()
    {
        var fresh = Fetch(); // short, so the menu reflects the current state
        state = fresh;
        nint menu = CreatePopupMenu();
        try
        {
            menuPrinters.Clear();
            if (!fresh.Reachable)
            {
                AppendMenu(menu, MF_STRING | MF_GRAYED, 0, "Printly service is not running");
                AppendMenu(menu, MF_STRING | MF_DEFAULT, CmdStartService, "Start Printly service…");
            }
            else
            {
                AppendMenu(menu, MF_STRING | MF_GRAYED, 0, Tooltip());
                AppendMenu(menu, MF_SEPARATOR, 0, null);
                for (int i = 0; i < fresh.Flips.Count; i++)
                    AppendMenu(menu, MF_STRING, CmdFlipBase + i, Escape($"Continue two-sided (alpha): {fresh.Flips[i].Name}"));
                if (fresh.Flips.Count > 0) AppendMenu(menu, MF_SEPARATOR, 0, null);
                AppendMenu(menu, MF_STRING | MF_DEFAULT, CmdSettings, "Open settings");
                AppendMenu(menu, MF_STRING, fresh.SharingEnabled ? CmdStop : CmdStart, fresh.SharingEnabled ? "Stop sharing" : "Start sharing");
                nint printers = CreatePopupMenu();
                foreach (var printer in fresh.Printers)
                {
                    menuPrinters.Add(printer.Name);
                    AppendMenu(printers, MF_STRING | (printer.Shared ? MF_CHECKED : 0), CmdPrinterBase + menuPrinters.Count - 1, Escape(printer.Name));
                }
                if (fresh.Printers.Count == 0) AppendMenu(printers, MF_STRING | MF_GRAYED, 0, "No printers found");
                AppendMenu(menu, MF_POPUP, printers, "Shared printers");
                nint queues = CreatePopupMenu();
                for (int i = 0; i < menuPrinters.Count; i++) AppendMenu(queues, MF_STRING, CmdQueueBase + i, Escape(menuPrinters[i]));
                if (menuPrinters.Count == 0) AppendMenu(queues, MF_STRING | MF_GRAYED, 0, "No printers found");
                AppendMenu(menu, MF_POPUP, queues, "Open print queue");
                if (fresh.SaveFolder is { Length: > 0 }) AppendMenu(menu, MF_STRING, CmdSaved, "Open saved PDFs");
                AppendMenu(menu, MF_STRING, CmdRefresh, "Refresh printers");
            }
            AppendMenu(menu, MF_STRING, CmdLogs, "Open log folder");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING | MF_GRAYED, 0, $"Printly {typeof(Program).Assembly.GetName().Version?.ToString(3)} by MiniTools.Team");
            AppendMenu(menu, MF_STRING, CmdExit, "Exit (sharing keeps running)");

            GetCursorPos(out var point);
            SetForegroundWindow(window);
            int command = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, point.X, point.Y, window, 0);
            Run(command);
        }
        finally { DestroyMenu(menu); }
    }

    private static string Escape(string text) => text.Replace("&", "&&", StringComparison.Ordinal);

    private static void Run(int command)
    {
        switch (command)
        {
            case CmdSettings: OpenSettings(); break;
            case CmdStart: Post("/api/sharing", "{\"enabled\":true}"); break;
            case CmdStop: Post("/api/sharing", "{\"enabled\":false}"); break;
            case CmdRefresh: Post("/api/refresh", "{}"); break;
            case CmdLogs: ShellExecute(0, "open", DataDirectory, null, null, SW_SHOWNORMAL); break;
            case CmdStartService: ShellExecute(0, "runas", Path.Combine(Environment.SystemDirectory, "sc.exe"), "start Printly", null, 0); break;
            case CmdExit: RemoveIcon(); PostQuitMessage(0); break;
            case CmdSaved when state?.SaveFolder is { Length: > 0 } folder:
                Directory.CreateDirectory(folder);
                ShellExecute(0, "open", folder, null, null, SW_SHOWNORMAL);
                break;
            case >= CmdFlipBase when state is { } current && command - CmdFlipBase < current.Flips.Count:
                AnswerFlip(current.Flips[command - CmdFlipBase], true);
                break;
            case >= CmdQueueBase and < CmdFlipBase when command - CmdQueueBase < menuPrinters.Count:
                // The standard Windows queue window: see, pause or cancel jobs for this printer.
                ShellExecute(0, "open", Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                    "printui.dll,PrintUIEntry /o /n \"" + menuPrinters[command - CmdQueueBase].Replace("\"", "", StringComparison.Ordinal) + "\"", null, SW_SHOWNORMAL);
                break;
            case >= CmdPrinterBase and < CmdQueueBase when command - CmdPrinterBase < menuPrinters.Count:
                string name = menuPrinters[command - CmdPrinterBase];
                bool shared = state?.Printers.FirstOrDefault(p => p.Name == name)?.Shared ?? false;
                Post("/api/printer", JsonSerializer.Serialize(new PrinterToggle(name, !shared), TrayJson.Default.PrinterToggle));
                break;
        }
        if (command != 0) { Thread.Sleep(150); Poll(); }
    }

    private static void OpenSettings()
    {
        var endpoint = Endpoint();
        if (endpoint is null) { MessageBox(0, "The Printly service is not running. Right-click the Printly icon and choose Start Printly service.", "Printly", MB_OK | MB_ICONWARNING); return; }
        ShellExecute(0, "open", $"http://127.0.0.1:{endpoint.Value.Port}/#token={endpoint.Value.Token}", null, null, SW_SHOWNORMAL);
    }

    // ---------- Service API ----------

    private static (int Port, string Token)? Endpoint()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DataDirectory, "admin.json")));
            return (doc.RootElement.GetProperty("port").GetInt32(), doc.RootElement.GetProperty("token").GetString() ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private static void Poll()
    {
        if (Interlocked.Exchange(ref polling, 1) == 1) return;
        Task.Run(() =>
        {
            try { state = Fetch(); PostMessage(window, StateReady, 0, 0); }
            finally { Volatile.Write(ref polling, 0); }
        });
    }

    private static ServiceState Fetch()
    {
        var endpoint = Endpoint();
        if (endpoint is null) return ServiceState.Unreachable;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{endpoint.Value.Port}/api/state");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Value.Token);
            request.Headers.Add("X-Printly-Client", "tray");
            using var response = Http.Send(request);
            if (!response.IsSuccessStatusCode) return ServiceState.Unreachable;
            using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
            return ServiceState.From(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or KeyNotFoundException or InvalidOperationException)
        {
            return ServiceState.Unreachable;
        }
    }

    private static void Post(string path, string json)
    {
        var endpoint = Endpoint();
        if (endpoint is null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{endpoint.Value.Port}{path}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Value.Token);
            using var response = Http.Send(request);
            if (!response.IsSuccessStatusCode)
                MessageBox(0, new StreamReader(response.Content.ReadAsStream()).ReadToEnd(), "Printly", MB_OK | MB_ICONWARNING);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            MessageBox(0, "Printly could not reach its service: " + ex.Message, "Printly", MB_OK | MB_ICONWARNING);
        }
    }
}

internal sealed record PrinterToggle(string Name, bool Shared);
internal sealed record FlipAnswer(string Code, bool Proceed);
internal sealed record TrayFlip(string Code, string Name, string Printer);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(PrinterToggle))]
[System.Text.Json.Serialization.JsonSerializable(typeof(FlipAnswer))]
internal sealed partial class TrayJson : System.Text.Json.Serialization.JsonSerializerContext;

internal sealed record TrayPrinter(string Name, bool Shared);
internal sealed record TrayJob(string Key, string Name, string Printer, string State);

internal sealed record ServiceState(bool Reachable, bool SharingEnabled, bool Running, string? Error, IReadOnlyList<TrayPrinter> Printers, IReadOnlyList<TrayJob> Jobs, string? SaveFolder = null, IReadOnlyList<TrayFlip>? PendingFlips = null, int IppPort = 0, IReadOnlyList<string>? PendingHandoffs = null, bool ScanWaiting = false)
{
    public IReadOnlyList<string> Handoffs => PendingHandoffs ?? [];
    public IReadOnlyList<TrayFlip> Flips => PendingFlips ?? [];
    public static ServiceState Unreachable { get; } = new(false, false, false, null, [], []);

    public static ServiceState From(JsonElement root) => new(
        true,
        root.GetProperty("sharingEnabled").GetBoolean(),
        root.GetProperty("running").GetBoolean(),
        root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
        root.GetProperty("printers").EnumerateArray().Select(p => new TrayPrinter(p.GetProperty("name").GetString() ?? "", p.GetProperty("shared").GetBoolean())).ToList(),
        root.GetProperty("jobs").EnumerateArray().Select(j => new TrayJob(
            j.GetProperty("printer").GetString() + "#" + j.GetProperty("id").GetInt32(),
            j.GetProperty("name").GetString() ?? "", j.GetProperty("printer").GetString() ?? "", j.GetProperty("state").GetString() ?? "")).ToList(),
        root.TryGetProperty("saveFolder", out var f) && f.ValueKind == JsonValueKind.Object && f.GetProperty("enabled").GetBoolean() ? f.GetProperty("folder").GetString() : null,
        root.TryGetProperty("flips", out var flips) && flips.ValueKind == JsonValueKind.Array
            ? flips.EnumerateArray().Select(x => new TrayFlip(x.GetProperty("code").GetString() ?? "", x.GetProperty("name").GetString() ?? "", x.GetProperty("printer").GetString() ?? "")).ToList()
            : null,
        root.TryGetProperty("port", out var port) && port.ValueKind == JsonValueKind.Number ? port.GetInt32() : 0,
        root.TryGetProperty("handoffs", out var handoffs) && handoffs.ValueKind == JsonValueKind.Array
            ? handoffs.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : null,
        root.TryGetProperty("scanWaiting", out var scan) && scan.ValueKind == JsonValueKind.True);
}
