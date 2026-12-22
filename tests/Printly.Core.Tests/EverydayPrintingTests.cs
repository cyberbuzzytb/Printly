using Printly.Core.Ipp;
using Printly.Core.Raster;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

/// <summary>Pages per sheet and more paper sizes, including the owner's own.</summary>
public class EverydayPrintingTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";

    [Fact]
    public async Task PagesPerSheetReachesTheSink()
    {
        var (service, sink) = Service(Color with { PagesPerSheet = 2 });
        Send(service, Request(IppOperation.PrintJob, Uri), Pdf);
        var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
        Assert.Equal(2, job!.Options.PagesPerSheet);
    }

    [Theory]
    [InlineData(1, PhoneLocks.None, 4, 4)]
    [InlineData(2, PhoneLocks.None, 1, 1)]
    [InlineData(2, PhoneLocks.PagesPerSheet, 4, 2)]
    [InlineData(2, PhoneLocks.None, 9, 2)]
    public async Task PhonesCanChoosePagesPerSheet(int usual, PhoneLocks locks, int asked, int printed)
    {
        var printer = Color with { PagesPerSheet = usual, Locks = locks };
        var (service, sink) = Service(printer);
        var attributes = service.PrinterAttributes(printer).ToDictionary(x => x.Name);
        Assert.Equal(usual, attributes["number-up-default"].Int);
        Assert.Equal(locks == PhoneLocks.None ? [1, 2, 4] : [usual], attributes["number-up-supported"].Values.Select(v => v.AsInt()!.Value));
        Assert.Contains("number-up", attributes["job-creation-attributes-supported"].Strings);

        Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("number-up", IppValue.Int(asked))), Pdf);
        var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
        Assert.Equal(printed, job!.Options.PagesPerSheet);
    }

    [Fact]
    public void SavingFilesOffersOnePagePerSheet()
    {
        var printer = Color with { SavesFiles = true };
        var (service, _) = Service(printer);
        Assert.Equal(1, Assert.Single(service.PrinterAttributes(printer).First(a => a.Name == "number-up-supported").Values).AsInt());
    }

    [Fact]
    public async Task LockedChoicesAreHiddenAndIgnored()
    {
        string a4 = MediaCatalog.FallbackPwg;
        var printer = Color with
        {
            IsDuplex = true, DefaultSides = "two-sided-long-edge", DefaultQuality = 3, DefaultCopies = 1, SupportedMedia = [a4], DefaultMedia = a4,
            Locks = PhoneLocks.Paper | PhoneLocks.Quality | PhoneLocks.Color | PhoneLocks.Sides | PhoneLocks.Copies,
        };
        var (service, sink) = Service(printer);
        var attributes = service.PrinterAttributes(printer).ToDictionary(x => x.Name);
        Assert.Equal(["two-sided-long-edge"], attributes["sides-supported"].Strings);
        Assert.Equal(["color"], attributes["print-color-mode-supported"].Strings);
        Assert.Equal(3, Assert.Single(attributes["print-quality-supported"].Values).AsInt());
        Assert.Equal([a4], attributes["media-supported"].Strings);

        // Refusing would fail the whole print, even when the phone insists on its choices.
        var response = Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: g => g.Add("ipp-attribute-fidelity", IppValue.Bool(true)), jobAttributes: g => g
            .Add("copies", IppValue.Int(5)).Add("sides", IppValue.Str(IppTag.Keyword, "one-sided")).Add("print-color-mode", IppValue.Str(IppTag.Keyword, "monochrome"))
            .Add("print-quality", IppValue.Int(5, IppTag.Enum)).Add("media", IppValue.Str(IppTag.Keyword, "iso_a5_148x210mm"))), Pdf);
        Assert.Equal(IppStatus.Ok, response.Code);
        var o = (await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null))!.Options;
        Assert.Equal((1, "two-sided-long-edge", "color", 3, a4), (o.Copies, o.Sides, o.ColorMode, o.Quality, o.Media));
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

    [Theory]
    [InlineData(5, 7.5, "in", "oe_5x7.5in_5x7.5in", 12700, 19050)]
    [InlineData(10, 20, "cm", "om_100x200mm_100x200mm", 10000, 20000)]
    [InlineData(21, 29.7, "cm", "iso_a4_210x297mm", 21000, 29700)]
    public void OwnerSizesInInchesOrCentimeters(double w, double h, string unit, string pwg, int width, int height)
    {
        var size = MediaCatalog.FromOwner(w, h, unit)!;
        Assert.Equal((pwg, width, height), (size.Pwg, size.WidthHundredthsMm, size.HeightHundredthsMm));
        Assert.Equal(size, MediaCatalog.Find(size.Pwg)); // survives being saved by name
    }

    [Theory]
    [InlineData(0, 5, "in")]
    [InlineData(5, -1, "cm")]
    [InlineData(500, 5, "cm")]
    [InlineData(double.NaN, 5, "cm")]
    [InlineData(5, 5, "miles")]
    public void RejectsSillyOwnerSizes(double w, double h, string unit) => Assert.Null(MediaCatalog.FromOwner(w, h, unit));
}
