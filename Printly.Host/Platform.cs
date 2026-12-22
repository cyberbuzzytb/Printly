using Printly.Core;

namespace Printly.Host;

/// <summary>A local print queue as the operating system describes it.</summary>
public sealed record PlatformPrinter(
    string Name,
    string Driver,
    string Location,
    string Status,
    bool IsColor,
    bool IsDuplex,
    bool IsVirtual,
    bool IsConnection,
    IReadOnlyList<string> Media,
    string DefaultMedia)
{
    /// <summary>Platform-specific data the print sink needs (for example Windows paper ids).</summary>
    public object? Native { get; init; }

    /// <summary>The driver has its own on-screen guide for printing both sides by hand (see SharedPrinter.DriverFlipGuide).</summary>
    public bool DriverFlipGuide { get; init; }

    /// <summary>Advice when the queue uses a generic or missing driver, shown in settings. Null when the driver looks right.</summary>
    public string? DriverAdvice { get; init; }
}

/// <summary>What an operating system provides: queue discovery and the last-hop printer.</summary>
public interface IPrinterPlatform
{
    string Name { get; }
    /// <summary>IPP ports to try, in order.</summary>
    IReadOnlyList<int> IppPorts { get; }
    Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token);
    IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log);
    /// <summary>Scanning from the service itself, or null when only the signed-in desktop may use scanners (Windows).</summary>
    IScannerBackend? CreateScanner(string spoolDirectory, Action<string> log);
}

public sealed record AppPaths(string Data)
{
    /// <summary>Where the "Save as PDF" printer writes when no folder is chosen.</summary>
    public string DefaultSaveFolder { get; init; } = Path.Combine(Data, "Saved");
    public string AdminFile => Path.Combine(Data, "admin.json");
}

/// <summary>
/// Developer mode for testing the settings page and protocol without real printers:
/// set PRINTLY_SIMULATE=1 and jobs are saved to the spool folder instead of printed.
/// </summary>
public sealed class SimulatedPlatform(IReadOnlyList<int> ports) : IPrinterPlatform
{
    public static bool Requested => Environment.GetEnvironmentVariable("PRINTLY_SIMULATE") == "1";
    public string Name => "Simulated";
    public IReadOnlyList<int> IppPorts => ports;

    public Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token)
    {
        var all = MediaCatalog.All.Select(m => m.Pwg).ToArray();
        return Task.FromResult<List<PlatformPrinter>>([
            new("HP Ink Tank 310 series", "HP Ink Tank 310 series PCL-3", "Study", "Ready", true, false, false, false, all, "iso_a4_210x297mm"),
            new("Brother HL-L2350DW", "Brother Laser Type1 Class Driver", "", "Ink or toner low", false, true, false, false, all, "iso_a4_210x297mm"),
            new("Microsoft Print to PDF", "Microsoft Print To PDF", "", "Ready", true, false, true, false, all, "iso_a4_210x297mm"),
        ]);
    }

    public IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) => new FolderSink(spoolDirectory);

    /// <summary>One pretend scanner that returns a tiny gray picture.</summary>
    public IScannerBackend? CreateScanner(string spoolDirectory, Action<string> log) => new FakeScanner();

    private sealed class FakeScanner : IScannerBackend
    {
        private static readonly byte[] Gray = Convert.FromBase64String("/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAAA//EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AN//Z");
        public Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ScannerInfo>>([new("simulated", "Simulated scanner")]);
        public Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token) => Task.FromResult(new ScanImage(Gray, options.Dpi));
    }

    private sealed class FolderSink(string folder) : IPrintSink
    {
        public Task PrintAsync(PrintJobRequest job, CancellationToken token)
        {
            Directory.CreateDirectory(folder);
            return File.WriteAllBytesAsync(Path.Combine(folder, $"simulated-job-{job.JobId}.bin"), job.Document, token);
        }
    }
}

public static class PrintlyServices
{
    /// <summary>Registers the controller and settings page for the given platform.</summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddPrintly(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services, AppPaths paths, IPrinterPlatform platform)
    {
        var controller = new PrintlyController(paths, platform);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, controller);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(services, controller);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(services, new AdminServer(controller, paths));
        return services;
    }
}
