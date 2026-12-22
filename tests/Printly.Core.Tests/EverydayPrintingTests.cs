using System.Text;
using Printly.Core.Ipp;
using Printly.Core.Raster;
using Printly.Host;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

/// <summary>Extra printers, more paper sizes, last page first and the ink care page.</summary>
public class EverydayPrintingTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";
    private static readonly SharedPrinter Mono = Color with { Name = Color.Name + " (B&W)", QueueName = Color.Name, IsColor = false, DefaultColorMode = "monochrome" };

    [Fact]
    public async Task BlackAndWhitePrinterIgnoresColourFromThePhoneAndUsesTheRealQueue()
    {
        var (service, sink) = Service(Color, Mono);
        string path = "/" + PrinterRoutes.ResourcePath(service.Routes, Mono);
        var attributes = Send(service, Request(IppOperation.GetPrinterAttributes, "ipp://testhost.local:631" + path), path: path);
        Assert.False(attributes.Find("color-supported")!.First!.AsBool());
        Assert.DoesNotContain("color", attributes.Find("print-color-mode-supported")!.Strings);

        Send(service, Request(IppOperation.PrintJob, "ipp://testhost.local:631" + path, jobAttributes: g => g.Add("print-color-mode", IppValue.Str(IppTag.Keyword, "color"))), Pdf, path);
        var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
        Assert.Equal("monochrome", job!.Options.ColorMode);
        Assert.Equal(Color.Name, job.PrinterName);
        Assert.Single(service.Jobs.ForPrinter(Mono.Name));
    }

    [Fact]
    public async Task ExtraPrintersTakeTurnsWithTheirRealQueue()
    {
        var (service, sink) = Service(Color, Mono);
        sink.Gate = new TaskCompletionSource();
        var options = new PrintOptions();
        var first = service.Jobs.Submit(Color, "one", "application/pdf", Pdf, options);
        await Eventually(() => first.State, s => s == JobState.Processing);
        var second = service.Jobs.Submit(Mono, "two", "application/pdf", Pdf, options);
        await Task.Delay(100);
        Assert.Equal(JobState.Pending, second.State);
        sink.Gate.SetResult();
        Assert.Equal(JobState.Completed, await Eventually(() => second.State, JobState.IsTerminal));
    }

    [Fact]
    public async Task PagesPerSheetAndOrderReachTheSink()
    {
        var (service, sink) = Service(Color with { PagesPerSheet = 2, ReverseOrder = true });
        Send(service, Request(IppOperation.PrintJob, Uri), Pdf);
        var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
        Assert.Equal(2, job!.Options.PagesPerSheet);
        Assert.True(job.Options.PrintsLastPageFirst());
    }

    [Fact]
    public void SheetsGroupPagesAndTurnForTwoPerSheet()
    {
        Assert.Equal([[1, 2], [3, 4], [5]], SheetPlan.Sides([1, 2, 3, 4, 5], 2));
        Assert.True(SheetPlan.SheetIsLandscape(false, 2));
        Assert.False(SheetPlan.SheetIsLandscape(false, 4));
        Assert.Equal((2, 1), SheetPlan.Grid(2, true));
        Assert.Equal((1, 2), SheetPlan.Grid(2, false));
        Assert.Equal((2, 2), SheetPlan.Grid(4, false));
        Assert.Equal("two-sided-short-edge", new PrintOptions(Sides: "two-sided-long-edge", PagesPerSheet: 2).SheetSides());
        Assert.Equal("two-sided-long-edge", new PrintOptions(Sides: "two-sided-long-edge", PagesPerSheet: 4).SheetSides());
    }

    [Fact]
    public void LastPageFirstKeepsTwoSidedSheetsTogether()
    {
        Assert.Equal([3, 2, 1], SheetPlan.LastFirst(3, false));
        Assert.Equal([5, null, 3, 4, 1, 2], SheetPlan.LastFirst(5, true));
        var byHand = new PrintOptions(Sides: "two-sided-long-edge", ManualDuplex: true, ReverseOrder: true);
        Assert.False(byHand.PrintsLastPageFirst());
    }

    [Theory]
    [InlineData("na_index-4x6_4x6in", 10160, 15240)]
    [InlineData("om_54x101mm_54x101mm", 5400, 10100)]
    [InlineData("oe_address_1.125x3.5in", 2858, 8890)]
    public void ReadsSizesFromPwgNames(string name, int width, int height)
    {
        var size = MediaCatalog.Find(name)!;
        Assert.Equal((width, height), (size.WidthHundredthsMm, size.HeightHundredthsMm));
    }

    [Theory]
    [InlineData("custom_min_25x25mm")]
    [InlineData("om_x_1x2cm")]
    [InlineData("om_x_0x0mm")]
    [InlineData("nonsense")]
    public void RejectsNamesWithoutARealSize(string name) => Assert.Null(MediaCatalog.Find(name));

    [Fact]
    public void EveryCatalogSizeMatchesItsOwnNameAndIsUnique()
    {
        foreach (var m in MediaCatalog.All) Assert.Same(m, MediaCatalog.FindByDimensions(m.WidthHundredthsMm, m.HeightHundredthsMm));
        Assert.Equal(MediaCatalog.All.Count, MediaCatalog.All.Select(m => m.Pwg).Distinct().Count());
    }

    [Fact]
    public async Task LabelSizesSentByDimensionsAreMatched()
    {
        string label = MediaCatalog.Custom(5400, 10100).Pwg;
        var (service, sink) = Service(Color with { SupportedMedia = [label], DefaultMedia = label });
        var size = IppValue.Collection(new IppAttribute("media-size", IppValue.Collection(new IppAttribute("x-dimension", IppValue.Int(5400)), new IppAttribute("y-dimension", IppValue.Int(10100)))));
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("media-col", size)), Pdf);
        Assert.Equal(IppStatus.Ok, response.Code);
        var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
        Assert.Equal(label, job!.Options.Media);
    }

    [Fact]
    public void RasterPagesDecodeInAnyOrder()
    {
        byte[] black = [0x00, 0x00, 0x00, 0x00, 0x00], white = [0x00, 0x00, 0xFF, 0xFF, 0xFF];
        var document = UrfTests.Document(UrfTests.Page(24, 1, 1, black), UrfTests.Page(24, 1, 1, white));
        var pages = RasterDecoder.Decode(document, new RasterLimits(), default).ToList();
        Assert.Equal(pages[1].Pixels, RasterDecoder.DecodeAt(document, pages[1].Offset, new RasterLimits(), default).Pixels);
        Assert.Equal(pages[0].Pixels, RasterDecoder.DecodeAt(document, pages[0].Offset, new RasterLimits(), default).Pixels);
    }

    [Fact]
    public void InkCareIsDueOnlyAfterIdleDaysInTheDaytime()
    {
        var noon = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(5.5));
        Assert.True(InkCare.IsDue(7, noon.AddDays(-7), noon));
        Assert.False(InkCare.IsDue(7, noon.AddDays(-6), noon));
        Assert.False(InkCare.IsDue(7, noon.AddDays(-9), noon.AddHours(12)));
        Assert.False(InkCare.IsDue(0, noon.AddDays(-99), noon));
        Assert.False(InkCare.IsDue(7, null, noon));
    }

    [Fact]
    public void InkCarePageIsAPdfWithCorrectOffsets()
    {
        string pdf = Encoding.ASCII.GetString(InkCare.Page(MediaCatalog.Find("iso_a4_210x297mm")!, true, DateTimeOffset.Now));
        Assert.StartsWith("%PDF-1.4", pdf);
        int xref = int.Parse(pdf[(pdf.IndexOf("startxref\n") + 10)..pdf.IndexOf("\n%%EOF")]);
        Assert.StartsWith("xref", pdf[xref..]);
        var entries = pdf[xref..].Split('\n').Skip(3).Take(5).Select(l => int.Parse(l[..10])).ToList();
        for (int i = 0; i < 5; i++) Assert.StartsWith($"{i + 1} 0 obj", pdf[entries[i]..]);
    }
}
