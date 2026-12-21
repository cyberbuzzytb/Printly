using System.Text;
using Printly.Core.Ipp;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

public class CodecTests
{
    [Fact]
    public void RoundTripsNestedCollectionsAndMultipleValues()
    {
        var message = new IppMessage { Code = IppOperation.PrintJob, RequestId = 7 };
        message.Group(IppTag.OperationGroup).Add("attributes-charset", IppValue.Str(IppTag.Charset, "utf-8"));
        message.Group(IppTag.JobGroup)
            .Add("media-col", IppValue.Collection(
                new IppAttribute("media-size", IppValue.Collection(new IppAttribute("x-dimension", IppValue.Int(21000)), new IppAttribute("y-dimension", IppValue.Int(29700)))),
                new IppAttribute("media-type", IppValue.Str(IppTag.Keyword, "stationery"))))
            .Add("sides-supported", IppValue.Str(IppTag.Keyword, "one-sided"), IppValue.Str(IppTag.Keyword, "two-sided-long-edge"));

        var bytes = IppCodec.Encode(message).Concat("DATA"u8.ToArray()).ToArray();
        var parsed = IppCodec.Parse(bytes);

        Assert.Equal(7, parsed.RequestId);
        var mediaCol = parsed.Find("media-col")!;
        var size = mediaCol.Member("media-size")!.First!.Members!;
        Assert.Equal(21000, size.Single(a => a.Name == "x-dimension").Int);
        Assert.Equal("stationery", mediaCol.Member("media-type")!.String);
        Assert.Equal(["one-sided", "two-sided-long-edge"], parsed.Find("sides-supported")!.Strings);
        Assert.Equal("DATA", Encoding.ASCII.GetString(bytes, parsed.DataOffset, bytes.Length - parsed.DataOffset));
    }

    [Theory]
    [InlineData(new byte[] { 2, 0, 0, 11, 0, 0, 0, 1 })]                          // no end tag
    [InlineData(new byte[] { 2, 0, 0, 11, 0, 0, 0, 1, 0x47, 0, 5, 0x61 })]        // truncated name
    [InlineData(new byte[] { 2, 0, 0, 11, 0, 0, 0, 1, 0x47, 0, 0, 0, 0, 3 })]     // value before any group
    [InlineData(new byte[] { 2, 0, 0, 11, 0, 0, 0, 1, 1, 0x37, 0, 0, 0, 0, 3 })]  // end-collection outside collection
    [InlineData(new byte[] { 2, 0, 0, 11, 0, 0, 0, 1, 1, 0x34, 0, 1, 0x61, 0, 0, 3 })] // unterminated collection
    public void RejectsMalformedMessages(byte[] bytes) => Assert.Throws<IppParseException>(() => IppCodec.Parse(bytes));

    [Fact]
    public void RandomInputOnlyEverThrowsParseErrors()
    {
        var random = new Random(1234);
        var valid = IppCodec.Encode(Request(IppOperation.GetPrinterAttributes, "ipp://h/ipp/print/x"));
        for (int i = 0; i < 20_000; i++)
        {
            var bytes = (byte[])valid.Clone();
            int flips = random.Next(1, 6);
            for (int f = 0; f < flips; f++) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            if (random.Next(4) == 0) bytes = bytes[..random.Next(bytes.Length)];
            try { IppCodec.Parse(bytes); }
            catch (IppParseException) { }
        }
    }
}

public class PrinterServiceTests
{
    private const string Uri = "ipp://testhost.local:631/ipp/print/hp-ink-tank-310-series";

    [Fact]
    public void ReportsConsistentAirPrintCapabilities()
    {
        var (service, _) = Service();
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri));
        Assert.Equal(IppStatus.Ok, response.Code);
        Assert.Equal(3, response.Int("printer-state"));
        Assert.Equal(Uri, response.String("printer-uri-supported"));
        Assert.Contains("image/urf", response.Find("document-format-supported")!.Strings);
        Assert.Equal(IppPrinterService.UrfCapabilities(Color), response.Find("urf-supported")!.Strings);
        Assert.Null(response.Find("media-col-database")); // only when requested explicitly
        Assert.StartsWith("urn:uuid:", response.String("printer-uuid"));
        var txt = Mdns.AirPrintTxt.Build(Color, "ipp/print/hp-ink-tank-310-series", "testhost.local", 631);
        Assert.Contains("URF=" + string.Join(',', response.Find("urf-supported")!.Strings), txt);
        Assert.Contains("UUID=" + response.String("printer-uuid")!["urn:uuid:".Length..], txt);
    }

    [Fact]
    public void HonoursRequestedAttributes()
    {
        var (service, _) = Service();
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, Uri, operationAttributes: g =>
            g.Add("requested-attributes", IppValue.Str(IppTag.Keyword, "printer-state"), IppValue.Str(IppTag.Keyword, "media-col-database"))));
        var names = response.Groups.Single(g => g.Tag == IppTag.PrinterGroup).Attributes.Select(a => a.Name).ToArray();
        Assert.Equal(["printer-state", "media-col-database"], names.OrderBy(n => n == "media-col-database").ToArray());
    }

    [Theory]
    [InlineData("/ipp/print/hp-ink-tank-310-series")]
    [InlineData("/ipp/HP%20Ink%20Tank%20310%20series")]      // Printly 0.2 record
    [InlineData("/ipp/HP%2520Ink%2520Tank%2520310%2520series")] // same, re-escaped by iOS
    public void ResolvesCurrentAndLegacyPaths(string path)
    {
        var (service, _) = Service();
        Assert.Equal(Color.Name, service.Resolve(path, null)?.Name);
    }

    [Fact]
    public void UnknownPrinterIsNotFound()
    {
        var (service, _) = Service();
        var response = Send(service, Request(IppOperation.GetPrinterAttributes, "ipp://h/ipp/print/nope"), path: "/ipp/print/nope");
        Assert.Equal(IppStatus.NotFound, response.Code);
    }

    [Fact]
    public async Task PrintJobRespondsImmediatelyThenCompletes()
    {
        var (service, sink) = Service();
        sink.Gate = new TaskCompletionSource();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: g => g.Add("job-name", IppValue.Str(IppTag.Name, "Boarding pass"))), Pdf);
        Assert.Equal(IppStatus.Ok, response.Code);
        int id = response.Int("job-id")!.Value;
        Assert.True(response.Int("job-state") is JobState.Pending or JobState.Processing);

        sink.Gate.SetResult();
        var job = await Eventually(() => service.Jobs.Get(id)!, j => j.State == JobState.Completed);
        Assert.Equal(JobState.Completed, job.State);
        var printed = Assert.Single(sink.Jobs);
        Assert.Equal("Boarding pass", printed.JobName);
        Assert.Equal("application/pdf", printed.Format);
        Assert.Equal("iso_a4_210x297mm", printed.Options.Media);
        Assert.Equal("tester", printed.UserName);
    }

    [Fact]
    public async Task DetectsFormatWhenClientSendsOctetStream()
    {
        var (service, sink) = Service();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: g => g.Add("document-format", IppValue.Str(IppTag.MimeMediaType, "application/octet-stream"))), Pdf);
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        Assert.Equal("application/pdf", sink.Jobs.Single().Format);
        Assert.Equal(IppStatus.Ok, response.Code);
    }

    [Fact]
    public void RejectsUnsupportedFormat()
    {
        var (service, _) = Service();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, operationAttributes: g => g.Add("document-format", IppValue.Str(IppTag.MimeMediaType, "application/postscript"))), "%!PS"u8.ToArray());
        Assert.Equal(IppStatus.DocumentFormatNotSupported, response.Code);
    }

    [Fact]
    public async Task UsesPaperSizeFromMediaCol()
    {
        var (service, sink) = Service();
        Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g.Add("media-col", IppValue.Collection(
            new IppAttribute("media-size", IppValue.Collection(new IppAttribute("x-dimension", IppValue.Int(21590)), new IppAttribute("y-dimension", IppValue.Int(27940))))))), Pdf);
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        Assert.Equal("na_letter_8.5x11in", sink.Jobs.Single().Options.Media);
    }

    [Fact]
    public async Task SubstitutesUnsupportedValuesAndSaysSo()
    {
        var (service, sink) = Service();
        var response = Send(service, Request(IppOperation.PrintJob, Uri, jobAttributes: g => g
            .Add("sides", IppValue.Str(IppTag.Keyword, "two-sided-long-edge")) // HP 310 has no duplex
            .Add("copies", IppValue.Int(2))), Pdf);
        Assert.Equal(IppStatus.OkIgnoredOrSubstituted, response.Code);
        Assert.NotNull(response.Find(IppTag.UnsupportedGroup, "sides"));
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        Assert.Equal("one-sided", sink.Jobs.Single().Options.Sides);
        Assert.Equal(2, sink.Jobs.Single().Options.Copies);
    }

    [Fact]
    public async Task CreateJobThenSendDocument()
    {
        var (service, sink) = Service();
        var created = Send(service, Request(IppOperation.CreateJob, Uri));
        int id = created.Int("job-id")!.Value;
        var sent = Send(service, Request(IppOperation.SendDocument, Uri, operationAttributes: g => g
            .Add("job-id", IppValue.Int(id)).Add("last-document", IppValue.Bool(true))), Pdf);
        Assert.Equal(IppStatus.Ok, sent.Code);
        Assert.Equal(id, sent.Int("job-id"));
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        // A second Send-Document for the same job (an iOS retry) must not print twice.
        var again = Send(service, Request(IppOperation.SendDocument, Uri, operationAttributes: g => g
            .Add("job-id", IppValue.Int(id)).Add("last-document", IppValue.Bool(true))), Pdf);
        Assert.Equal(IppStatus.NotPossible, again.Code);
        await Task.Delay(100);
        Assert.Single(sink.Jobs);
    }

    [Fact]
    public async Task CancelPendingJobNeverPrints()
    {
        var (service, sink) = Service();
        sink.Gate = new TaskCompletionSource();
        int first = Send(service, Request(IppOperation.PrintJob, Uri), Pdf).Int("job-id")!.Value;
        int second = Send(service, Request(IppOperation.PrintJob, Uri), Pdf).Int("job-id")!.Value;
        var cancel = Send(service, Request(IppOperation.CancelJob, Uri, operationAttributes: g => g.Add("job-id", IppValue.Int(second))));
        Assert.Equal(IppStatus.Ok, cancel.Code);
        sink.Gate.SetResult();
        await Eventually(() => service.Jobs.Get(first)!.State, s => s == JobState.Completed);
        await Task.Delay(100);
        Assert.Single(sink.Jobs);
        Assert.Equal(JobState.Canceled, service.Jobs.Get(second)!.State);
        var again = Send(service, Request(IppOperation.CancelJob, Uri, operationAttributes: g => g.Add("job-id", IppValue.Int(second))));
        Assert.Equal(IppStatus.NotPossible, again.Code);
    }

    [Fact]
    public async Task FailedPrintIsReportedAsAborted()
    {
        var (service, sink) = Service();
        sink.Fail = new InvalidDataException("bad pdf");
        int id = Send(service, Request(IppOperation.PrintJob, Uri), Pdf).Int("job-id")!.Value;
        var job = await Eventually(() => service.Jobs.Get(id)!, j => JobState.IsTerminal(j.State));
        Assert.Equal(JobState.Aborted, job.State);
        Assert.Equal("document-format-error", job.Reason);
        var attrs = Send(service, Request(IppOperation.GetJobAttributes, Uri, operationAttributes: g => g.Add("job-id", IppValue.Int(id))));
        Assert.Equal(JobState.Aborted, attrs.Int("job-state"));
    }

    [Fact]
    public async Task GetJobsSeparatesCompletedAndActive()
    {
        var (service, sink) = Service();
        int id = Send(service, Request(IppOperation.PrintJob, Uri), Pdf).Int("job-id")!.Value;
        await Eventually(() => service.Jobs.Get(id)!.State, s => s == JobState.Completed);
        var active = Send(service, Request(IppOperation.GetJobs, Uri));
        Assert.DoesNotContain(active.Groups, g => g.Tag == IppTag.JobGroup);
        var done = Send(service, Request(IppOperation.GetJobs, Uri, operationAttributes: g => g.Add("which-jobs", IppValue.Str(IppTag.Keyword, "completed"))));
        var group = Assert.Single(done.Groups, g => g.Tag == IppTag.JobGroup);
        Assert.Equal(["job-id", "job-uri"], group.Attributes.Select(a => a.Name));
    }

    [Fact]
    public async Task GetJobsWithMyJobsOnlyListsTheRequestersJobs()
    {
        var (service, _) = Service();
        int id = Send(service, Request(IppOperation.PrintJob, Uri), Pdf).Int("job-id")!.Value; // submitted as "tester"
        await Eventually(() => service.Jobs.Get(id)!.State, s => JobState.IsTerminal(s));
        IppMessage Jobs(string user) => Send(service, Request(IppOperation.GetJobs, Uri, operationAttributes: g =>
        {
            g.Attributes.RemoveAll(a => a.Name == "requesting-user-name");
            g.Add("requesting-user-name", IppValue.Str(IppTag.Name, user))
             .Add("which-jobs", IppValue.Str(IppTag.Keyword, "all"))
             .Add("my-jobs", IppValue.Bool(true));
        }));
        Assert.Single(Jobs("tester").Groups, g => g.Tag == IppTag.JobGroup);
        Assert.DoesNotContain(Jobs("someone-else").Groups, g => g.Tag == IppTag.JobGroup);
    }

    [Fact]
    public void ValidatesRequestHeaderRules()
    {
        var (service, _) = Service();
        var bad = new IppMessage { Code = IppOperation.GetPrinterAttributes, RequestId = 1 };
        bad.Group(IppTag.OperationGroup).Add("printer-uri", IppValue.Str(IppTag.Uri, Uri));
        Assert.Equal(IppStatus.BadRequest, Send(service, bad).Code);
        var zeroId = Request(IppOperation.GetPrinterAttributes, Uri, id: 0);
        Assert.Equal(IppStatus.BadRequest, Send(service, zeroId).Code);
        var unknownOp = Request(0x0039, Uri);
        Assert.Equal(IppStatus.OperationNotSupported, Send(service, unknownOp).Code);
    }

    [Fact]
    public void SlugsAreStableUniqueAndUrlSafe()
    {
        var routes = PrinterRoutes.Build([new SharedPrinter { Name = "HP 1" }, new SharedPrinter { Name = "HP-1" }, new SharedPrinter { Name = "Brother  HL·L2350DW (Kitchen)" }, new SharedPrinter { Name = "打印机" }]);
        Assert.Equal(4, routes.Count);
        Assert.All(routes.Keys, k => Assert.Matches("^[a-z0-9-]+$", k));
        Assert.Contains("brother-hl-l2350dw-kitchen", routes.Keys);
    }
}
