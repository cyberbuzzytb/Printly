using System.Text;
using Printly.Core.Ipp;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

public class FeatureTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";

    [Fact]
    public void AdvertisesNormalBackSidesSoPhonesDoNotRotateDuplexPages()
    {
        var urf = IppPrinterService.UrfCapabilities(Duplex);
        Assert.Contains("DM1", urf);
        Assert.DoesNotContain("DM3", urf);
    }

    [Fact]
    public void ParsesPageRangesAndReportsThemOnTheJob()
    {
        var (service, sink) = Service();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g =>
            g.Add(new IppAttribute("page-ranges", IppValue.Range(5, 6), IppValue.Range(1, 2)))), Pdf);
        Assert.Equal(IppStatus.Ok, response.Code);
        var job = Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null).Result!;
        Assert.Equal([new PageRange(1, 2), new PageRange(5, 6)], job.Options.PageRanges);
        Assert.True(PageRange.Includes(job.Options.PageRanges, 2));
        Assert.False(PageRange.Includes(job.Options.PageRanges, 3));
        Assert.Equal("1-2,5-6", PageRange.Describe(job.Options.PageRanges));

        var attributes = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        Assert.True(attributes.Find("page-ranges-supported")!.First!.AsBool());
        Assert.Contains("page-ranges", attributes.Find("job-creation-attributes-supported")!.Strings);
    }

    [Fact]
    public void InvalidPageRangesAreReportedAsUnsupportedButStillPrint()
    {
        var (service, sink) = Service();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g =>
            g.Add(new IppAttribute("page-ranges", IppValue.Range(4, 2)))), Pdf);
        Assert.Equal(0x0001, response.Code);
        Assert.NotNull(response.Groups.FirstOrDefault(g => g.Tag == IppTag.UnsupportedGroup)?.Attributes.FirstOrDefault(a => a.Name == "page-ranges"));
        var job = Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null).Result!;
        Assert.Null(job.Options.PageRanges);
    }

    [Fact]
    public void CustomNameIsWhatPhonesSee()
    {
        var renamed = Color with { DisplayName = "Kitchen printer", Location = "Kitchen" };
        var (service, _) = Service(renamed);
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        Assert.Equal("Kitchen printer", response.String("printer-name"));
        Assert.Equal("Kitchen", response.String("printer-location"));
        var txt = Mdns.AirPrintTxt.Build(renamed, "ipp/print/hp-ink-tank-310-series", "testhost.local", 631);
        Assert.Contains("ty=Kitchen printer", txt);
        Assert.Contains("note=Kitchen", txt);

        var server = new PrintlyServer(() => [renamed, Duplex], new RecordingSink(), "testhost.local");
        Assert.Equal("Kitchen printer", server.InstanceName(renamed));
        Assert.Equal("Office Laser (2nd floor) @ testhost", server.InstanceName(Duplex));
        // The route keeps the queue name, so renaming never breaks phones that already added the printer.
        Assert.Equal("ipp/print/hp-ink-tank-310-series", PrinterRoutes.ResourcePath(PrinterRoutes.Build([renamed]), renamed));
    }

    [Theory]
    [InlineData("Out of paper", "media-empty-warning")]
    [InlineData("Paper jam", "media-jam-warning")]
    [InlineData("Ink or toner low", "marker-supply-low-warning")]
    [InlineData("Ready", "none")]
    [InlineData("Something odd", "none")]
    public void PrinterProblemsReachThePhoneAsWarnings(string status, string reason)
    {
        var (service, _) = Service(Color with { StatusMessage = status });
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        Assert.Equal([reason], response.Find("printer-state-reasons")!.Strings);
        Assert.Equal(3, response.Int("printer-state")); // stays idle so phones still allow printing
    }

    [Fact]
    public async Task SaveFolderWritesPdfsPhotosAndConvertsRaster()
    {
        string folder = Path.Combine(Path.GetTempPath(), "printly-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sink = new FolderPrintSink(() => folder, clock: () => new DateTime(2026, 12, 21, 14, 5, 9));
            await sink.PrintAsync(new PrintJobRequest(1, "q", "Boarding pass.pdf", "me", "application/pdf", Pdf, new()), default);
            await sink.PrintAsync(new PrintJobRequest(2, "q", "Boarding pass.pdf", "me", "application/pdf", Pdf, new()), default);
            await sink.PrintAsync(new PrintJobRequest(3, "q", "IMG_0001", "me", "image/jpeg", [0xFF, 0xD8, 0xFF, 0xE0], new()), default);
            byte[] rows = [0x00, 0x00, 0xFF, 0x00, 0x00];
            await sink.PrintAsync(new PrintJobRequest(4, "q", "a/b:c*?", "me", "image/urf", UrfTests.Document(UrfTests.Page(24, 1, 1, rows)), new()), default);

            var files = Directory.GetFiles(folder).Select(Path.GetFileName).Order().ToList();
            Assert.Equal(4, files.Count);
            Assert.Contains(files, f => f!.EndsWith(" Boarding pass.pdf"));
            Assert.Contains(files, f => f!.EndsWith(" Boarding pass (2).pdf"));
            Assert.Contains(files, f => f!.EndsWith(" IMG_0001.jpg"));
            string converted = files.Single(f => f!.EndsWith(" b_c__.pdf"))!;
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(folder, converted)), 0, 5));
            Assert.DoesNotContain(files, f => f!.EndsWith(".partial"));
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public void SaveFolderFileNamesAreSafeAndDated()
    {
        var time = new DateTime(2026, 12, 21, 14, 5, 9);
        Assert.Equal("2026-12-21 14.05.09 Printed", FolderPrintSink.FileName("Print job", time));
        Assert.Equal("2026-12-21 14.05.09 Printed", FolderPrintSink.FileName("  ...  ", time));
        Assert.Equal("2026-12-21 14.05.09 Report", FolderPrintSink.FileName("Report.PDF", time));
        Assert.Equal("2026-12-21 14.05.09 test", FolderPrintSink.FileName("/tmp/test.pdf", time));
        Assert.Equal("2026-12-21 14.05.09 a", FolderPrintSink.FileName(@"C:\Docs\a.pdf", time));
        Assert.Equal(20 + 80, FolderPrintSink.FileName(new string('x', 500), time).Length);
    }
}
