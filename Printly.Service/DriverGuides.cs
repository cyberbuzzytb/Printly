using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Printly.Service.Native;

namespace Printly.Service;

/// <summary>What Printly can tell about a queue's driver: generic drivers, and drivers with their own two-sided guide.</summary>
internal static class DriverGuides
{
    private static readonly ConcurrentDictionary<string, bool> FlipGuideByDriver = new(StringComparer.OrdinalIgnoreCase);

    // Words drivers use in their feature files for "print on both sides by hand" (HP: JobHPPrintOnBothSidesManually, ManualDuplex).
    private static readonly string[] ManualDuplexWords = ["BothSidesManually", "ManualDuplex", "Manual Duplex", "ManualDuplexing"];

    private static readonly string[] GenericDrivers =
    [
        "Microsoft IPP Class Driver", "Microsoft PCL6 Class Driver", "Microsoft PS Class Driver", "Microsoft XPS Class Driver",
        "Generic / Text Only", "Microsoft enhanced Point and Print compatibility driver", "Mopria",
    ];

    public static string? Advice(string driver) =>
        GenericDrivers.Any(g => driver.StartsWith(g, StringComparison.OrdinalIgnoreCase))
            ? "This printer uses Windows' generic driver. Install the printer maker's driver on this PC for the best results, especially for two-sided printing. Phones never need a driver."
            : null;

    /// <summary>True when the driver's own files describe a manual two-sided mode (it then shows its flip guide on screen).</summary>
    public static bool HasFlipGuide(string printer, string driver) => FlipGuideByDriver.GetOrAdd(driver, _ => Scan(printer));

    private static bool Scan(string printer)
    {
        try
        {
            foreach (string file in DriverFiles(printer))
            {
                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is not (".gpd" or ".ppd" or ".js" or ".xml" or ".ini" or ".gdl")) continue;
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > 8 * 1024 * 1024) continue;
                byte[] bytes = File.ReadAllBytes(file);
                string ascii = Encoding.Latin1.GetString(bytes);
                string utf16 = bytes.Length >= 2 ? Encoding.Unicode.GetString(bytes) : "";
                if (ManualDuplexWords.Any(w => ascii.Contains(w, StringComparison.OrdinalIgnoreCase) || utf16.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static unsafe List<string> DriverFiles(string printer)
    {
        var files = new List<string>();
        if (!Winspool.OpenPrinter(printer, out nint handle, 0)) return files;
        try
        {
            Winspool.GetPrinterDriver(handle, 0, 3, 0, 0, out int needed);
            if (needed <= 0) return files;
            nint buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!Winspool.GetPrinterDriver(handle, 0, 3, buffer, needed, out _)) return files;
                var info = (Winspool.DRIVER_INFO_3*)buffer;
                if (Marshal.PtrToStringUni(info->pDataFile) is { Length: > 0 } data) files.Add(data);
                for (char* p = (char*)info->pDependentFiles; p != null && *p != '\0';)
                {
                    string entry = new(p);
                    files.Add(entry);
                    p += entry.Length + 1;
                }
                // Dependent files are often bare names in the driver's folder.
                string? folder = files.Count > 0 ? Path.GetDirectoryName(files[0]) : null;
                return files.Select(f => Path.IsPathRooted(f) || folder is null ? f : Path.Combine(folder, f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { Winspool.ClosePrinter(handle); }
    }
}
