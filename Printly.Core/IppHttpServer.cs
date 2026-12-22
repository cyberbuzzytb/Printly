using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Printly.Core.Ipp;

namespace Printly.Core;

/// <summary>Minimal, bounded HTTP/1.1 server for IPP (RFC 8010 section 4 / RFC 9112).</summary>
public sealed class IppHttpServer : IAsyncDisposable
{
    public static readonly int[] DefaultPorts = [631, 8631, 8632, 18631];
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxConnections = 64;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromMinutes(5);

    private readonly IppPrinterService service;
    private readonly Action<string> log;
    private readonly SemaphoreSlim connectionSlots = new(MaxConnections);
    private readonly CancellationTokenSource stop = new();
    private TcpListener? listener;
    private Task? acceptLoop;

    public IppHttpServer(IppPrinterService service, Action<string>? log = null)
    {
        this.service = service; this.log = log ?? (_ => { });
    }

    public int Port { get; private set; }

    /// <summary>Serves the scan page when set and turned on.</summary>
    public ScanDesk? Scans { get; init; }

    /// <summary>Binds the first free port in <paramref name="ports"/> and starts accepting connections.</summary>
    public void Start(IReadOnlyList<int>? ports = null)
    {
        if (acceptLoop is not null) throw new InvalidOperationException("The server is already running.");
        SocketException? last = null;
        foreach (int port in ports ?? DefaultPorts)
        {
            var candidate = CreateListener(port);
            try { candidate.Start(128); }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { last = ex; candidate.Stop(); continue; }
            catch (SocketException) when (candidate.LocalEndpoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // IPv6 present but unusable (disabled binding, policy): fall back to IPv4 on the same port.
                candidate.Stop();
                candidate = new TcpListener(IPAddress.Any, port);
                Exclusive(candidate);
                try { candidate.Start(128); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { last = ex; candidate.Stop(); continue; }
            }
            listener = candidate; Port = ((IPEndPoint)candidate.LocalEndpoint).Port; break;
        }
        if (listener is null) throw new InvalidOperationException($"Printly could not use TCP ports {string.Join(", ", ports ?? DefaultPorts)}. Another print server may be using them.", last);
        service.Port = Port;
        log($"LISTEN port={Port}");
        acceptLoop = AcceptLoopAsync(stop.Token);
    }

    private static TcpListener CreateListener(int port)
    {
        TcpListener listener;
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                listener = new TcpListener(IPAddress.IPv6Any, port);
                listener.Server.DualMode = true;
                Exclusive(listener);
                return listener;
            }
            catch (SocketException) { }
        }
        listener = new TcpListener(IPAddress.Any, port);
        Exclusive(listener);
        return listener;
    }

    /// <summary>
    /// On Windows a dual-mode [::] socket can bind a port that another program already holds on 0.0.0.0,
    /// leaving IPv4 clients talking to the other program. Exclusive use makes that bind fail so Printly
    /// moves to its next port instead.
    /// </summary>
    private static void Exclusive(TcpListener listener)
    {
        if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener!.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) when (!token.IsCancellationRequested) { log("ACCEPT-ERROR " + ex.SocketErrorCode); await Task.Delay(100, CancellationToken.None); continue; }
            catch (SocketException) { break; }
            if (!connectionSlots.Wait(0)) { client.Dispose(); log("REJECT too-many-connections"); continue; }
            _ = Task.Run(async () =>
            {
                try { await ServeConnectionAsync(client, token); }
                finally { connectionSlots.Release(); client.Dispose(); }
            }, CancellationToken.None);
        }
    }

    private async Task ServeConnectionAsync(TcpClient client, CancellationToken token)
    {
        string remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        client.NoDelay = true;
        using var stream = client.GetStream();
        try
        {
            while (!token.IsCancellationRequested)
            {
                HttpRequestHead? head;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    idle.CancelAfter(IdleTimeout);
                    try { head = await ReadHeadAsync(stream, idle.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
                }
                if (head is null) return;
                bool keepAlive;
                using (var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    bodyTimeout.CancelAfter(BodyTimeout);
                    keepAlive = await HandleAsync(stream, head, remote, bodyTimeout.Token);
                }
                if (!keepAlive) return;
            }
        }
        catch (HttpProtocolException ex)
        {
            log($"HTTP-ERROR remote={remote} {ex.Status} {ex.Message}");
            try { await WriteResponseAsync(stream, ex.Status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message), false, CancellationToken.None); } catch { }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception ex) { log($"ERROR remote={remote} {ex.GetType().Name}: {ex.Message}"); }
    }

    private async Task<bool> HandleAsync(NetworkStream stream, HttpRequestHead head, string remote, CancellationToken token)
    {
        string shown = head.Target.Contains("/flip/", StringComparison.Ordinal) ? head.Target[..(head.Target.IndexOf("/flip/", StringComparison.Ordinal) + 6)] + "…" : head.Target;
        if (shown.StartsWith("/scan/", StringComparison.Ordinal)) shown = "/scan/…"; // page ids are private
        log($"HTTP remote={remote} {head.Method} {shown} length={head.ContentLength?.ToString(CultureInfo.InvariantCulture) ?? "-"} chunked={head.Chunked} expect={head.ExpectContinue}");
        bool keepAlive = head.KeepAlive;
        string path = head.Target;
        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "ipp") path = absolute.PathAndQuery;

        if ((path.StartsWith("/flip/", StringComparison.Ordinal) || path == "/flip" || path.StartsWith("/flip?", StringComparison.Ordinal)) && head.Method is "GET" or "HEAD" or "POST")
            return await FlipAsync(stream, head, path, keepAlive, token);

        if (ScanPages.Handles(path))
        {
            await DrainAsync(stream, head, token);
            var scan = await ScanPages.HandleAsync(Scans, head, path, service.HostName, log, token);
            await WriteResponseAsync(stream, scan.Status, scan.Type, head.Method == "HEAD" ? [] : scan.Body, keepAlive, token, scan.Body.Length,
                extraHeaders: "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\nX-Content-Type-Options: nosniff\r\n" + scan.Extra);
            return keepAlive;
        }

        if (head.Method == "POST")
        {
            if (head.ContentLength is long declared && declared > service.MaxDocumentBytes + 64 * 1024)
                throw new HttpProtocolException(413, "The print job is larger than Printly's limit.");
            if (!head.ContentType.StartsWith("application/ipp", StringComparison.OrdinalIgnoreCase))
            {
                await DrainAsync(stream, head, token);
                await WriteResponseAsync(stream, 400, "text/plain; charset=utf-8", "Content-Type must be application/ipp."u8.ToArray(), keepAlive, token);
                return keepAlive;
            }
            if (head.ExpectContinue) await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
            byte[] body = await ReadBodyAsync(stream, head, service.MaxDocumentBytes + 64 * 1024, token);
            byte[] reply;
            try
            {
                var request = IppCodec.Parse(body);
                log($"IPP remote={remote} v={request.Major}.{request.Minor} op=0x{request.Code:X4} id={request.RequestId} uri={request.String("printer-uri") ?? request.String("job-uri")} format={request.String("document-format")} bytes={body.Length - request.DataOffset}");
                var response = service.Handle(request, body, new IppRequestContext(path, head.Host, remote));
                log($"IPP-RESPONSE id={request.RequestId} status=0x{response.Code:X4} message={response.String("status-message")}");
                reply = IppCodec.Encode(response);
            }
            catch (IppParseException ex)
            {
                log($"IPP-PARSE-ERROR remote={remote} {ex.Message}");
                reply = BadRequest(body, ex.Message);
            }
            await WriteResponseAsync(stream, 200, "application/ipp", reply, keepAlive, token);
            return keepAlive;
        }

        await DrainAsync(stream, head, token);
        if (head.Method is "GET" or "HEAD")
        {
            string clean = path.Split('?')[0];
            if (clean == "/" || clean.StartsWith("/ipp/print", StringComparison.OrdinalIgnoreCase))
            {
                var page = Encoding.UTF8.GetBytes(StatusPage());
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", head.Method == "HEAD" ? [] : page, keepAlive, token, page.Length);
                return keepAlive;
            }
            if (clean is "/setup" or "/setup/")
            {
                var guide = SetupPage.Render(service.Routes.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase), service.HostName);
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", head.Method == "HEAD" ? [] : guide, keepAlive, token, guide.Length,
                    extraHeaders: "Cache-Control: no-store\r\nX-Frame-Options: DENY\r\n");
                return keepAlive;
            }
            await WriteResponseAsync(stream, 404, "text/plain; charset=utf-8", "Not found."u8.ToArray(), keepAlive, token);
            return keepAlive;
        }
        if (head.Method == "OPTIONS")
        {
            await WriteResponseAsync(stream, 200, "text/plain; charset=utf-8", [], keepAlive, token, extraHeaders: "Allow: GET, HEAD, OPTIONS, POST\r\n");
            return keepAlive;
        }
        await WriteResponseAsync(stream, 405, "text/plain; charset=utf-8", "Method not allowed."u8.ToArray(), keepAlive, token, extraHeaders: "Allow: GET, HEAD, OPTIONS, POST\r\n");
        return keepAlive;
    }

    private static byte[] BadRequest(byte[] body, string message)
    {
        var response = new IppMessage
        {
            Major = body.Length > 0 && body[0] is 1 or 2 ? body[0] : (byte)2,
            Minor = body.Length > 1 ? body[1] : (byte)0,
            Code = IppStatus.BadRequest,
            RequestId = body.Length >= 8 ? System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(4)) : 0,
        };
        response.Group(IppTag.OperationGroup)
            .Add("attributes-charset", IppValue.Str(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", IppValue.Str(IppTag.NaturalLanguage, "en"))
            .Add("status-message", IppValue.Str(IppTag.Text, message.Length > 255 ? message[..255] : message));
        return IppCodec.Encode(response);
    }

    /// <summary>
    /// The phone-friendly "flip the stack, then Continue" page for manual two-sided jobs. The random code in the
    /// address is the only key, so it works from any browser on the network without a password.
    /// </summary>
    private async Task<bool> FlipAsync(NetworkStream stream, HttpRequestHead head, string path, bool keepAlive, CancellationToken token)
    {
        string code = path.StartsWith("/flip/", StringComparison.Ordinal) ? path["/flip/".Length..].Split('?', '/')[0] : "";
        var flips = service.Jobs.Flips;
        string? done = null;
        if (head.Method == "POST" && code.Length > 0)
        {
            byte[] body = await ReadBodyAsync(stream, head, 4096, token);
            string form = Encoding.ASCII.GetString(body);
            bool proceed = form.Contains("action=continue", StringComparison.Ordinal);
            bool cancel = form.Contains("action=cancel", StringComparison.Ordinal);
            if ((proceed || cancel) && flips.Answer(code, proceed))
            {
                log($"FLIP code={code[..4]}… {(proceed ? "continue" : "cancel")}");
                done = proceed ? "Printing the back sides now." : "Canceled. Only the front sides were printed.";
            }
        }
        else await DrainAsync(stream, head, token);

        var sb = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<meta name=\"apple-mobile-web-app-title\" content=\"Printly flip\"><title>Printly: flip the pages</title>"
            + "<style>body{font:17px/1.5 system-ui,-apple-system,sans-serif;max-width:30em;margin:2em auto;padding:0 1.2em;color:#1d1b26}h1{font-size:1.4em}"
            + "button{font:inherit;width:100%;padding:.9em;border-radius:12px;border:0;margin:.4em 0;cursor:pointer}.go{background:#0e7490;color:#fff;font-weight:600}.no{background:#eee}"
            + "section{border-top:1px solid #8884;margin-top:1.2em}.hint{opacity:.7;font-size:.9em}"
            + "@media(prefers-color-scheme:dark){body{background:#14131a;color:#ece9f5}.no{background:#2d2a3a;color:#ece9f5}}</style>");
        int status = 200;
        if (code.Length == 0)
        {
            // The page to keep open or add to the Home Screen: phones can't open a page by themselves when a job reaches the flip.
            var waiting = flips.Pending;
            if (waiting.Count == 0) sb.Append("<meta http-equiv=\"refresh\" content=\"5\">");
            sb.Append("</head><body>");
            if (waiting.Count == 0)
                sb.Append("<h1>Nothing to flip right now</h1><p>Keep this page open, or add it to your Home Screen (Share, then Add to Home Screen). ")
                  .Append("When the front sides of a two-sided job have printed, a Continue button shows up here.</p><p class=\"hint\">This page checks again every few seconds.</p>");
            else
            {
                sb.Append("<h1>Flip the pages</h1><p class=\"hint\">Two-sided printing by hand is an alpha feature.</p>");
                foreach (var flip in waiting) AppendFlip(sb, flip, "/flip/" + flip.Code, waiting.Count > 1);
            }
        }
        else
        {
            var flip = flips.Find(code);
            sb.Append("</head><body>");
            if (done is not null) sb.Append("<h1>").Append(done).Append("</h1><p><a href=\"/flip\">Back to the flip page</a></p>");
            else if (flip is null) { status = 404; sb.Append("<h1>Nothing to continue</h1><p>This job already finished or was canceled.</p><p><a href=\"/flip\">Open the flip page</a></p>"); }
            else { sb.Append("<h1>Flip the pages</h1>"); AppendFlip(sb, flip, "", false); }
        }
        var page = Encoding.UTF8.GetBytes(sb.Append("</body></html>").ToString());
        await WriteResponseAsync(stream, status, "text/html; charset=utf-8", head.Method == "HEAD" ? [] : page, keepAlive, token, page.Length,
            extraHeaders: "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n");
        return keepAlive;
    }

    /// <summary>The flip, drawn: printed stack, turned over sideways like a book page, back into the tray.</summary>
    private const string FlipPicture =
        "<svg viewBox=\"0 0 320 150\" role=\"img\" aria-label=\"Turn the printed stack over sideways, like a book page, and put it back in the tray\" style=\"width:100%;max-width:26em;display:block;margin:1em auto\">"
        + "<defs><marker id=\"a\" viewBox=\"0 0 10 10\" refX=\"8\" refY=\"5\" markerWidth=\"7\" markerHeight=\"7\" orient=\"auto-start-reverse\"><path d=\"M0 0L10 5L0 10z\" fill=\"#0e7490\"/></marker></defs>"
        + "<g font-family=\"system-ui,sans-serif\" font-size=\"11\" text-anchor=\"middle\" fill=\"currentColor\">"
        + "<rect x=\"30\" y=\"20\" width=\"70\" height=\"96\" rx=\"4\" fill=\"#fff\" stroke=\"#555\"/>"
        + "<path d=\"M42 36h46M42 48h46M42 60h36M42 72h46M42 84h30\" stroke=\"#0e7490\" stroke-width=\"3\"/>"
        + "<text x=\"65\" y=\"108\" fill=\"#555\" font-size=\"9\">TOP \u2191 printed</text>"
        + "<path d=\"M108 50 C 140 10, 180 10, 212 50\" fill=\"none\" stroke=\"#0e7490\" stroke-width=\"3\" marker-end=\"url(#a)\"/>"
        + "<text x=\"160\" y=\"62\">turn over sideways</text><text x=\"160\" y=\"76\">(like a book page)</text>"
        + "<rect x=\"220\" y=\"20\" width=\"70\" height=\"96\" rx=\"4\" fill=\"#e8e8e8\" stroke=\"#555\"/>"
        + "<text x=\"255\" y=\"64\" fill=\"#555\">blank side</text><text x=\"255\" y=\"78\" fill=\"#555\">now showing</text>"
        + "<text x=\"255\" y=\"108\" fill=\"#555\" font-size=\"9\">TOP \u2191 still at top</text>"
        + "<text x=\"160\" y=\"140\">then load it like blank paper</text></g></svg>";

    private void AppendFlip(StringBuilder sb, PendingFlip flip, string action, bool several)
    {
        string printer = service.Routes.Values.FirstOrDefault(p => p.Name == flip.Printer)?.Title ?? flip.Printer;
        if (several) sb.Append("<section>");
        sb.Append("<p>The front sides of <b>").Append(WebUtility.HtmlEncode(flip.JobName)).Append("</b> are printed on <b>").Append(WebUtility.HtmlEncode(printer)).Append("</b>.</p>")
          .Append(FlipPicture)
          .Append("<ol><li>Take the printed stack out without changing its order.</li><li>Turn it over like a book page (sideways, along the long edge). Don't spin it around: the top stays at the top.</li><li>Put it back in the paper tray with the blank sides where a blank sheet's printing side goes, then press Continue.</li></ol>")
          .Append("<form method=\"post\"").Append(action.Length > 0 ? " action=\"" + action + "\"" : "").Append("><button class=\"go\" name=\"action\" value=\"continue\">Continue: print the back sides</button>")
          .Append("<button class=\"no\" name=\"action\" value=\"cancel\">Cancel the back sides</button></form>")
          .Append(flip.Expires == DateTimeOffset.MaxValue ? "<p class=\"hint\">Take your time: the job waits until you press Continue or Cancel.</p>"
            : "<p class=\"hint\">If nobody presses Continue by " + flip.Expires.ToLocalTime().ToString("t", CultureInfo.CurrentCulture) + ", the back sides are skipped.</p>");
        if (several) sb.Append("</section>");
    }

    private string StatusPage()
    {
        var sb = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Printly</title></head><body style=\"font-family:system-ui,sans-serif;max-width:40em;margin:2em auto;padding:0 1em\"><h1>Printly</h1><p>These printers are shared with iPhone, iPad, Android, Mac and other devices on this network:</p><ul>");
        foreach (var printer in service.Routes.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            sb.Append("<li>").Append(WebUtility.HtmlEncode(printer.Title)).Append("</li>");
        return sb.Append("</ul><p><a href=\"/setup\">Help with printing from your phone</a></p>").Append(Scans is { Enabled: true } ? "<p><a href=\"/scan\">Scan a page</a></p>" : "").Append("</body></html>").ToString();
    }

    public static async Task DrainAsync(Stream stream, HttpRequestHead head, CancellationToken token)
    {
        if (head.Chunked || head.ContentLength > 0) await ReadBodyAsync(stream, head, 1024 * 1024, token);
    }

    public static async Task<byte[]> ReadBodyAsync(Stream stream, HttpRequestHead head, long limit, CancellationToken token)
    {
        if (head.Chunked) return await ReadChunkedAsync(stream, limit, token);
        long length = head.ContentLength ?? 0;
        if (length > limit) throw new HttpProtocolException(413, "Request body is too large.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return body;
    }

    private static async Task<byte[]> ReadChunkedAsync(Stream stream, long limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            string line = await ReadLineAsync(stream, token);
            string sizeText = line.Split(';')[0].Trim();
            if (sizeText.Length == 0 || sizeText.Length > 15 || !long.TryParse(sizeText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                throw new HttpProtocolException(400, "Invalid HTTP chunk size.");
            if (size > limit - output.Length) throw new HttpProtocolException(413, "Request body is too large.");
            if (size == 0)
            {
                int trailerBytes = 0;
                while ((line = await ReadLineAsync(stream, token)).Length != 0)
                    if ((trailerBytes += line.Length + 2) > MaxHeaderBytes) throw new HttpProtocolException(431, "HTTP trailers are too large.");
                return output.ToArray();
            }
            long remaining = size;
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, buffer.Length);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                output.Write(buffer, 0, count);
                remaining -= count;
            }
            if (await ReadLineAsync(stream, token) != "") throw new HttpProtocolException(400, "Missing HTTP chunk delimiter.");
        }
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var bytes = new List<byte>(32);
        var one = new byte[1];
        while (bytes.Count < MaxHeaderBytes)
        {
            await stream.ReadExactlyAsync(one, token);
            if (one[0] == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
            bytes.Add(one[0]);
        }
        throw new HttpProtocolException(400, "HTTP line is too long.");
    }

    /// <summary>Reads a request line and headers. Returns null when the peer closed the connection cleanly between requests.</summary>
    public static async Task<HttpRequestHead?> ReadHeadAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[MaxHeaderBytes];
        int length = 0;
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, token);
            if (n == 0)
            {
                if (length == 0) return null;
                throw new IOException("Connection closed inside HTTP headers.");
            }
            if (length == 0 && one[0] is (byte)'\r' or (byte)'\n') continue; // tolerate stray CRLF between requests (RFC 9112 2.2)
            if (length >= buffer.Length) throw new HttpProtocolException(431, "HTTP headers exceed 16 KB.");
            buffer[length++] = one[0];
            if (length >= 2 && buffer[length - 1] == '\n' && (buffer[length - 2] == '\n' || length >= 4 && buffer[length - 2] == '\r' && buffer[length - 3] == '\n' && buffer[length - 4] == '\r'))
                break;
        }
        return HttpRequestHead.Parse(Encoding.Latin1.GetString(buffer, 0, length));
    }

    public static async Task WriteResponseAsync(Stream stream, int status, string contentType, byte[] body, bool keepAlive, CancellationToken token, int? contentLength = null, string extraHeaders = "")
    {
        string reason = status switch { 200 => "OK", 204 => "No Content", 401 => "Unauthorized", 403 => "Forbidden", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", 411 => "Length Required", 413 => "Content Too Large", 431 => "Request Header Fields Too Large", 501 => "Not Implemented", _ => "Error" };
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nDate: {DateTime.UtcNow:R}\r\nServer: Printly/{typeof(IppHttpServer).Assembly.GetName().Version?.ToString(3)} IPP/2.0\r\n" +
            $"Content-Type: {contentType}\r\nContent-Length: {contentLength ?? body.Length}\r\n{extraHeaders}Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n");
        await stream.WriteAsync(header, token);
        if (body.Length > 0) await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        listener?.Stop();
        if (acceptLoop is not null) { try { await acceptLoop; } catch { } }
        stop.Dispose();
    }
}

public sealed class HttpProtocolException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record HttpRequestHead(string Method, string Target, string Version, Dictionary<string, string> Headers)
{
    public long? ContentLength { get; private init; }
    public bool Chunked { get; private init; }
    public bool ExpectContinue => Headers.TryGetValue("expect", out var v) && v.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
    public string Host => Headers.GetValueOrDefault("host", "");
    public string ContentType => Headers.GetValueOrDefault("content-type", "");
    public bool KeepAlive
    {
        get
        {
            string connection = Headers.GetValueOrDefault("connection", "").ToLowerInvariant();
            if (connection.Contains("close")) return false;
            return Version == "HTTP/1.1" || connection.Contains("keep-alive");
        }
    }

    public static HttpRequestHead Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[0].Length == 0 || first[1].Length == 0 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new HttpProtocolException(400, "Malformed HTTP request line.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t') throw new HttpProtocolException(400, "Obsolete HTTP header folding is not supported.");
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new HttpProtocolException(400, "Malformed HTTP header.");
            string key = line[..colon].Trim().ToLowerInvariant(), value = line[(colon + 1)..].Trim();
            if (key.Any(ch => ch is ' ' or '\t')) throw new HttpProtocolException(400, "Malformed HTTP header name.");
            if (key == "content-length" && headers.TryGetValue(key, out var existing) && existing != value) throw new HttpProtocolException(400, "Conflicting Content-Length headers.");
            headers[key] = headers.TryGetValue(key, out var prior) && key != "content-length" ? prior + ", " + value : value;
        }
        bool chunked = false;
        if (headers.TryGetValue("transfer-encoding", out var te))
        {
            var codings = te.Split(',').Select(c => c.Trim().ToLowerInvariant()).Where(c => c.Length > 0).ToArray();
            if (codings.Length == 0 || codings[^1] != "chunked" || codings.Length > 1) throw new HttpProtocolException(501, "Only chunked transfer coding is supported.");
            chunked = true;
        }
        long? contentLength = null;
        if (headers.TryGetValue("content-length", out var cl))
        {
            if (chunked) throw new HttpProtocolException(400, "Content-Length and Transfer-Encoding cannot both be sent.");
            if (!long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed)) throw new HttpProtocolException(400, "Invalid Content-Length.");
            contentLength = parsed;
        }
        if (first[0] == "POST" && !chunked && contentLength is null) throw new HttpProtocolException(411, "Content-Length is required.");
        return new HttpRequestHead(first[0], first[1], first[2], headers) { ContentLength = contentLength, Chunked = chunked };
    }
}
