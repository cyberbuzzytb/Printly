using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Printly;

internal sealed class PrintService : IAsyncDisposable
{
    private static readonly object LogLock = new();
    private static void Trace(string message)
    {
        try
        {
            lock (LogLock)
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Printly");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "protocol.log");
                if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                    File.Move(path, path + ".previous", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch { } // Diagnostics must not interrupt printing.
    }
    private static readonly int[] CandidatePorts = [631, 8631, 8632, 18631];
    public int Port { get; private set; } = CandidatePorts[0];
    public event Action<JobEntry>? JobChanged;
    public event Action<string>? Faulted;
    private readonly CancellationTokenSource stop = new();
    private MdnsAdvertiser? mdns;
    private readonly Func<IReadOnlyList<PrinterEntry>> printers;
    private readonly ConcurrentDictionary<int, JobSnapshot> jobs = new();
    private TcpListener? listener;
    private Task? acceptLoop;
    private Task? mdnsLoop;
    private int nextJobId;

    public PrintService(Func<IReadOnlyList<PrinterEntry>> printers)
    {
        this.printers = printers;
    }

    public string RouteFor(string printerName) => "ipp/" + Uri.EscapeDataString(printerName);
    public void Start()
    {
        if (acceptLoop is not null) return;
        listener = StartListener(out int selectedPort);
        Port = selectedPort;
        Trace($"START version={typeof(PrintService).Assembly.GetName().Version} port={Port} host={Environment.MachineName}.local");
        mdns = new MdnsAdvertiser(printers, RouteFor, () => Port);
        acceptLoop = AcceptLoopAsync(stop.Token);
        mdnsLoop = mdns!.RunAsync(stop.Token);
        _ = mdnsLoop.ContinueWith(task =>
        {
            if (task.IsFaulted) Faulted?.Invoke(task.Exception?.GetBaseException().Message ?? "Bonjour stopped unexpectedly.");
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private static TcpListener StartListener(out int selectedPort)
    {
        SocketException? lastError = null;
        foreach (int port in CandidatePorts)
        {
            var candidate = new TcpListener(IPAddress.Any, port);
            try
            {
                candidate.Start(64);
                selectedPort = port;
                return candidate;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                lastError = ex;
                candidate.Stop();
            }
        }
        throw new InvalidOperationException($"Printly could not bind TCP ports {string.Join(", ", CandidatePorts)}. Close another print server or application using these ports and try again.", lastError);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener!.AcceptTcpClientAsync(token);
                _ = HandleClientAsync(client, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                Trace($"CONNECT remote={client.Client.RemoteEndPoint}");
                client.NoDelay = true;
                using var stream = client.GetStream();
                var header = await ReadHeaderAsync(stream, token);
                var lines = Encoding.ASCII.GetString(header).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                var first = lines[0].Split(' ', 3);
                if (first.Length < 2) { await HttpError(stream, 400, "Bad Request", token); return; }
                string path = first[1];
                Trace($"HTTP remote={client.Client.RemoteEndPoint} method={first[0]} path={path}");
                if (first[0].Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)) { await WriteHttpAsync(stream, 200, "OK", "text/plain", [], token); return; }
                if (!first[0].Equals("POST", StringComparison.OrdinalIgnoreCase) || !path.StartsWith("/ipp/", StringComparison.OrdinalIgnoreCase)) { await HttpError(stream, 404, "Not Found", token); return; }
                int length = 0; bool expect = false; bool chunked = false;
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':'); if (colon <= 0) continue;
                    string key = line[..colon].Trim(); string value = line[(colon + 1)..].Trim();
                    if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !int.TryParse(value, out length)) length = 0;
                    if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) chunked = value.Equals("chunked", StringComparison.OrdinalIgnoreCase);
                    if (key.Equals("Expect", StringComparison.OrdinalIgnoreCase) && value.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) expect = true;
                }
                Trace($"FRAMING length={length} chunked={chunked} expect={expect}");
                if ((!chunked && length < 8) || length > 256 * 1024 * 1024) { await HttpError(stream, length > 256 * 1024 * 1024 ? 413 : 411, "Invalid Content Length", token); return; }
                if (expect) await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
                byte[] body;
                if (chunked) body = await ReadChunkedAsync(stream, token);
                else { body = new byte[length]; await ReadExactlyAsync(stream, body, token); }
                var request = IppCodec.Parse(body);
                Trace($"IPP remote={client.Client.RemoteEndPoint} version={request.Major}.{request.Minor} op=0x{request.Operation:X4} id={request.RequestId} uri={request.Text("printer-uri")} requested={string.Join(",", request.Attributes.Where(a => a.Name == "requested-attributes").Select(a => Encoding.UTF8.GetString(a.Value)))}");
                var queue = ResolveQueue(path, request);
                if (queue is null) { Trace("ERROR queue not found"); await HttpError(stream, 404, "Printer Not Found", token); return; }
                var responsePrinter = queue;
                string printerUri = $"ipp://{Environment.MachineName}.local:{Port}/{RouteFor(queue.Name)}";
                string name = request.Text("job-name") ?? Path.GetFileNameWithoutExtension(request.Text("document-name") ?? "Print job");
                if (string.IsNullOrWhiteSpace(name)) name = "Print job";
                int jobId = Interlocked.Increment(ref nextJobId);
                string format = (request.Text("document-format") ?? DetectFormat(request.Document)).Trim().ToLowerInvariant();
                ushort ippStatus = 0;
                switch (request.Operation)
                {
                    case 0x000b: // Get-Printer-Attributes
                    case 0x0004: // Validate-Job
                        break;
                    case 0x0002: // Print-Job
                        var printOptions = ParseOptions(request, new PrintOptions(Copies: queue.Copies, Sides: queue.Sides, ColorMode: queue.ColorMode, Media: PaperCatalog.MediaFor(queue.Paper), Quality: queue.Quality));
                        Trace($"SUBMIT job={jobId} copies={printOptions.Copies} bytes={request.Document.Length}");
                        jobs[jobId] = new(jobId, name, queue.Name, format, 5, DateTime.UtcNow, printOptions);
                        try
                        {
                            if (format is not ("application/pdf" or "image/urf" or "image/jpeg" or "image/png")) { ippStatus = 0x040a; jobs[jobId] = jobs[jobId] with { State = 8 }; }
                            else
                            {
                                await PrintPipeline.SendAsync(queue.Name, name, format, request.Document, printOptions, token);
                                jobs[jobId] = jobs[jobId] with { State = 9 };
                                JobChanged?.Invoke(new JobEntry { Time = DateTime.Now.ToString("g"), Name = name, Printer = queue.Name, Result = "Accepted by Windows" });
                            }
                        }
                        catch (Exception ex)
                        {
                            ippStatus = 0x0500;
                            jobs[jobId] = jobs[jobId] with { State = 8 };
                            JobChanged?.Invoke(new JobEntry { Time = DateTime.Now.ToString("g"), Name = name, Printer = queue.Name, Result = "Failed: " + ex.Message });
                        }
                        TrimJobs();
                        break;
                    case 0x0005: // Create-Job
                        jobs[jobId] = new(jobId, name, queue.Name, format, 3, DateTime.UtcNow, ParseOptions(request, new PrintOptions(Copies: queue.Copies, Sides: queue.Sides, ColorMode: queue.ColorMode, Media: PaperCatalog.MediaFor(queue.Paper), Quality: queue.Quality)));
                        TrimJobs();
                        break;
                    case 0x0006: // Send-Document
                        int requestedJobId = ReadInteger(request.Attributes, "job-id");
                        if (!jobs.TryGetValue(requestedJobId, out var pending) || pending.Printer != queue.Name || pending.State != 3) ippStatus = 0x0406;
                        else
                        {
                            jobId = requestedJobId;
                            if (!jobs.TryUpdate(jobId, pending with { State = 5 }, pending)) { ippStatus = 0x0406; break; }
                            Trace($"SUBMIT job={jobId} copies={MergeOptions(pending.Options, request).Copies} bytes={request.Document.Length}");
                            queue = printers().FirstOrDefault(p => p.Name == pending.Printer)!;
                            if (queue is null) ippStatus = 0x0406;
                            else
                            {
                                try { format = (request.Text("document-format") ?? pending.Format).Trim().ToLowerInvariant(); name = pending.Name; await PrintPipeline.SendAsync(queue.Name, name, format, request.Document, MergeOptions(pending.Options, request), token); jobs[jobId] = jobs[jobId] with { Format = format, State = 9 }; JobChanged?.Invoke(new JobEntry { Name = name, Printer = queue.Name, Result = "Accepted by Windows" }); }
                                catch (Exception ex) { ippStatus = 0x0500; jobs[jobId] = jobs[jobId] with { State = 8 }; JobChanged?.Invoke(new JobEntry { Name = name, Printer = queue.Name, Result = "Failed: " + ex.Message }); }
                            }
                        }
                        TrimJobs();
                        break;
                    case 0x000a: // Get-Jobs
                        break;
                    case 0x0009: // Get-Job-Attributes
                        int getJobId = ReadInteger(request.Attributes, "job-id");
                        jobId = getJobId;
                        if (!jobs.TryGetValue(getJobId, out var found) || found.Printer != queue.Name) ippStatus = 0x0406;
                        break;
                    case 0x0008: // Cancel-Job
                        int cancelJobId = ReadInteger(request.Attributes, "job-id");
                        jobId = cancelJobId;
                        if (!jobs.TryGetValue(cancelJobId, out var cancelTarget) || cancelTarget.Printer != queue.Name) ippStatus = 0x0406;
                        else if (cancelTarget.State == 3) jobs[cancelJobId] = cancelTarget with { State = 7 };
                        else ippStatus = 0x0408; // job-cancel-not-possible
                        break;
                    default:
                        ippStatus = 0x0501;
                        break;
                }
                IReadOnlyList<JobSnapshot> visibleJobs = jobs.Values.Where(j => queue is not null && j.Printer == queue.Name).OrderByDescending(j => j.CreatedAt).Take(50).ToArray();
                var response = IppCodec.Response(request, ippStatus, responsePrinter, printerUri, Port, name, jobId, format, visibleJobs);
                await WriteHttpAsync(stream, 200, "OK", "application/ipp", response, token);
                Trace($"RESPONSE id={request.RequestId} status=0x{ippStatus:X4} bytes={response.Length} printer={responsePrinter.Name} state={responsePrinter.IppState}");
            }
            catch (OperationCanceledException) { }
            catch (IOException ex) { Trace($"IO {ex.Message}"); }
            catch (Exception ex) { Trace($"ERROR {ex.GetType().Name}: {ex.Message}"); try { using var s = client.GetStream(); await HttpError(s, 400, "Bad Request", token); } catch { } }
        }
    }

    private void TrimJobs()
    {
        foreach (var old in jobs.Values.OrderByDescending(j => j.CreatedAt).Skip(100))
            jobs.TryRemove(old.Id, out _);
    }

    private PrinterEntry? ResolveQueue(string path, IppRequest request)
    {
        string selected = "";
        if (Uri.TryCreate(request.Text("printer-uri"), UriKind.Absolute, out var uri)) selected = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').LastOrDefault() ?? "");
        if (string.IsNullOrEmpty(selected)) selected = Uri.UnescapeDataString(path.Split('/').LastOrDefault() ?? "");
        var shared = printers().Where(p => p.Shared).ToList();
        if (selected is "print" or "ipp" or "") return shared.Count == 1 ? shared[0] : null;
                // iOS escapes an already escaped DNS-SD resource path. Prefer the exact
        // decoded name, then accept one extra escape layer for cached records.
        var match = shared.FirstOrDefault(p => p.Name.Equals(selected, StringComparison.OrdinalIgnoreCase));
        return match ?? shared.FirstOrDefault(p => p.Name.Equals(Uri.UnescapeDataString(selected), StringComparison.OrdinalIgnoreCase));
    }

    private static int ReadInteger(IEnumerable<IppAttribute> attrs, string name)
    {
        var value = attrs.FirstOrDefault(a => a.Name == name)?.Value;
        return value is { Length: 4 } ? BinaryPrimitives.ReadInt32BigEndian(value) : -1;
    }
    private static PrintOptions ParseOptions(IppRequest request, PrintOptions? inherited = null)
    {
        inherited ??= new PrintOptions();
        int copies = ReadInteger(request.Attributes, "copies");
        int orientation = ReadInteger(request.Attributes, "orientation-requested");
        int quality = ReadInteger(request.Attributes, "print-quality");
        return new PrintOptions(
            copies is >= 1 and <= 99 ? copies : inherited.Copies,
            request.Text("sides") ?? inherited.Sides,
            request.Text("print-color-mode") ?? inherited.ColorMode,
            request.Text("media") ?? inherited.Media,
            orientation is >= 3 and <= 6 ? orientation : inherited.Orientation,
            quality is >= 3 and <= 5 ? quality : inherited.Quality);
    }
    private static PrintOptions MergeOptions(PrintOptions inherited, IppRequest request) => ParseOptions(request, inherited);
    private static string DetectFormat(byte[] data)
    {
        if (data.AsSpan().StartsWith("%PDF-"u8)) return "application/pdf";
        if (data.AsSpan().StartsWith("UNIRAST\0"u8)) return "image/urf";
        if (data.Length >= 2 && data[0] == 0xff && data[1] == 0xd8) return "image/jpeg";
        if (data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        return "application/octet-stream";
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken token)
    {
        using var line = new MemoryStream();
        var one = new byte[1];
        while (line.Length < 8192)
        {
            await ReadExactlyAsync(stream, one, token);
            line.WriteByte(one[0]);
            if (one[0] == 10)
            {
                var bytes = line.ToArray();
                if (bytes.Length < 2 || bytes[^2] != 13) throw new InvalidDataException("Invalid chunk line ending.");
                return Encoding.ASCII.GetString(bytes, 0, bytes.Length - 2);
            }
        }
        throw new InvalidDataException("Chunk line too long.");
    }
    private static async Task<byte[]> ReadChunkedAsync(Stream stream, CancellationToken token)
    {
        using var output = new MemoryStream();
        while (true)
        {
            string line = await ReadLineAsync(stream, token);
            if (!int.TryParse(line.Split(';')[0].Trim(), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out int size) || size < 0 || size > 256 * 1024 * 1024 - output.Length)
                throw new InvalidDataException("Invalid or oversized HTTP chunk.");
            if (size == 0)
            {
                int trailerBytes = 0;
                while ((line = await ReadLineAsync(stream, token)).Length != 0)
                    if ((trailerBytes += line.Length + 2) > 16384) throw new InvalidDataException("HTTP trailers too long.");
                return output.ToArray();
            }
            var buffer = new byte[Math.Min(size, 65536)];
            int remaining = size;
            while (remaining > 0)
            {
                int count = Math.Min(remaining, buffer.Length);
                await ReadExactlyAsync(stream, buffer.AsMemory(0, count), token);
                output.Write(buffer, 0, count);
                remaining -= count;
            }
            if (await ReadLineAsync(stream, token) != "") throw new InvalidDataException("Missing chunk delimiter.");
        }
    }
    private static async Task<byte[]> ReadHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        using var ms = new MemoryStream(); var one = new byte[1]; int state = 0;
        while (ms.Length < 16384)
        {
            int n = await stream.ReadAsync(one, token); if (n == 0) throw new EndOfStreamException(); ms.WriteByte(one[0]);
            state = (state, one[0]) switch { (0, 13) => 1, (1, 10) => 2, (2, 13) => 3, (3, 10) => 4, (_, 13) => 1, _ => 0 };
            if (state == 4) return ms.ToArray();
        }
        throw new InvalidDataException("HTTP header exceeds 16 KB.");
    }
    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        int offset = 0; while (offset < buffer.Length) { int n = await stream.ReadAsync(buffer[offset..], token); if (n == 0) throw new EndOfStreamException(); offset += n; }
    }
    private static async Task WriteHttpAsync(Stream stream, int status, string reason, string type, byte[] body, CancellationToken token)
    {
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\nServer: Printly/0.1\r\n\r\n");
        await stream.WriteAsync(header, token); if (body.Length > 0) await stream.WriteAsync(body, token); await stream.FlushAsync(token);
    }
    private static Task HttpError(Stream stream, int code, string text, CancellationToken token) { Trace($"HTTP-ERROR {code} {text}"); return WriteHttpAsync(stream, code, text, "text/plain", Encoding.UTF8.GetBytes(text), token); }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); listener?.Stop();
        if (acceptLoop is not null) { try { await acceptLoop; } catch { } }
        if (mdnsLoop is not null) { try { await mdnsLoop; } catch { } }
        stop.Dispose();
    }
}
