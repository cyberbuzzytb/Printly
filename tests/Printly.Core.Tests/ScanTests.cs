using System.Text;
using Printly.Core;

namespace Printly.Core.Tests;

public class ScanTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xC0, 0, 11, 8, 0x01, 0x2C, 0x00, 0xC8, 1, 1, 0x11, 0, 0xFF, 0xD9]; // 200 x 300 gray

    private sealed class Backend : IScannerBackend
    {
        public TaskCompletionSource? Gate;
        public int Scans;
        public Task<IReadOnlyList<ScannerInfo>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ScannerInfo>>([new("usb:1", "HP <Ink> \"Tank\"")]);
        public async Task<ScanImage> ScanAsync(ScanOptions options, CancellationToken token)
        {
            Interlocked.Increment(ref Scans);
            if (Gate is not null) await Gate.Task.WaitAsync(token);
            return new ScanImage(Jpeg, options.Dpi);
        }
    }

    private static HttpClient Client(int port) => new() { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    private static HttpRequestMessage Post(string path) { var m = new HttpRequestMessage(HttpMethod.Post, path); m.Headers.Add("X-Printly", "scan"); return m; }

    private static async Task WithServer(ScanDesk desk, Func<HttpClient, Task> test)
    {
        var (service, _) = Ipp.Service();
        await using var server = new IppHttpServer(service) { Scans = desk };
        server.Start([0]);
        using var client = Client(server.Port);
        await test(client);
    }

    [Fact]
    public Task ScansAndSavesAPdfOverHttp() => WithServer(new ScanDesk(new Backend(), () => true), async http =>
    {
        Assert.Contains("Scan another page", await http.GetStringAsync("/scan"));
        using var list = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/scan/scanners"));
        Assert.Equal("HP <Ink> \"Tank\"", list.RootElement[0].GetProperty("name").GetString());

        var ids = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            var reply = await http.SendAsync(Post("/scan/start?scanner=usb%3A1&color=1&dpi=300"));
            Assert.Equal(200, (int)reply.StatusCode);
            ids.Add(await reply.Content.ReadAsStringAsync());
        }
        Assert.Equal(Jpeg, await http.GetByteArrayAsync($"/scan/page/{ids[0]}.jpg"));
        string pdf = Encoding.Latin1.GetString(await http.GetByteArrayAsync("/scan/Scan.pdf?pages=" + string.Join(',', ids)));
        Assert.StartsWith("%PDF-", pdf);
        Assert.Contains("/Count 2", pdf);
        Assert.Contains("/MediaBox [0 0 48 72]", pdf); // 200 x 300 pixels at 300 dpi

        await http.SendAsync(Post("/scan/forget/" + ids[0]));
        Assert.Equal(404, (int)(await http.GetAsync($"/scan/page/{ids[0]}.jpg")).StatusCode);
    });

    [Fact]
    public async Task OtherSitesAndUnknownScannersCannotScan()
    {
        var backend = new Backend();
        await WithServer(new ScanDesk(backend, () => true), async http =>
        {
            Assert.Equal(403, (int)(await http.PostAsync("/scan/start?scanner=usb:1&dpi=300", null)).StatusCode);
            var rebound = new HttpRequestMessage(HttpMethod.Get, "/scan"); rebound.Headers.Host = "evil.example";
            Assert.Equal(403, (int)(await http.SendAsync(rebound)).StatusCode);
            Assert.Equal(409, (int)(await http.SendAsync(Post("/scan/start?scanner=--help&dpi=300"))).StatusCode);
            Assert.Equal(409, (int)(await http.SendAsync(Post("/scan/start?scanner=usb:1&dpi=9999"))).StatusCode);
        });
        Assert.Equal(0, backend.Scans);
    }

    [Fact]
    public Task OffMeansOff() => WithServer(new ScanDesk(new Backend(), () => false), async http =>
        Assert.Equal(404, (int)(await http.GetAsync("/scan")).StatusCode));

    [Fact]
    public async Task OneScanAtATimeAndPagesExpire()
    {
        var now = DateTimeOffset.UnixEpoch.AddYears(50);
        var backend = new Backend { Gate = new() };
        var desk = new ScanDesk(backend, () => true, () => now);
        var options = new ScanOptions("usb:1", true, 300);
        var first = desk.ScanAsync(options, default);
        await Ipp.Eventually(() => backend.Scans, n => n == 1);
        await Assert.ThrowsAsync<ScanException>(() => desk.ScanAsync(options, default));
        backend.Gate.SetResult();
        string id = await first;
        Assert.NotNull(desk.Page(id));
        now += ScanDesk.Keep + TimeSpan.FromSeconds(1);
        Assert.Null(desk.Page(id));
        Assert.Null(desk.Pdf([id]));
    }

    [Theory]
    [InlineData("192.168.1.5:631", true)]
    [InlineData("[fe80::1]:631", true)]
    [InlineData("PC.local:631", true)]
    [InlineData("pc", true)]
    [InlineData("pc.local.evil.com", false)]
    [InlineData("", false)]
    public void OnlyAnswersToThisPcsNames(string host, bool ok) => Assert.Equal(ok, ScanPages.IsThisPc(host, "pc.local"));

    [Fact]
    public void BrokenJpegsAreRejected()
    {
        Assert.Equal(new JpegInfo(200, 300, 1), JpegInfo.Read(Jpeg));
        for (int n = 0; n < 17; n++) Assert.Null(JpegInfo.Read(Jpeg.AsSpan(0, n)));
    }

    [Fact]
    public Task SetupGuideNamesThePrintersSafely()
    {
        var odd = Ipp.Color with { DisplayName = "</script><b>Desk" };
        var (service, _) = Ipp.Service(odd);
        return Serve(service, async http =>
        {
            string page = await http.GetStringAsync("/setup");
            Assert.DoesNotContain("</script><b>", page);
            Assert.Contains("\\u003Cb\\u003EDesk", page);
            Assert.Contains("org.mopria.printplugin", page);
        });
    }

    [Fact]
    public async Task PagesCarryTheHomeScreenIcon()
    {
        var (service, _) = Ipp.Service(Ipp.Color);
        await Serve(service, async client =>
        {
            foreach (string page in new[] { "/", "/setup", "/flip" }) Assert.Contains("rel=\"apple-touch-icon\" href=\"/icon.png\"", await client.GetStringAsync(page));
            foreach (string icon in new[] { "/icon.png", "/icon-512.png", "/apple-touch-icon.png", "/apple-touch-icon-precomposed.png", "/favicon.ico" })
            {
                using var response = await client.GetAsync(icon);
                Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
                Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], (await response.Content.ReadAsByteArrayAsync())[..4]);
            }
            using var manifest = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/manifest.webmanifest"));
            Assert.Equal("standalone", manifest.RootElement.GetProperty("display").GetString());
            // Phones open the manifest's start address, so the flip page must not have one.
            Assert.DoesNotContain("manifest.webmanifest", await client.GetStringAsync("/flip"));
        });
    }

    private static async Task Serve(IppPrinterService service, Func<HttpClient, Task> test)
    {
        await using var server = new IppHttpServer(service);
        server.Start([0]);
        using var client = Client(server.Port);
        await test(client);
    }

    [Theory]
    [InlineData(14, 21)]
    [InlineData(26, 25)]
    [InlineData(106, 41)]
    public void QrCodeUsesTheSmallestSizeThatFits(int length, int size) => Assert.Equal(size, QrCode.SvgPath(new string('a', length)).Size);

    [Fact]
    public void QrCodeRefusesLongText() => Assert.Throws<ArgumentException>(() => QrCode.Encode(new string('a', 107)));
}
