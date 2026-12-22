using System.Text;
using Printly.Core;
using Printly.Host;

namespace Printly.Core.Tests;

public class TestPageTests
{
    private sealed class OnePrinter(RecordingSink sink) : IPrinterPlatform
    {
        public string Name => "Test";
        public IReadOnlyList<int> IppPorts => [0];
        public Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token) =>
            Task.FromResult<List<PlatformPrinter>>([new("Office", "Laser (1)", "", "Ready", true, false, false, false, ["iso_a4_210x297mm"], "iso_a4_210x297mm")]);
        public IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) => sink;
        public IScannerBackend? CreateScanner(string spoolDirectory, Action<string> log) => null;
    }

    [Theory]
    [InlineData("one-sided", 1, 1)]
    [InlineData("one-sided", 4, 4)]
    [InlineData("two-sided-long-edge", 1, 4)]
    [InlineData("two-sided-long-edge", 2, 8)]
    public void PrintsWholeSheets(string sides, int perSheet, int pages) =>
        Assert.Equal(pages, TestPage.PagesFor(new PrintOptions(Sides: sides, PagesPerSheet: perSheet)));

    [Fact]
    public void NamesCannotBreakThePdf()
    {
        string pdf = Encoding.ASCII.GetString(TestPage.Build(MediaCatalog.All[0], 2, "Büro (2) \\ x", "A4 · 210 × 297 mm"));
        Assert.Contains("B?ro \\(2\\) \\\\ x", pdf);
        Assert.Contains("A4 - 210 x 297 mm", pdf);
        Assert.Contains("/Count 2", pdf);
        Assert.Contains("Page 2 of 2", pdf);
    }

    [Fact]
    public async Task UsesThePrintersOwnSettings()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "printly-test-page-" + Guid.NewGuid().ToString("N")));
        var sink = new RecordingSink();
        var controller = new PrintlyController(paths, new OnePrinter(sink));
        try
        {
            Assert.Null((await controller.PrintTestPageAsync("Office")).Started); // not sharing yet
            await controller.StartAsync(default);
            for (int i = 0; i < 100 && !(await controller.GetStateAsync()).Running; i++) await Task.Delay(50);
            Assert.Null(await controller.UpdatePrinterAsync(new PrinterUpdate("Office", null, null, null, null, null, null, null, AlwaysMonochrome: true, PagesPerSheet: 2)));
            Assert.Null((await controller.PrintTestPageAsync("Nope")).Started);
            var (started, _) = await controller.PrintTestPageAsync("Office");
            Assert.Equal(2, started!.Pages);
            for (int i = 0; i < 100 && sink.Jobs.Count == 0; i++) await Task.Delay(50);
            var job = Assert.Single(sink.Jobs);
            Assert.Equal(("application/pdf", "monochrome", 2), (job.Format, job.Options.ColorMode, job.Options.PagesPerSheet));
        }
        finally { await controller.StopAsync(default); try { Directory.Delete(paths.Data, true); } catch { } }
    }
}
