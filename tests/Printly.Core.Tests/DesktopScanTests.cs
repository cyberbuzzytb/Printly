using System.Net.Http.Headers;
using System.Text.Json;
using Printly.Core;
using Printly.Host;

namespace Printly.Core.Tests;

public class DesktopScanTests
{
    private sealed class Scanner : IScannerBackend
    {
        public Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ScannerInfo>>([new("{6BDD1FC6}\\0001", "HP Ink Tank 310")]);
        public Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token) =>
            options.Color ? Task.FromResult(new ScanImage(new byte[2_000_000], 299)) : throw new ScanException("The scanner's cover is open.");
    }

    private sealed class DesktopOnly : IPrinterPlatform
    {
        public string Name => "Test";
        public IReadOnlyList<int> IppPorts => [0];
        public Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token) => Task.FromResult(new List<PlatformPrinter>());
        public IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) => new RecordingSink();
        public IScannerBackend? CreateScanner(string spoolDirectory, Action<string> log) => null;
    }

    [Fact]
    public async Task HelperListsAndScansForTheService()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "printly-scan-" + Guid.NewGuid().ToString("N")));
        try
        {
            var controller = new PrintlyController(paths, new DesktopOnly());
            using var admin = new AdminServer(controller, paths);
            await admin.StartAsync(default);
            await Ipp.Eventually(() => File.Exists(paths.AdminFile), x => x);
            await Assert.ThrowsAsync<ScanException>(() => controller.DesktopScans.ListAsync(default)); // nobody signed in
            controller.Desktop.Seen();

            var list = controller.DesktopScans.ListAsync(default);
            Assert.True(controller.DesktopScans.Waiting);
            Assert.True((await controller.GetStateAsync()).ScanWaiting);
            using var stop = new CancellationTokenSource();
            var helper = ScanHelper.RunAsync(paths.AdminFile, new Scanner(), TimeSpan.FromMinutes(1), stop.Token);
            Assert.Equal("HP Ink Tank 310", (await list.WaitAsync(TimeSpan.FromSeconds(10)))[0].Name);

            // The same helper is still there for the page, and a multi-megabyte scan fits.
            var image = await controller.DesktopScans.ScanAsync(new ScanOptions("x", true, 300), default).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((2_000_000, 299), (image.Jpeg.Length, image.Dpi));
            var problem = await Assert.ThrowsAsync<ScanException>(() => controller.DesktopScans.ScanAsync(new ScanOptions("x", false, 300), default));
            Assert.Equal("The scanner's cover is open.", problem.Message);
            Assert.False(controller.DesktopScans.Waiting);
            stop.Cancel();
            await helper.WaitAsync(TimeSpan.FromSeconds(5));
            await admin.StopAsync(default);
        }
        finally { try { Directory.Delete(paths.Data, true); } catch { } }
    }

    [Fact]
    public async Task GivesUpWhenNoHelperStarts()
    {
        var scans = new DesktopScans(() => true) { TakeTimeout = TimeSpan.FromMilliseconds(50) };
        await Assert.ThrowsAsync<ScanException>(() => scans.ListAsync(default));
        Assert.False(scans.Waiting);
        Assert.Null(await scans.TakeAsync(TimeSpan.FromMilliseconds(50), default)); // abandoned work is not handed out
    }
}
