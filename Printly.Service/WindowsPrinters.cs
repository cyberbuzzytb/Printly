using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Printly.Core;
using Printly.Host;
using Printly.Service.Native;

namespace Printly.Service;

/// <summary>Windows: winspool discovery and GDI printing.</summary>
internal sealed class WindowsPlatform : IPrinterPlatform
{
    public string Name => "Windows";
    public IReadOnlyList<int> IppPorts => IppHttpServer.DefaultPorts;
    public Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token) => Task.Run(() => WindowsPrinters.Enumerate(log), token);
    public IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) => new GdiPrintSink(lookup, spoolDirectory, log);
    public IScannerBackend CreateScanner(string spoolDirectory, Action<string> log) => new WiaScanner(spoolDirectory, log);
}

/// <summary>Reads Windows queues through winspool. Safe to call from a service (no System.Printing/WPF).</summary>
internal static class WindowsPrinters
{
    public static List<PlatformPrinter> Enumerate(Action<string>? log = null)
    {
        var result = new List<PlatformPrinter>();
        int flags = Winspool.PRINTER_ENUM_LOCAL | Winspool.PRINTER_ENUM_CONNECTIONS;
        Winspool.EnumPrinters(flags, null, 2, 0, 0, out int needed, out _);
        if (needed <= 0) return result;
        nint buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!Winspool.EnumPrinters(flags, null, 2, buffer, needed, out _, out int count))
            {
                log?.Invoke($"PRINTERS enum failed error={Marshal.GetLastPInvokeError()}");
                return result;
            }
            int size = Marshal.SizeOf<Winspool.PRINTER_INFO_2>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<Winspool.PRINTER_INFO_2>(buffer + i * size);
                string name = Marshal.PtrToStringUni(info.pPrinterName) ?? "";
                if (name.Length == 0) continue;
                try { result.Add(Describe(name, info)); }
                catch (Exception ex) { log?.Invoke($"PRINTERS describe '{name}' failed: {ex.Message}"); }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static PlatformPrinter Describe(string name, Winspool.PRINTER_INFO_2 info)
    {
        string port = Marshal.PtrToStringUni(info.pPortName) ?? "";
        bool color = Winspool.DeviceCapabilities(name, port, Winspool.DC_COLORDEVICE, 0, 0) == 1;
        bool duplex = Winspool.DeviceCapabilities(name, port, Winspool.DC_DUPLEX, 0, 0) == 1;
        var papers = PaperMap(name, port);
        string defaultMedia = MediaCatalog.FallbackPwg;
        if (info.pDevMode != 0)
        {
            short defaultPaper = Marshal.ReadInt16(info.pDevMode, DevMode.PaperSize);
            var match = papers.FirstOrDefault(p => p.Value == defaultPaper);
            if (match.Key is not null) defaultMedia = match.Key;
            else if (papers.Count > 0) defaultMedia = papers.Keys.First();
        }
        string driver = Marshal.PtrToStringUni(info.pDriverName) ?? "Windows driver";
        return new PlatformPrinter(
            name,
            driver,
            Marshal.PtrToStringUni(info.pLocation) ?? "",
            StatusText(info.Status),
            color,
            duplex,
            IsVirtual(name, driver, port),
            (info.Attributes & Winspool.PRINTER_ATTRIBUTE_NETWORK) != 0 && (info.Attributes & Winspool.PRINTER_ATTRIBUTE_LOCAL) == 0,
            papers.Keys.ToArray(),
            defaultMedia)
        {
            Native = papers,
            DriverFlipGuide = !IsVirtual(name, driver, port) && DriverGuides.HasFlipGuide(name, driver),
            DriverAdvice = IsVirtual(name, driver, port) ? null : DriverGuides.Advice(driver),
        };
    }

    /// <summary>Maps each catalog size the driver offers to the driver's DMPAPER id, matched by physical size.</summary>
    private static Dictionary<string, short> PaperMap(string name, string port)
    {
        var map = new Dictionary<string, short>(StringComparer.Ordinal);
        var own = new List<(string Pwg, short Id)>();
        int count = Winspool.DeviceCapabilities(name, port, Winspool.DC_PAPERS, 0, 0);
        if (count <= 0 || count > 4096) return map;
        nint ids = Marshal.AllocHGlobal(count * 2);
        nint sizes = Marshal.AllocHGlobal(count * 8);
        try
        {
            if (Winspool.DeviceCapabilities(name, port, Winspool.DC_PAPERS, ids, 0) != count) return map;
            if (Winspool.DeviceCapabilities(name, port, Winspool.DC_PAPERSIZE, sizes, 0) != count) return map;
            for (int i = 0; i < count; i++)
            {
                short id = Marshal.ReadInt16(ids, i * 2);
                int widthTenthsMm = Marshal.ReadInt32(sizes, i * 8), heightTenthsMm = Marshal.ReadInt32(sizes, i * 8 + 4);
                var media = MediaCatalog.FindByDimensions(widthTenthsMm * 10, heightTenthsMm * 10);
                if (media is not null) map.TryAdd(media.Pwg, id);
                else if (widthTenthsMm is >= 50 and <= 20_000 && heightTenthsMm is >= 50 and <= 20_000) own.Add((MediaCatalog.Custom(widthTenthsMm * 10, heightTenthsMm * 10).Pwg, id));
            }
            // Label and receipt printers: offer the driver's own sizes, since few or none are well known.
            if (map.Count < MediaCatalog.FewKnownSizes)
                foreach (var (pwg, id) in own.Take(MediaCatalog.MaxOwnSizes)) map.TryAdd(pwg, id);
        }
        finally { Marshal.FreeHGlobal(ids); Marshal.FreeHGlobal(sizes); }
        return map;
    }

    private static string StatusText(uint status)
    {
        if ((status & Winspool.PRINTER_STATUS_OFFLINE) != 0) return "Offline";
        if ((status & Winspool.PRINTER_STATUS_PAUSED) != 0) return "Paused";
        if ((status & Winspool.PRINTER_STATUS_PAPER_JAM) != 0) return "Paper jam";
        if ((status & Winspool.PRINTER_STATUS_PAPER_OUT) != 0) return "Out of paper";
        if ((status & Winspool.PRINTER_STATUS_DOOR_OPEN) != 0) return "Door open";
        if ((status & Winspool.PRINTER_STATUS_NO_TONER) != 0) return "Out of ink or toner";
        if ((status & Winspool.PRINTER_STATUS_TONER_LOW) != 0) return "Ink or toner low";
        if ((status & Winspool.PRINTER_STATUS_ERROR) != 0) return "Error";
        return "Ready";
    }

    private static bool IsVirtual(string name, string driver, string port)
    {
        string n = (name + " " + driver).ToLowerInvariant();
        return n.Contains("print to pdf") || n.Contains("onenote") || n.Contains("xps") || n.Contains("fax") || n.Contains("send to")
            || n.Contains("document writer") || port.Equals("PORTPROMPT:", StringComparison.OrdinalIgnoreCase) || port.Equals("nul:", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>DEVMODEW field offsets (wingdi.h) and flags used to apply a job ticket.</summary>
internal static class DevMode
{
    public const int Fields = 72, Orientation = 76, PaperSize = 78, PaperLength = 80, PaperWidth = 82, Copies = 86, PrintQuality = 90, Color = 92, Duplex = 94, Collate = 100;
    public const uint DM_ORIENTATION = 0x1, DM_PAPERSIZE = 0x2, DM_PAPERLENGTH = 0x4, DM_PAPERWIDTH = 0x8, DM_COPIES = 0x100, DM_PRINTQUALITY = 0x400, DM_COLOR = 0x800, DM_DUPLEX = 0x1000, DM_COLLATE = 0x8000;

    /// <summary>Returns a driver-validated DEVMODE for the job, or 0 when the driver gives none. Caller frees with Marshal.FreeHGlobal.</summary>
    public static nint ForJob(string printer, PrintOptions options, IReadOnlyDictionary<string, short> paperIds, bool landscape, bool driverCopies)
    {
        if (!Winspool.OpenPrinter(printer, out nint handle, 0)) return 0;
        try
        {
            int size = Winspool.DocumentProperties(0, handle, printer, 0, 0, 0);
            if (size <= 0) return 0;
            nint devMode = Marshal.AllocHGlobal(size);
            if (Winspool.DocumentProperties(0, handle, printer, devMode, 0, Winspool.DM_OUT_BUFFER) < 0) { Marshal.FreeHGlobal(devMode); return 0; }

            uint fields = 0;
            Write(devMode, Orientation, (short)(landscape ? 2 : 1)); fields |= DM_ORIENTATION;
            if (paperIds.TryGetValue(options.Media, out short paper)) { Write(devMode, PaperSize, paper); fields |= DM_PAPERSIZE; }
            else if (paperIds.Count > 0 && MediaCatalog.Find(options.Media) is { } own)
            {
                // A size the owner added: DMPAPER_USER with explicit dimensions in tenths of a millimetre.
                Write(devMode, PaperSize, 256);
                Write(devMode, PaperWidth, (short)Math.Round(own.WidthHundredthsMm / 10.0));
                Write(devMode, PaperLength, (short)Math.Round(own.HeightHundredthsMm / 10.0));
                fields |= DM_PAPERSIZE | DM_PAPERWIDTH | DM_PAPERLENGTH;
            }
            Write(devMode, Copies, (short)(driverCopies ? Math.Clamp(options.Copies, 1, 99) : 1)); fields |= DM_COPIES;
            Write(devMode, Collate, 1); fields |= DM_COLLATE;
            Write(devMode, Color, (short)(options.ColorMode == "color" ? 2 : 1)); fields |= DM_COLOR;
            Write(devMode, Duplex, options.Sides switch { "two-sided-long-edge" => (short)2, "two-sided-short-edge" => (short)3, _ => (short)1 }); fields |= DM_DUPLEX;
            // DMRES_DRAFT = -1, DMRES_MEDIUM = -3, DMRES_HIGH = -4
            Write(devMode, PrintQuality, options.Quality switch { 3 => (short)-1, 5 => (short)-4, _ => (short)-3 }); fields |= DM_PRINTQUALITY;
            uint existing = (uint)Marshal.ReadInt32(devMode, Fields);
            Marshal.WriteInt32(devMode, Fields, (int)(existing | fields));

            // Let the driver merge and validate our changes (it may drop unsupported values).
            nint merged = Marshal.AllocHGlobal(size);
            if (Winspool.DocumentProperties(0, handle, printer, merged, devMode, Winspool.DM_IN_BUFFER | Winspool.DM_OUT_BUFFER) < 0)
            {
                Marshal.FreeHGlobal(merged);
                return devMode;
            }
            Marshal.FreeHGlobal(devMode);
            return merged;
        }
        finally { Winspool.ClosePrinter(handle); }
    }

    private static void Write(nint devMode, int offset, short value) => Marshal.WriteInt16(devMode, offset, value);

    internal static short Read(ReadOnlySpan<byte> devMode, int offset) => BinaryPrimitives.ReadInt16LittleEndian(devMode[offset..]);
}
