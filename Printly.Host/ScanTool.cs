using System.Diagnostics;
using Printly.Core;

namespace Printly.Host;

/// <summary>Runs the program that talks to the scanner and collects its output, with a time limit.</summary>
public static class ScanTool
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(4);

    public static async Task<(int ExitCode, byte[] Output, string Error)> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        start.RedirectStandardOutput = start.RedirectStandardError = start.RedirectStandardInput = true;
        start.UseShellExecute = false; start.CreateNoWindow = true;
        using var process = Process.Start(start) ?? throw new ScanException("The scanning tool did not start.");
        process.StandardInput.Close();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Limit);
        try
        {
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            await copy;
            string text = await error;
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, output.ToArray(), text.Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (token.IsCancellationRequested) throw;
            throw new ScanException("The scanner took too long to answer. Check it, then try again.");
        }
    }
}
