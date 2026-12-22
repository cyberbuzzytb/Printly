using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Printly.Core;
using Printly.Host;

namespace Printly.Service;

/// <summary>
/// Scans through Windows Image Acquisition (WIA), which every Windows scanner driver supports. WIA's scripting objects
/// are COM automation, which Native AOT can't call, so Windows' own PowerShell runs the two short scripts below.
/// Runs in the desktop helper, never in the service: Windows denies scanners to low-privilege service accounts.
/// Values are passed as environment variables, never pasted into the script.
/// </summary>
internal sealed class WiaScanner(string spoolDirectory, Action<string> log) : IScannerBackend
{
    // One line per scanner: base64(id) base64(name). WiaDeviceType 1 is a scanner; property 7 is the device name.
    private const string ListScript = """
        $ErrorActionPreference = 'Stop'
        function Encode($text) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$text)) }
        $manager = New-Object -ComObject WIA.DeviceManager
        foreach ($info in $manager.DeviceInfos) {
          if ($info.Type -ne 1) { continue }
          $name = 'Scanner'
          foreach ($p in $info.Properties) { if ($p.PropertyID -eq 7) { $name = $p.Value } }
          Write-Output ((Encode $info.DeviceID) + ' ' + (Encode $name))
        }
        """;

    // Property ids (WiaDef.h): 6146 intent (1 color, 2 gray), 6147/6148 resolution, 6149/6150 start, 6151/6152 extent in pixels.
    // Drivers must all support BMP transfers; WIA then converts to JPEG. Prints the resolution really used.
    private const string ScanScript = """
        $ErrorActionPreference = 'Stop'
        $manager = New-Object -ComObject WIA.DeviceManager
        $device = $null
        foreach ($info in $manager.DeviceInfos) { if ($info.DeviceID -eq $env:PRINTLY_SCANNER) { $device = $info.Connect() } }
        if ($null -eq $device) { throw '0x80210005' }
        $item = $device.Items.Item(1)
        function Find($id) { foreach ($p in $item.Properties) { if ($p.PropertyID -eq $id) { return $p } } }
        function Try-Set($id, $value) { try { $p = Find $id; if ($null -ne $p) { $p.Value = $value } } catch { } }
        Try-Set 6146 ([int]$env:PRINTLY_INTENT)
        Try-Set 6147 ([int]$env:PRINTLY_DPI)
        Try-Set 6148 ([int]$env:PRINTLY_DPI)
        Try-Set 6149 0
        Try-Set 6150 0
        foreach ($id in 6151, 6152) { try { $p = Find $id; $p.Value = $p.SubTypeMax } catch { } }
        $dpi = [int]$env:PRINTLY_DPI
        try { $dpi = [int](Find 6147).Value } catch { }
        $image = $item.Transfer('{B96B3CAB-0728-11D3-9D7B-0000F81EF32E}')
        $process = New-Object -ComObject WIA.ImageProcess
        $process.Filters.Add($process.FilterInfos.Item('Convert').FilterID)
        $process.Filters.Item(1).Properties.Item('FormatID').Value = '{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}'
        $process.Filters.Item(1).Properties.Item('Quality').Value = 85
        $process.Apply($image).SaveFile($env:PRINTLY_OUTPUT)
        Write-Output $dpi
        """;

    public async Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token)
    {
        var (code, output, error) = await RunAsync(ListScript, [], token);
        if (code != 0) { log("SCAN-LIST " + error); throw new ScanException(error.Contains("80070005", StringComparison.Ordinal) ? "Windows didn't let Printly use the scanner."
                : "Windows could not list its scanners. The Windows Image Acquisition service may be turned off."); }
        return Parse(Encoding.ASCII.GetString(output));
    }

    private static List<ScannerInfo> Parse(string text)
    {
        static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(' ')).Where(p => p.Length == 2)
            .Select(p => new ScannerInfo(Decode(p[0]), Decode(p[1]))).ToList();
    }

    public async Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token)
    {
        Directory.CreateDirectory(spoolDirectory);
        string path = Path.Combine(spoolDirectory, "scan-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            var (code, output, error) = await RunAsync(ScanScript, new()
            {
                ["PRINTLY_SCANNER"] = options.ScannerId,
                ["PRINTLY_INTENT"] = options.Color ? "1" : "2",
                ["PRINTLY_DPI"] = options.Dpi.ToString(CultureInfo.InvariantCulture),
                ["PRINTLY_OUTPUT"] = path,
            }, token);
            if (code != 0 || !File.Exists(path)) { log($"SCAN-TOOL exit={code} {error}"); throw new ScanException(Explain(error)); }
            int dpi = int.TryParse(Encoding.ASCII.GetString(output).Trim(), out int used) && used > 0 ? used : options.Dpi;
            return new ScanImage(await File.ReadAllBytesAsync(path, token), dpi);
        }
        finally { try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>WIA error codes (wiadef.h WIA_ERROR_*) in plain words.</summary>
    private static string Explain(string error)
    {
        bool Has(string code) => error.Contains(code, StringComparison.OrdinalIgnoreCase);
        return Has("80210006") ? "The scanner is busy. Try again in a moment."
            : Has("80210005") || Has("80210015") ? "The scanner is off or disconnected."
            : Has("80210016") ? "The scanner's cover is open."
            : Has("80210002") ? "Paper is jammed in the scanner."
            : Has("80070005") ? "Windows didn't let Printly use the scanner."
            : "The scanner could not scan. Check that it is on and connected, then try again.";
    }

    private static async Task<(int, byte[], string)> RunAsync(string script, Dictionary<string, string> values, CancellationToken token)
    {
        string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-Command", script]);
        foreach (var (name, value) in values) start.Environment[name] = value;
        try { return await ScanTool.RunAsync(start, token); }
        catch (Win32Exception) { throw new ScanException("Windows PowerShell is not available on this PC, and Printly needs it to scan."); }
    }
}
