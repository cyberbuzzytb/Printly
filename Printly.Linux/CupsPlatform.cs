using System.Net.Http.Headers;
using System.Net.Sockets;
using Printly.Core;
using Printly.Core.Ipp;
using Printly.Core.Raster;
using Printly.Host;
using static Printly.Core.Ipp.IppValue;

namespace Printly.Linux;

/// <summary>
/// Linux: discovers CUPS queues with CUPS-Get-Printers and forwards each job to CUPS with IPP Print-Job,
/// so CUPS filters and drivers do the device work. Talks to CUPS over its local socket.
/// </summary>
internal sealed class CupsPlatform : IPrinterPlatform
{
    private const ushort CupsGetPrinters = 0x4002;
    // CUPS normally holds port 631, so Printly starts at 8631 on Linux.
    public IReadOnlyList<int> IppPorts { get; } = [8631, 8632, 18631];
    public string Name => "Linux (CUPS)";
    private readonly CupsClient cups = new();

    public async Task<List<PlatformPrinter>> EnumerateAsync(Action<string> log, CancellationToken token)
    {
        var request = CupsClient.Request(CupsGetPrinters, "ipp://localhost/", op => op.Add("requested-attributes",
            new[] { "printer-name", "printer-make-and-model", "printer-location", "printer-state", "printer-state-reasons", "printer-state-message",
                "color-supported", "sides-supported", "media-supported", "media-default", "printer-type", "device-uri", "document-format-supported" }
            .Select(k => Str(IppTag.Keyword, k)).ToArray()));
        IppMessage response;
        try { response = await cups.SendAsync("/", request, [], token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or IppParseException)
        {
            log("CUPS unreachable: " + ex.Message);
            return [];
        }
        if (response.Code == 0x0406) return []; // no printers
        if (response.Code >= 0x0400) { log($"CUPS-Get-Printers failed status=0x{response.Code:X4}"); return []; }

        var result = new List<PlatformPrinter>();
        foreach (var group in response.Groups.Where(g => g.Tag == IppTag.PrinterGroup))
        {
            string? Get(string name) => group.Attributes.FirstOrDefault(a => a.Name == name)?.String;
            IEnumerable<string> All(string name) => group.Attributes.FirstOrDefault(a => a.Name == name)?.Strings ?? [];
            string? name = Get("printer-name");
            if (string.IsNullOrEmpty(name)) continue;
            int type = group.Attributes.FirstOrDefault(a => a.Name == "printer-type")?.Int ?? 0;
            int state = group.Attributes.FirstOrDefault(a => a.Name == "printer-state")?.Int ?? 3;
            string device = Get("device-uri") ?? "";
            var media = All("media-supported").Where(m => MediaCatalog.FindKnown(m) is not null).Distinct().ToArray();
            // Label and receipt printers: offer the driver's own sizes, since few or none are well known.
            if (media.Length < MediaCatalog.FewKnownSizes)
                media = media.Concat(All("media-supported").Where(m => MediaCatalog.Find(m) is not null).Take(MediaCatalog.MaxOwnSizes)).Distinct().ToArray();
            var formats = All("document-format-supported").ToHashSet(StringComparer.OrdinalIgnoreCase);
            string defaultMedia = Get("media-default") is { } d && media.Contains(d) ? d : media.FirstOrDefault() ?? MediaCatalog.FallbackPwg;
            result.Add(new PlatformPrinter(
                name,
                Get("printer-make-and-model") ?? "CUPS printer",
                Get("printer-location") ?? "",
                StatusText(state, All("printer-state-reasons").ToList(), Get("printer-state-message")),
                group.Attributes.FirstOrDefault(a => a.Name == "color-supported")?.First?.AsBool() ?? false,
                All("sides-supported").Any(s => s.StartsWith("two-sided", StringComparison.Ordinal)),
                IsVirtual: device.StartsWith("cups-pdf:", StringComparison.OrdinalIgnoreCase) || device.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || (type & 0x0001) != 0,
                IsConnection: (type & 0x0002) != 0,
                media,
                defaultMedia)
            {
                Native = new CupsQueue(formats.Contains("image/urf"), formats.Contains("image/pwg-raster")),
                DriverAdvice = DriverAdvice(Get("printer-make-and-model") ?? "", device),
            });
        }
        return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>HP printers need HPLIP's driver for reliable printing; other queues only get a hint when CUPS uses a generic or raw driver.</summary>
    internal static string? DriverAdvice(string makeAndModel, string device)
    {
        if (device.StartsWith("cups-pdf:", StringComparison.OrdinalIgnoreCase) || device.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        bool hp = makeAndModel.StartsWith("HP ", StringComparison.OrdinalIgnoreCase) || makeAndModel.Contains("Hewlett", StringComparison.OrdinalIgnoreCase)
            || device.StartsWith("hp:", StringComparison.OrdinalIgnoreCase) || device.Contains("HP%20", StringComparison.OrdinalIgnoreCase);
        bool hplip = makeAndModel.Contains("hpcups", StringComparison.OrdinalIgnoreCase) || makeAndModel.Contains("hplip", StringComparison.OrdinalIgnoreCase)
            || makeAndModel.Contains("hpijs", StringComparison.OrdinalIgnoreCase) || device.StartsWith("hp:", StringComparison.OrdinalIgnoreCase);
        bool generic = makeAndModel.Length == 0 || makeAndModel.Contains("Generic", StringComparison.OrdinalIgnoreCase) || makeAndModel.Contains("Local Raw", StringComparison.OrdinalIgnoreCase)
            || makeAndModel.Contains("Raw Queue", StringComparison.OrdinalIgnoreCase);
        bool driverless = makeAndModel.Contains("driverless", StringComparison.OrdinalIgnoreCase) || makeAndModel.Contains("IPP Everywhere", StringComparison.OrdinalIgnoreCase);
        if (driverless) return null; // the printer itself speaks IPP; no driver needed
        if (hp && !hplip)
            return "Required: install HPLIP, HP's printer driver for Linux (for example: sudo apt install hplip), then set this printer up again with hp-setup. Without it, this HP printer may print badly or not at all.";
        return generic ? "CUPS is using a generic driver for this printer. Install the printer maker's Linux driver (or use a driverless IPP Everywhere queue) for the best results. Phones never need a driver." : null;
    }

    private static string StatusText(int state, List<string> reasons, string? message)
    {
        if (state == 5) return string.IsNullOrWhiteSpace(message) ? "Stopped" : "Stopped: " + message;
        string reason = reasons.FirstOrDefault(r => r != "none") ?? "";
        if (reason.Contains("offline", StringComparison.Ordinal)) return "Offline";
        if (reason.StartsWith("media-empty", StringComparison.Ordinal)) return "Out of paper";
        if (reason.StartsWith("media-jam", StringComparison.Ordinal)) return "Paper jam";
        if (reason.StartsWith("marker-supply-low", StringComparison.Ordinal) || reason.StartsWith("toner-low", StringComparison.Ordinal)) return "Ink or toner low";
        if (reason.StartsWith("marker-supply-empty", StringComparison.Ordinal) || reason.StartsWith("toner-empty", StringComparison.Ordinal)) return "Out of ink or toner";
        return state == 4 ? "Printing" : "Ready";
    }

    public IPrintSink CreateSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) => new CupsSink(cups, lookup, log);
    public IScannerBackend? CreateScanner(string spoolDirectory, Action<string> log) => new SaneScanner(log);

    internal sealed record CupsQueue(bool AcceptsUrf, bool AcceptsPwg);

    private sealed class CupsSink(CupsClient cups, Func<string, PlatformPrinter?> lookup, Action<string> log) : IPrintSink
    {
        public async Task PrintAsync(PrintJobRequest job, CancellationToken token)
        {
            var printer = lookup(job.PrinterName) ?? throw new InvalidOperationException($"The CUPS queue '{job.PrinterName}' no longer exists.");
            byte[] document = job.Document;
            string format = job.Format;
            if (format == "image/urf" && printer.Native is CupsQueue { AcceptsUrf: false }
                || format == "image/pwg-raster" && printer.Native is CupsQueue { AcceptsPwg: false })
            {
                // A queue that cannot read this raster format (e.g. CUPS without cups-filters) gets a PDF instead.
                using var pdf = new MemoryStream();
                UrfToPdf.Convert(document, pdf, new RasterLimits(), token);
                document = pdf.ToArray();
                format = "application/pdf";
            }
            string uri = "ipp://localhost/printers/" + Uri.EscapeDataString(printer.Name);
            var request = CupsClient.Request(IppOperation.PrintJob, uri, op => op
                .Add("job-name", Str(IppTag.Name, job.JobName))
                .Add("document-format", Str(IppTag.MimeMediaType, format)),
                user: job.UserName);
            var attrs = request.Group(IppTag.JobGroup)
                .Add("copies", Int(job.Options.Copies))
                .Add("sides", Str(IppTag.Keyword, job.Options.Pass == DuplexPass.All ? job.Options.SheetSides() : "one-sided"))
                .Add("print-color-mode", Str(IppTag.Keyword, job.Options.ColorMode))
                .Add("print-quality", Int(job.Options.Quality, IppTag.Enum))
                .Add("print-scaling", Str(IppTag.Keyword, job.Options.Scaling is "auto-fit" ? "auto" : job.Options.Scaling));
            if (printer.Media.Contains(job.Options.Media)) attrs.Add("media", Str(IppTag.Keyword, job.Options.Media));
            else if (printer.Media.Count > 0 && MediaCatalog.Find(job.Options.Media) is { } own) // a size the owner added
                attrs.Add("media", Str(IppTag.Name, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Custom.{own.WidthHundredthsMm / 100.0:0.##}x{own.HeightHundredthsMm / 100.0:0.##}mm")));
            // Left to itself, CUPS turns landscape pages inside a 2 by 2 grid without reordering them, so they read 3, 1, 4, 2.
            if ((job.Options.Orientation ?? (job.Options.PagesPerSheet == 4 ? 3 : null)) is int orientation) attrs.Add("orientation-requested", Int(orientation, IppTag.Enum));
            if (job.Options.PagesPerSheet > 1) attrs.Add("number-up", Int(job.Options.PagesPerSheet));
            // Two-sided by hand: CUPS's own filters pick odd or even pages and the order (cups-filters page-set/outputorder).
            if (job.Options.Pass == DuplexPass.Fronts) attrs.Add("page-set", Str(IppTag.Name, "odd"));
            if (job.Options.Pass == DuplexPass.Backs)
            {
                attrs.Add("page-set", Str(IppTag.Name, "even"));
                if (job.Options.BacksReversed) attrs.Add("outputorder", Str(IppTag.Name, "reverse"));
            }
            if (job.Options.Pass == DuplexPass.Fronts && format is "image/jpeg" or "image/png") job.Report.BackSides = 0;
            if (job.Format == "application/pdf" && job.Options.PageRanges is { Count: > 0 } pages) attrs.Add(new IppAttribute("page-ranges", pages.Select(r => IppValue.Range(r.First, r.Last)).ToList()));

            var response = await cups.SendAsync("/printers/" + Uri.EscapeDataString(printer.Name), request, document, token);
            if (response.Code >= 0x0400)
                throw new InvalidOperationException($"CUPS refused the job: {response.String("status-message") ?? "status 0x" + response.Code.ToString("X4")}");
            if (job.Report.WaitUntilPrinted && response.Int("job-id") is int cupsJob)
                job.Report.Printed = await WaitUntilPrintedAsync(printer.Name, cupsJob, job, token);
            else if (response.Int("job-id") is int handedOver) job.Report.Check = t => CheckAsync(printer.Name, handedOver, job.UserName, t);
            log($"PRINTED job={job.JobId} printer={printer.Name} cups-job={response.Int("job-id")} format={format} media={job.Options.Media} sides={job.Options.Sides} color={job.Options.ColorMode} copies={job.Options.Copies} pages={PageRange.Describe(job.Options.PageRanges)} pass={job.Options.Pass} confirmed={job.Report.Printed}");
        }

        /// <summary>One look at a job that was only handed over.</summary>
        private async Task<QueueProgress?> CheckAsync(string queue, int cupsJob, string user, CancellationToken token)
        {
            string name = Uri.EscapeDataString(queue);
            IppMessage state;
            try
            {
                state = await cups.SendAsync("/printers/" + name, CupsClient.Request(IppOperation.GetJobAttributes, "ipp://localhost/printers/" + name, op => op
                    .Add("job-id", Int(cupsJob))
                    .Add(new IppAttribute("requested-attributes", Str(IppTag.Keyword, "job-state"), Str(IppTag.Keyword, "job-printer-state-message"))), user: user), [], token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { return null; }
            if (state.Code >= 0x0400) return null;
            string why = state.String("job-printer-state-message") is { Length: > 0 } m ? ": " + m : "";
            return state.Int("job-state") switch
            {
                9 => new(Printed: true),
                7 => new(Removed: true),
                8 => new(Problem: "CUPS could not print it" + why),
                6 => new(Problem: "The printer needs attention" + why),
                4 => new(Problem: "It is held in the print queue"),
                5 => new(),
                3 => new(Waiting: true),
                _ => null,
            };
        }

        /// <summary>Follows the CUPS job until it completes, so a two-sided-by-hand flip is only asked for once the paper is out.</summary>
        private async Task<bool> WaitUntilPrintedAsync(string queue, int cupsJob, PrintJobRequest job, CancellationToken token)
        {
            string uri = "ipp://localhost/printers/" + Uri.EscapeDataString(queue);
            string path = "/printers/" + Uri.EscapeDataString(queue);
            string? last = null;
            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    try { await cups.SendAsync(path, CupsClient.Request(IppOperation.CancelJob, uri, op => op.Add("job-id", Int(cupsJob)), user: job.UserName), [], CancellationToken.None); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { }
                    token.ThrowIfCancellationRequested();
                }
                IppMessage state;
                try
                {
                    state = await cups.SendAsync(path, CupsClient.Request(IppOperation.GetJobAttributes, uri, op => op
                        .Add("job-id", Int(cupsJob))
                        .Add(new IppAttribute("requested-attributes", Str(IppTag.Keyword, "job-state"), Str(IppTag.Keyword, "job-printer-state-message"))), user: job.UserName), [], token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { continue; }
                if (state.Code >= 0x0400) return false;
                switch (state.Int("job-state"))
                {
                    case 9: return true;
                    case 7: throw new InvalidOperationException("The job was canceled in CUPS.");
                    case 8: throw new InvalidOperationException("CUPS could not print the job" + (state.String("job-printer-state-message") is { Length: > 0 } why ? ": " + why : "."));
                    case null: return false;
                    case int s:
                        string message = s switch
                        {
                            5 => "Printing",
                            6 => "The printer needs attention" + (state.String("job-printer-state-message") is { Length: > 0 } m ? ": " + m : ""),
                            4 => "Held in the CUPS queue",
                            _ => "Waiting in the CUPS queue",
                        };
                        if (message != last) { last = message; job.Report.Status?.Invoke(message); }
                        break;
                }
                try { await Task.Delay(1000, token); } catch (OperationCanceledException) { }
            }
        }
    }
}

/// <summary>IPP over HTTP to the local CUPS scheduler, preferring its Unix socket.</summary>
internal sealed class CupsClient
{
    private static int requestId;
    private readonly HttpClient http;
    private readonly string baseUri;

    public CupsClient()
    {
        string? server = Environment.GetEnvironmentVariable("CUPS_SERVER");
        string socket = server is { Length: > 0 } && server.StartsWith('/') ? server : "/run/cups/cups.sock";
        if (server is { Length: > 0 } && !server.StartsWith('/'))
        {
            http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            baseUri = "http://" + (server.Contains(':') ? server : server + ":631");
        }
        else if (File.Exists(socket) || !File.Exists("/var/run/cups/cups.sock"))
        {
            http = UnixSocketClient(socket);
            baseUri = "http://localhost";
        }
        else
        {
            http = UnixSocketClient("/var/run/cups/cups.sock");
            baseUri = "http://localhost";
        }
    }

    private static HttpClient UnixSocketClient(string path)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token); }
                catch (SocketException)
                {
                    // No socket (CUPS configured for TCP only): fall back to localhost:631.
                    socket.Dispose();
                    var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await tcp.ConnectAsync("localhost", 631, token);
                    return new NetworkStream(tcp, ownsSocket: true);
                }
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    public static IppMessage Request(ushort operation, string printerUri, Action<IppGroup>? operationAttributes = null, string user = "printly")
    {
        var message = new IppMessage { Major = 2, Minor = 0, Code = operation, RequestId = Interlocked.Increment(ref requestId) };
        var op = message.Group(IppTag.OperationGroup)
            .Add("attributes-charset", Str(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", Str(IppTag.NaturalLanguage, "en"))
            .Add("printer-uri", Str(IppTag.Uri, printerUri))
            .Add("requesting-user-name", Str(IppTag.Name, string.IsNullOrWhiteSpace(user) ? "printly" : user));
        operationAttributes?.Invoke(op);
        return message;
    }

    public async Task<IppMessage> SendAsync(string path, IppMessage request, byte[] document, CancellationToken token)
    {
        byte[] head = IppCodec.Encode(request);
        var body = new byte[head.Length + document.Length];
        head.CopyTo(body, 0); document.CopyTo(body, head.Length);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        using var response = await http.PostAsync(baseUri + path, content, token);
        response.EnsureSuccessStatusCode();
        return IppCodec.Parse(await response.Content.ReadAsByteArrayAsync(token));
    }
}
