using Printly.Core.Ipp;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

/// <summary>What Android's built-in print service does differently from iPhones.</summary>
public class AndroidServiceTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";

    private static int State(IppPrinterService service) =>
        Send(service, Request(IppOperation.GetPrinterAttributes, Uri)).Find("printer-state")!.Int!.Value;

    [Fact]
    public async Task ThePrinterLooksBusyLongEnoughToBeNoticed()
    {
        var (service, _) = Service();
        Assert.Equal(3, State(service));
        var job = Send(service, Request(IppOperation.PrintJob, Uri), Pdf);
        await Eventually(() => service.Jobs.Get(job.Find("job-id")!.Int!.Value)!.State, s => s == JobState.Completed);
        await Task.Delay(1100); // Android asks once a second
        Assert.Equal(4, State(service));
        Assert.Equal(3, await Eventually(() => State(service), s => s == 3));
    }

    [Fact]
    public void AJobStillWaitingForItsDocumentIsNotBusy()
    {
        var (service, _) = Service();
        Send(service, Request(IppOperation.CreateJob, Uri));
        Assert.Equal(3, State(service));
    }

    [Theory]
    [InlineData("application/PCLm", null, PhoneLocks.None, 1)] // the pages already repeat
    [InlineData("application/pdf", null, PhoneLocks.None, 3)]
    [InlineData("application/PCLm", 2, PhoneLocks.None, 2)]
    [InlineData("application/PCLm", null, PhoneLocks.Copies, 3)]
    public async Task UsualCopiesDoNotMultiplyPagesDrawnByThePhone(string format, int? asked, PhoneLocks locks, int expected)
    {
        foreach (bool inTwoSteps in new[] { false, true })
        {
            var (service, sink) = Service(Color with { DefaultCopies = 3, Locks = locks });
            void Copies(IppGroup g) { if (asked is int n) g.Add("copies", IppValue.Int(n)); }
            void Format(IppGroup g) => g.Add("document-format", IppValue.Str(IppTag.MimeMediaType, format));
            if (!inTwoSteps) Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: Format, jobAttributes: Copies), Pdf);
            else
            {
                int id = Send(service, Request(IppOperation.CreateJob, Uri, jobAttributes: Copies)).Find("job-id")!.Int!.Value;
                Send(service, Request(IppOperation.SendDocument, Uri, operationAttributes: g => { g.Add("job-id", IppValue.Int(id)).Add("last-document", IppValue.Bool(true)); Format(g); }), Pdf);
            }
            var job = await Eventually(() => sink.Jobs.FirstOrDefault(), j => j is not null);
            Assert.Equal(expected, job!.Options.Copies);
        }
    }

    [Fact]
    public void PagesDecideTheSheetWhenSeveralShareIt()
    {
        Assert.False(SheetPlan.SheetIsLandscape(3, true, 1)); // one page is simply turned
        Assert.True(SheetPlan.SheetIsLandscape(4, false, 1));
        Assert.False(SheetPlan.SheetIsLandscape(3, true, 2)); // landscape pages stacked on a portrait sheet
        Assert.True(SheetPlan.SheetIsLandscape(3, true, 4));
        Assert.True(SheetPlan.SheetIsLandscape(4, false, 2));
        Assert.False(SheetPlan.SheetIsLandscape(4, false, 4));
    }
}
