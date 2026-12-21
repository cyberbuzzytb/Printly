using System.Net;
using System.Net.Sockets;
using System.Text;
using Printly.Core.Ipp;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

public class ManualDuplexTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";
    private static readonly SharedPrinter ByHand = Color with { IsDuplex = true, ManualDuplex = true };

    [Theory]
    [InlineData(4, true, "1,3", "4,2")]
    [InlineData(4, false, "1,3", "2,4")]
    [InlineData(3, true, "1,3", "_,2")]    // the last sheet's blank back keeps the reversed stack paired
    [InlineData(3, false, "1,3", "2")]     // a trailing blank needs no paper
    [InlineData(1, true, "1", "")]
    public void PlansFrontsAndBacks(int pages, bool reversed, string fronts, string backs)
    {
        var selected = Enumerable.Range(1, pages).ToList();
        static string Show(IReadOnlyList<int?> plan) => string.Join(",", plan.Select(p => p?.ToString() ?? "_"));
        Assert.Equal(fronts, Show(ManualDuplexPlan.Pages(selected, 1, DuplexPass.Fronts, reversed)));
        Assert.Equal(backs, Show(ManualDuplexPlan.Pages(selected, 1, DuplexPass.Backs, reversed)));
    }

    [Fact]
    public void CopiesNeverShareASheet()
    {
        var plan = ManualDuplexPlan.Pages([1, 2, 3], 2, DuplexPass.Fronts, true);
        Assert.Equal([1, 3, 1, 3], plan);
        Assert.Equal([null, 2, null, 2], ManualDuplexPlan.Pages([1, 2, 3], 2, DuplexPass.Backs, true));
        Assert.Equal(2, ManualDuplexPlan.BackSides([1, 2, 3], 2));
    }

    [Fact]
    public void ManualPrinterAdvertisesTwoSided()
    {
        var (service, _) = Service(ByHand);
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        Assert.Contains("two-sided-long-edge", response.Find("sides-supported")!.Strings);
        Assert.Contains("Duplex=T", Mdns.AirPrintTxt.Build(ByHand, "ipp/print/x", "testhost.local", 631));
    }

    private static (IppPrinterService Service, RecordingSink Sink, int JobId) SubmitTwoSided()
    {
        var (service, sink) = Service(ByHand);
        service.Jobs.FlipUrl = code => "http://testhost.local:631/flip/" + code;
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("sides", IppValue.Str(IppTag.Keyword, "two-sided-long-edge"))), Pdf);
        return (service, sink, response.Int("job-id")!.Value);
    }

    [Fact]
    public async Task PrintsFrontsWaitsThenBacksOnContinue()
    {
        var (service, sink, id) = SubmitTwoSided();
        var flip = await Eventually(() => service.Jobs.Flips.Pending.FirstOrDefault(), f => f is not null);
        Assert.NotNull(flip);
        Assert.Equal(26, flip!.Code.Length);
        Assert.Equal(DuplexPass.Fronts, Assert.Single(sink.Jobs).Options.Pass);
        Assert.Contains("/flip/" + flip.Code, service.Jobs.Get(id)!.Message);
        Assert.Equal(JobState.Processing, service.Jobs.Get(id)!.State);

        Assert.False(service.Jobs.Flips.Answer("wrong-code", true));
        Assert.True(service.Jobs.Flips.Answer(flip.Code, true));
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal([DuplexPass.Fronts, DuplexPass.Backs], sink.Jobs.Select(j => j.Options.Pass));
        Assert.Empty(service.Jobs.Flips.Pending);
    }

    [Fact]
    public async Task CancelOrTimeoutSkipsTheBacks()
    {
        var (service, sink, id) = SubmitTwoSided();
        var flip = await Eventually(() => service.Jobs.Flips.Pending.FirstOrDefault(), f => f is not null);
        Assert.True(service.Jobs.Flips.Answer(flip!.Code, false));
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Contains("front sides only", job.Message);
        Assert.Single(sink.Jobs);

        var (slow, slowSink, slowId) = SubmitTwoSidedWithTimeout(TimeSpan.FromMilliseconds(200));
        var timedOut = await Eventually(() => slow.Jobs.Get(slowId)!, j => JobState.IsTerminal(j.State));
        Assert.Contains("no Continue within 10 minutes", timedOut.Message);
        Assert.Single(slowSink.Jobs);
    }

    private static (IppPrinterService, RecordingSink, int) SubmitTwoSidedWithTimeout(TimeSpan timeout)
    {
        var (service, sink) = Service(ByHand);
        service.Jobs.Flips.Timeout = timeout;
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("sides", IppValue.Str(IppTag.Keyword, "two-sided-short-edge"))), Pdf);
        return (service, sink, response.Int("job-id")!.Value);
    }

    [Fact]
    public async Task CancelJobWhileWaitingCancelsIt()
    {
        var (service, _, id) = SubmitTwoSided();
        await Eventually(() => service.Jobs.Flips.Pending.Count, c => c == 1);
        Send(service, Request(IppOperation.CancelJob, Uri, operationAttributes: g => g.Add("job-id", IppValue.Int(id))));
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Canceled, job.State);
        Assert.Empty(service.Jobs.Flips.Pending);
    }

    [Fact]
    public async Task PhonePageContinuesTheJob()
    {
        var (service, sink) = Service(ByHand);
        var server = new IppHttpServer(service);
        server.Start([0]);
        await using var _ = server;
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("sides", IppValue.Str(IppTag.Keyword, "two-sided-long-edge"))), Pdf);
        int id = response.Int("job-id")!.Value;
        var flip = await Eventually(() => service.Jobs.Flips.Pending.FirstOrDefault(), f => f is not null);

        async Task<(string Head, string Body)> Raw(string raw)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(raw));
            var (head, body) = await Http.ReadResponse(stream);
            return (head, Encoding.UTF8.GetString(body));
        }

        var unknown = await Raw("GET /flip/nope HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 404", unknown.Head);
        var page = await Raw($"GET /flip/{flip!.Code} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", page.Head);
        Assert.Contains("Flip the pages", page.Body);
        Assert.Contains("no-store", page.Head);
        const string form = "action=continue";
        var posted = await Raw($"POST /flip/{flip.Code} HTTP/1.1\r\nHost: x\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: {form.Length}\r\nConnection: close\r\n\r\n{form}");
        Assert.Contains("Printing the back sides", posted.Body);
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(2, sink.Jobs.Count);
    }
}
