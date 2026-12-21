using System.Text.Json;
using Printly.Core;
using Printly.Core.Ipp;
using Printly.Host;
using Xunit;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

public class DesktopTwoSidedTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";
    private static readonly SharedPrinter HpGuide = Color with { IsDuplex = true, ManualDuplex = true, DriverFlipGuide = true };

    private static int Submit(IppPrinterService service, string sides = "two-sided-long-edge") =>
        Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("sides", IppValue.Str(IppTag.Keyword, sides))), Pdf).Int("job-id")!.Value;

    [Fact]
    public async Task DriverGuideJobsPrintFromTheDesktopAsOneTwoSidedJob()
    {
        var (service, sink) = Service(HpGuide);
        var desktop = new DesktopHandoffs(_ => { });
        service.Jobs.DesktopPrint = desktop.PrintAsync;
        desktop.Seen();
        int id = Submit(service);

        // The tray helper sees the job, claims it, prints it (the driver shows its own flip window), and reports back.
        string handoff = await Eventually(() => desktop.Waiting.FirstOrDefault(), h => h is not null) ?? "";
        Assert.True(desktop.Claim(handoff));
        Assert.False(desktop.Claim(handoff)); // a second signed-in user's helper can't take it too
        var request = desktop.Find(handoff)!.Request;
        Assert.Equal(DuplexPass.All, request.Options.Pass);
        Assert.Equal("two-sided-long-edge", request.Options.Sides);
        Assert.True(desktop.Status(handoff, "Printing page 1 of 2"));
        Assert.Equal("Printing page 1 of 2", service.Jobs.Get(id)!.Message);
        Assert.True(desktop.Complete(handoff, new HandoffResult(true, true, null)));

        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal("Printed both sides", job.Message);
        Assert.Empty(sink.Jobs); // the service itself printed nothing
        Assert.Empty(service.Jobs.Flips.Pending);
    }

    [Fact]
    public async Task NobodySignedInFallsBackToPrintlysFlipPage()
    {
        var (service, sink) = Service(HpGuide);
        var desktop = new DesktopHandoffs(_ => { }); // never seen: no tray running
        service.Jobs.DesktopPrint = desktop.PrintAsync;
        Submit(service);
        var flip = await Eventually(() => service.Jobs.Flips.Pending.FirstOrDefault(), f => f is not null);
        Assert.NotNull(flip);
        Assert.Equal(DuplexPass.Fronts, Assert.Single(sink.Jobs).Options.Pass);
    }

    [Fact]
    public async Task TrayThatNeverPicksUpFallsBackAndADeadHelperFailsTheJob()
    {
        var (service, sink) = Service(HpGuide);
        var desktop = new DesktopHandoffs(_ => { }) { ClaimTimeout = TimeSpan.FromMilliseconds(200) };
        service.Jobs.DesktopPrint = desktop.PrintAsync;
        desktop.Seen();
        Submit(service);
        await Eventually(() => service.Jobs.Flips.Pending.Count, c => c == 1);
        Assert.Single(sink.Jobs);

        var (other, _) = Service(HpGuide with { ManualDuplex = false });
        var dead = new DesktopHandoffs(_ => { }) { HelperSilence = TimeSpan.FromMilliseconds(300) };
        other.Jobs.DesktopPrint = dead.PrintAsync;
        dead.Seen();
        int id = Submit(other);
        string handoff = await Eventually(() => dead.Waiting.FirstOrDefault(), h => h is not null) ?? "";
        Assert.True(dead.Claim(handoff));
        var job = await Eventually(() => other.Jobs.Get(id)!, j => JobState.IsTerminal(j.State), 15000);
        Assert.Equal(JobState.Aborted, job.State);
        Assert.Contains("helper", job.Message);
    }

    [Fact]
    public async Task CancelJobFlagsTheDesktopJob()
    {
        var (service, _) = Service(HpGuide);
        var desktop = new DesktopHandoffs(_ => { });
        service.Jobs.DesktopPrint = desktop.PrintAsync;
        desktop.Seen();
        int id = Submit(service);
        string handoff = await Eventually(() => desktop.Waiting.FirstOrDefault(), h => h is not null) ?? "";
        desktop.Claim(handoff);
        var item = desktop.Find(handoff)!;
        Send(service, Request(IppOperation.CancelJob, Uri, operationAttributes: g => g.Add("job-id", IppValue.Int(id))));
        await Eventually(() => item.Canceled, c => c);
        desktop.Complete(handoff, new HandoffResult(false, false, "Canceled")); // the helper deletes its Windows job and reports
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Canceled, job.State);
    }

    [Fact]
    public void HandoffJobSurvivesTheTripToTheHelper()
    {
        var options = new PrintOptions(2, "two-sided-short-edge", "monochrome", "na_letter_8.5x11in", 4, 5, "fit", [new PageRange(2, 5)], ManualDuplex: true, DriverFlipGuide: true);
        var job = new HandoffJob(7, "HP Ink Tank 310 series", "Report.pdf", "me", "application/pdf", options, [1, 2, 3, 250]);
        var back = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(job, PrintlyJson.Default.HandoffJob), PrintlyJson.Default.HandoffJob)!;
        Assert.Equal(job.Document, back.Document);
        Assert.Equal(options.Sides, back.Options.Sides);
        Assert.Equal(options.Copies, back.Options.Copies);
        Assert.Equal(options.Orientation, back.Options.Orientation);
        Assert.Equal(new PageRange(2, 5), Assert.Single(back.Options.PageRanges!));
        Assert.True(back.Options.DriverFlipGuide);
        Assert.Equal(DuplexPass.All, back.Options.Pass);
    }
}
