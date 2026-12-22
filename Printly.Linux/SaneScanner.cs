using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Printly.Core;
using Printly.Host;

namespace Printly.Linux;

/// <summary>Scans with SANE's scanimage, which supports most USB and network scanners.</summary>
internal sealed class SaneScanner(Action<string> log) : IScannerBackend
{
    public async Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token)
    {
        var (_, output, error) = await RunAsync(token, "--formatted-device-list=%d|%v %m%n");
        if (error.Length > 0) log("SCAN-LIST " + error);
        return Parse(Encoding.UTF8.GetString(output));
    }

    internal static List<ScannerInfo> Parse(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split('|', 2)).Where(p => p.Length == 2 && !p[0].StartsWith("v4l:", StringComparison.Ordinal)) // webcams
        .Select(p => new ScannerInfo(p[0].Trim(), p[1].Trim())).ToList();

    public async Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token)
    {
        var (code, output, error) = await RunAsync(token, "--device-name=" + options.ScannerId, "--format=jpeg",
            "--resolution=" + options.Dpi.ToString(CultureInfo.InvariantCulture), "--mode=" + (options.Color ? "Color" : "Gray"));
        if (code == 0 && output.Length > 0) return new ScanImage(output, options.Dpi);
        log($"SCAN-TOOL exit={code} {error}");
        throw new ScanException(error.Contains("busy", StringComparison.OrdinalIgnoreCase) ? "The scanner is busy. Try again in a moment."
            : error.Contains("cover", StringComparison.OrdinalIgnoreCase) ? "The scanner's cover is open."
            : error.Contains("denied", StringComparison.OrdinalIgnoreCase) ? "Printly isn't allowed to use this scanner. See the scanning section of Printly's Linux guide."
            : "The scanner could not scan. Check that it is on and connected, then try again.");
    }

    private static async Task<(int, byte[], string)> RunAsync(CancellationToken token, params string[] arguments)
    {
        try { return await ScanTool.RunAsync(new ProcessStartInfo("scanimage", arguments), token); }
        catch (Win32Exception) { throw new ScanException("Scanning needs the sane-utils package on this PC (sudo apt install sane-utils)."); }
    }
}
