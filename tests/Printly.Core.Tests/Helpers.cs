using System.Net.Sockets;
using System.Text;
using Printly.Core;
using Printly.Core.Ipp;

namespace Printly.Core.Tests;

internal sealed class RecordingSink : IPrintSink
{
    public List<PrintJobRequest> Jobs { get; } = [];
    public TaskCompletionSource? Gate { get; set; }
    public Exception? Fail { get; set; }

    public async Task PrintAsync(PrintJobRequest job, CancellationToken token)
    {
        if (Gate is not null) await Gate.Task.WaitAsync(token);
        if (Fail is not null) throw Fail;
        lock (Jobs) Jobs.Add(job);
    }
}

internal static class Ipp
{
    public static readonly SharedPrinter Color = new() { Name = "HP Ink Tank 310 series", MakeAndModel = "HP Ink Tank 310 series", IsColor = true, IsDuplex = false, DefaultMedia = "iso_a4_210x297mm" };
    public static readonly SharedPrinter Duplex = new() { Name = "Office Laser (2nd floor)", MakeAndModel = "Laser", IsColor = false, IsDuplex = true };

    public static IppMessage Request(ushort operation, string printerUri, int id = 1, Action<IppGroup>? operationAttributes = null, Action<IppGroup>? jobAttributes = null)
    {
        var message = new IppMessage { Major = 2, Minor = 0, Code = operation, RequestId = id };
        var op = message.Group(IppTag.OperationGroup)
            .Add("attributes-charset", IppValue.Str(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", IppValue.Str(IppTag.NaturalLanguage, "en"))
            .Add("printer-uri", IppValue.Str(IppTag.Uri, printerUri))
            .Add("requesting-user-name", IppValue.Str(IppTag.Name, "tester"));
        operationAttributes?.Invoke(op);
        if (jobAttributes is not null) jobAttributes(message.Group(IppTag.JobGroup));
        return message;
    }

    public static byte[] WithDocument(IppMessage message, byte[] document) => [.. IppCodec.Encode(message), .. document];

    public static byte[] Pdf => "%PDF-1.4\n%test\n"u8.ToArray();

    public static (IppPrinterService Service, RecordingSink Sink) Service(params SharedPrinter[] printers)
    {
        var sink = new RecordingSink();
        var list = printers.Length == 0 ? [Color, Duplex] : printers;
        return (new IppPrinterService(() => list, sink, "testhost.local") { Port = 631 }, sink);
    }

    public static IppMessage Send(IppPrinterService service, IppMessage request, byte[]? document = null, string path = "/ipp/print/hp-ink-tank-310-series")
    {
        var body = document is null ? IppCodec.Encode(request) : WithDocument(request, document);
        var parsed = IppCodec.Parse(body);
        var response = service.Handle(parsed, body, new IppRequestContext(path, "testhost.local:631", "127.0.0.1"));
        return IppCodec.Parse(IppCodec.Encode(response)); // round-trip to prove the response encodes
    }

    public static async Task<T> Eventually<T>(Func<T> probe, Func<T, bool> done, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var value = probe();
            if (done(value) || DateTime.UtcNow > until) return value;
            await Task.Delay(20);
        }
    }
}

internal static class Http
{
    public static async Task<(string Head, byte[] Body)> ReadResponse(NetworkStream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one);
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r') break;
        }
        string text = Encoding.ASCII.GetString(head.ToArray());
        if (text.StartsWith("HTTP/1.1 100", StringComparison.Ordinal)) return await ReadResponse(stream);
        int length = 0;
        foreach (var line in text.Split("\r\n"))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (text, body);
    }
}
