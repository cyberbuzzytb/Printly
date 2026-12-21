using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Printly.Core.Ipp;
using Printly.Core.Mdns;
using Printly.Core.Raster;
using static Printly.Core.Tests.Ipp;

namespace Printly.Core.Tests;

public class HttpServerTests
{
    private static async Task<(IppHttpServer Server, IppPrinterService Service, RecordingSink Sink)> Start()
    {
        var (service, sink) = Service();
        var server = new IppHttpServer(service);
        server.Start([0]);
        await Task.Yield();
        return (server, service, sink);
    }

    private static byte[] Post(string path, byte[] body, string extra = "") =>
        [.. Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/ipp\r\nContent-Length: {body.Length}\r\n{extra}\r\n"), .. body];

    [Fact]
    public async Task ServesSeveralRequestsOnOneKeepAliveConnection()
    {
        var (server, _, sink) = await Start();
        await using var _ = server;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        string uri = $"ipp://localhost:{server.Port}/ipp/print/hp-ink-tank-310-series";

        await stream.WriteAsync(Post("/ipp/print/hp-ink-tank-310-series", IppCodec.Encode(Request(IppOperation.GetPrinterAttributes, uri))));
        var (head1, body1) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 200", head1);
        Assert.Contains("keep-alive", head1);
        Assert.Equal(IppStatus.Ok, IppCodec.Parse(body1).Code);

        await stream.WriteAsync(Post("/ipp/print/hp-ink-tank-310-series", WithDocument(Request(IppOperation.PrintJob, uri, 2), Pdf), "Expect: 100-continue\r\n"));
        var (head2, body2) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 200", head2);
        Assert.Equal(IppStatus.Ok, IppCodec.Parse(body2).Code);
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        Assert.Single(sink.Jobs);
    }

    [Fact]
    public async Task AcceptsChunkedUploads()
    {
        var (server, _, sink) = await Start();
        await using var _ = server;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        var body = WithDocument(Request(IppOperation.PrintJob, $"ipp://localhost:{server.Port}/ipp/print/hp-ink-tank-310-series"), Pdf);
        var chunked = new MemoryStream();
        chunked.Write(Encoding.ASCII.GetBytes("POST /ipp/print/hp-ink-tank-310-series HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\nTransfer-Encoding: chunked\r\n\r\n"));
        for (int i = 0; i < body.Length; i += 10)
        {
            int n = Math.Min(10, body.Length - i);
            chunked.Write(Encoding.ASCII.GetBytes($"{n:x};ext=1\r\n")); chunked.Write(body, i, n); chunked.Write("\r\n"u8);
        }
        chunked.Write("0\r\nX-Trailer: 1\r\n\r\n"u8);
        await stream.WriteAsync(chunked.ToArray());
        var (head, reply) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Equal(IppStatus.Ok, IppCodec.Parse(reply).Code);
        await Eventually(() => sink.Jobs.Count, c => c == 1);
        Assert.Equal(Pdf, sink.Jobs.Single().Document);
    }

    [Theory]
    [InlineData("POST /ipp/print/x HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\nContent-Length: 10\r\nTransfer-Encoding: chunked\r\n\r\n", "400")]
    [InlineData("POST /ipp/print/x HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\n\r\n", "411")]
    [InlineData("POST /ipp/print/x HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\nContent-Length: 999999999999\r\n\r\n", "413")]
    [InlineData("POST /ipp/print/x HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\n", "400")]
    [InlineData("GARBAGE\r\n\r\n", "400")]
    public async Task RejectsBadFraming(string request, string status)
    {
        var (server, _, _) = await Start();
        await using var _ = server;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var (head, _) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 " + status, head);
    }

    [Fact]
    public async Task MalformedIppGetsIppBadRequestNotACrash()
    {
        var (server, _, _) = await Start();
        await using var _ = server;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Post("/ipp/print/x", [2, 0, 0, 11, 0, 0, 0, 9, 1, 0x47, 0, 200]));
        var (head, body) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 200", head);
        var reply = IppCodec.Parse(body);
        Assert.Equal(IppStatus.BadRequest, reply.Code);
        Assert.Equal(9, reply.RequestId);
    }

    [Fact]
    public async Task StatusPageListsPrinters()
    {
        var (server, _, _) = await Start();
        await using var _ = server;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        var (head, body) = await Http.ReadResponse(stream);
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Contains("Office Laser (2nd floor)", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public void FallsBackWhenPortIsBusy()
    {
        using var blocker = new TcpListener(IPAddress.Any, 0);
        blocker.Start();
        int busy = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var (service, _) = Service();
        var server = new IppHttpServer(service);
        server.Start([busy, 0]);
        Assert.NotEqual(busy, server.Port);
        Assert.Equal(server.Port, service.Port);
        server.DisposeAsync().AsTask().Wait();
    }
}

public class MdnsTests
{
    private static readonly IPAddress Local = IPAddress.Parse("192.168.1.20");

    private static MdnsResponder Responder()
    {
        var routes = PrinterRoutes.Build([Color]);
        return new MdnsResponder("PRINTSERVER.local", () => [new ServiceAdvertisement("HP Ink Tank 310 series @ PRINTSERVER", 631,
            AirPrintTxt.Build(Color, "ipp/print/" + routes.Keys.Single(), "PRINTSERVER.local", 631))]);
    }

    private static byte[] Query(string name, ushort type, bool unicastResponse = false)
    {
        var s = new MemoryStream();
        s.Write([0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        s.Write(MdnsResponder.NameBytes(name));
        s.Write([(byte)(type >> 8), (byte)type, (byte)(unicastResponse ? 0x80 : 0), 1]);
        return s.ToArray();
    }

    [Fact]
    public void AnswersAirPrintBrowseWithFullRecordSet()
    {
        var response = Responder().BuildResponse(Query("_universal._sub._ipp._tcp.local", 12), new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5353), Local, out bool unicast)!;
        Assert.False(unicast);
        var records = Parse(response);
        Assert.Contains(records, r => r.Type == 12 && r.Name == "_universal._sub._ipp._tcp.local");
        Assert.Contains(records, r => r.Type == 33);
        var txt = records.Single(r => r.Type == 16);
        Assert.Contains("rp=ipp/print/hp-ink-tank-310-series", txt.Text);
        var a = records.Single(r => r.Type == 1);
        Assert.Equal(Local.GetAddressBytes(), a.Data);
    }

    [Fact]
    public void LegacyUnicastQueryGetsEchoedIdAndQuestion()
    {
        var query = Query("_ipp._tcp.local", 12);
        var response = Responder().BuildResponse(query, new IPEndPoint(IPAddress.Parse("192.168.1.50"), 50000), Local, out bool unicast)!;
        Assert.True(unicast);
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(response));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4)));
    }

    [Fact]
    public void IgnoresUnrelatedQueriesAndResponses()
    {
        var responder = Responder();
        Assert.Null(responder.BuildResponse(Query("_airplay._tcp.local", 12), new IPEndPoint(Local, 5353), Local, out _));
        var asResponse = Query("_ipp._tcp.local", 12); asResponse[2] = 0x84;
        Assert.Null(responder.BuildResponse(asResponse, new IPEndPoint(Local, 5353), Local, out _));
    }

    [Fact]
    public void SurvivesRandomPackets()
    {
        var responder = Responder();
        var random = new Random(99);
        var basis = Query("_ipp._tcp.local", 12);
        for (int i = 0; i < 20_000; i++)
        {
            var packet = (byte[])basis.Clone();
            for (int f = 0; f < 4; f++) packet[random.Next(packet.Length)] = (byte)random.Next(256);
            try { responder.BuildResponse(packet, new IPEndPoint(Local, 5353), Local, out _); }
            catch (InvalidDataException) { }
        }
    }

    [Fact]
    public void LongNamesAreTruncatedToValidLabels()
    {
        string label = MdnsResponder.DnsLabel(new string('é', 80) + ".x");
        Assert.True(Encoding.UTF8.GetByteCount(label) <= 63);
        Assert.DoesNotContain('.', label);
    }

    private sealed record Rr(string Name, ushort Type, byte[] Data)
    {
        public List<string> Text { get { var list = new List<string>(); for (int p = 0; p < Data.Length;) { int n = Data[p++]; list.Add(Encoding.UTF8.GetString(Data, p, n)); p += n; } return list; } }
    }

    private static List<Rr> Parse(byte[] packet)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6)) + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(8)) + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10));
        int p = 12; var list = new List<Rr>();
        for (int i = 0; i < count; i++)
        {
            string name = MdnsResponder.ReadName(packet, ref p);
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(p)); p += 8;
            int len = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(p)); p += 2;
            list.Add(new(name, type, packet.AsSpan(p, len).ToArray())); p += len;
        }
        return list;
    }
}

public class UrfTests
{
    internal static byte[] Page(byte bpp, int width, int height, byte[] rows)
    {
        var s = new MemoryStream();
        var header = new byte[32];
        header[0] = bpp; header[1] = (byte)(bpp == 8 ? 0 : 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), (uint)height);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(20), 300);
        s.Write(header); s.Write(rows);
        return s.ToArray();
    }

    internal static byte[] Document(params byte[][] pages)
    {
        var s = new MemoryStream();
        s.Write("UNIRAST\0"u8); s.Write([0, 0, 0, (byte)pages.Length]);
        foreach (var page in pages) s.Write(page);
        return s.ToArray();
    }

    [Fact]
    public void DecodesRgbRepeatLiteralAndFill()
    {
        // 4x2 page. Row 0 (repeated twice): 1 red pixel repeated twice, then literal green+blue.
        byte[] rows = [0x01, 0x01, 0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0x00, 0xFF];
        var page = UrfDecoder.Decode(Document(Page(24, 4, 2, rows)), new(), default).Single();
        Assert.Equal(RasterFormat.Rgb24, page.Format);
        Assert.Equal(new byte[] { 255, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 }, page.Pixels[..12]);
        Assert.Equal(page.Pixels[..12], page.Pixels[12..]);

        // Fill-to-end (0x80) produces white.
        var white = UrfDecoder.Decode(Document(Page(8, 3, 1, [0x00, 0x00, 0x10, 0x80])), new(), default).Single();
        Assert.Equal(new byte[] { 0x10, 0xFF, 0xFF }, white.Pixels);
    }

    [Theory]
    [InlineData(new byte[] { 0x05, 0x00, 0x10 })]       // repeat count beyond height
    [InlineData(new byte[] { 0x00, 0x7F, 0x10 })]       // run beyond width
    [InlineData(new byte[] { 0x00, 0x00 })]             // truncated
    public void RejectsCorruptPages(byte[] rows) =>
        Assert.ThrowsAny<Exception>(() => UrfDecoder.Decode(Document(Page(8, 3, 1, rows)), new(), default).ToList());

    [Fact]
    public void EnforcesPixelLimit() =>
        Assert.Throws<InvalidDataException>(() => UrfDecoder.Decode(Document(Page(8, 20000, 20000, [0x00, 0x80])), new(MaxPixels: 1000), default).ToList());

    [Fact]
    public void RandomCorruptionNeverEscapesAsUnexpectedException()
    {
        var valid = Document(Page(24, 4, 2, [0x01, 0x01, 0xFF, 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00, 0x00, 0x00, 0xFF]));
        var random = new Random(5);
        for (int i = 0; i < 20_000; i++)
        {
            var bytes = (byte[])valid.Clone();
            bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            try { UrfDecoder.Decode(bytes, new(MaxPixels: 10_000_000), default).ToList(); }
            catch (InvalidDataException) { }
            catch (NotSupportedException) { }
            catch (OverflowException) { }
        }
    }
}
