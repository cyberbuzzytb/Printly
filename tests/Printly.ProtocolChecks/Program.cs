using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Printing;
using System.Reflection;
using System.Text;
using Printly;

var assembly = typeof(PrinterEntry).Assembly;
var windowType = assembly.GetType("Printly.MainWindow")!;
var stateMethod = windowType.GetMethod("IppQueueState", BindingFlags.Static | BindingFlags.NonPublic)!;
foreach (var advisory in new[] { PrintQueueStatus.TonerLow, PrintQueueStatus.NoToner, PrintQueueStatus.DoorOpen, PrintQueueStatus.PaperJam, PrintQueueStatus.Offline, PrintQueueStatus.Paused, PrintQueueStatus.Error, PrintQueueStatus.Printing })
{
    var actual = (int)stateMethod.Invoke(null, [advisory])!;
    if (actual != 3) throw new Exception($"Advisory {advisory} mapped to state {actual}, expected idle (3).");
}
var reasonsMethod = windowType.GetMethod("IppQueueReasons", BindingFlags.Static | BindingFlags.NonPublic)!;
if (!((IReadOnlyList<string>)reasonsMethod.Invoke(null, [PrintQueueStatus.Offline | PrintQueueStatus.Error])!).SequenceEqual(["none"])) throw new Exception("Bridge must advertise no blocking status reasons.");
var printer = new PrinterEntry
{
    Name = "HP Ink Tank 310 series",
    Driver = "HP Ink Tank 310 series PCL-3",
    State = "Ready",
    Paper = "ISOA4",
    Quality = 5,
    Copies = 2,
    ColorMode = "color",
    Shared = true,
    IsColor = true,
    IsDuplex = false
};
var mdnsType = assembly.GetType("Printly.MdnsAdvertiser")!;
var buildTxt = mdnsType.GetMethod("BuildTxt", BindingFlags.Static | BindingFlags.NonPublic)!;
var txtBytes = (byte[])buildTxt.Invoke(null, [printer, "ipp/HP%20Ink%20Tank%20310%20series"])!;
var txtValues = ReadTxt(txtBytes);
var expectedUrf = "RS300,SRGB24,W8,CP1,IS1,OB10,PQ3-4-5,MT1-2-3-4-5-6,DM3";
if (!txtValues.Contains("URF=" + expectedUrf) || txtValues.Any(value => value.Contains("CP99", StringComparison.Ordinal)))
    throw new Exception("Bonjour URF TXT capability string is invalid: " + string.Join(" | ", txtValues.Where(x => x.StartsWith("URF=", StringComparison.Ordinal))));
var serviceType = assembly.GetType("Printly.PrintService")!;
var ctor = serviceType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single();
var source = new Func<IReadOnlyList<PrinterEntry>>(() => [printer]);
var service = ctor.Invoke([source]);
try
{
    serviceType.GetMethod("Start")!.Invoke(service, null);
    var port = (int)serviceType.GetProperty("Port")!.GetValue(service)!;
    var path = "/ipp/HP%20Ink%20Tank%20310%20series";
    var uri = $"ipp://localhost:{port}{path}";
    var body = MakeRequest(uri);
    using var client = new TcpClient();
    await client.ConnectAsync("127.0.0.1", port);
    await using var stream = client.GetStream();
    var headers = Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: localhost:{port}\r\nContent-Type: application/ipp\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
    await stream.WriteAsync(headers);
    await stream.WriteAsync(body);
    var response = await ReadHttpResponse(stream);
    if (!response.Headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
        throw new Exception("IPP endpoint returned " + response.Headers.Split("\r\n")[0]);
    if (response.Body[2] != 0 || response.Body[3] != 0) throw new Exception("IPP request failed.");
    var values = ReadAttributes(response.Body);
    if (BinaryPrimitives.ReadInt32BigEndian(values["print-quality-default"][0]) != 5 || BinaryPrimitives.ReadInt32BigEndian(values["copies-default"][0]) != 2) throw new Exception("Saved quality/copy defaults not advertised.");
    if (Encoding.UTF8.GetString(values["print-color-mode-default"][0]) != "color") throw new Exception("Saved color default not advertised.");
    if (Encoding.UTF8.GetString(values["media-default"][0]) != "iso_a4_210x297mm") throw new Exception("Selected paper is not advertised as default.");
    if (!values.TryGetValue("printer-state", out var state) || state.Count == 0 || state[0].Length != 4 || BinaryPrimitives.ReadInt32BigEndian(state[0]) != 3)
        throw new Exception("IPP Get-Printer-Attributes did not report printer-state=idle.");
    if (!values.ContainsKey("uri-security-supported")) throw new Exception("Missing standard uri-security-supported attribute.");
    if (!values.TryGetValue("printer-uri-supported", out var printerUris) || !Encoding.UTF8.GetString(printerUris[0]).Contains($":{port}/ipp/", StringComparison.Ordinal))
        throw new Exception("printer-uri-supported does not use the active listener port.");
    var ippUrf = values.GetValueOrDefault("urf-supported", []).Select(value => Encoding.UTF8.GetString(value)).ToHashSet(StringComparer.Ordinal);
    foreach (string required in new[] { "RS300", "SRGB24", "W8", "CP1", "IS1", "OB10", "PQ3-4-5", "MT1-2-3-4-5-6", "DM3" })
        if (!ippUrf.Contains(required)) throw new Exception("IPP urf-supported is missing " + required);
    Console.WriteLine("PASS IPP printer group and multi-value encoding are valid.");
    Console.WriteLine($"PASS Windows queue conditions consistently advertise AirPrint idle.");
    Console.WriteLine($"PASS HTTP 200 / IPP Get-Printer-Attributes on TCP {port}; printer-state=idle; URI port matches; uri-security-supported present.");
    Console.WriteLine($"PASS Bonjour and IPP URF capabilities agree: {expectedUrf}.");
}
finally
{
    var dispose = (ValueTask)serviceType.GetMethod("DisposeAsync")!.Invoke(service, null)!;
    await dispose;
}

string? firewallExe = Environment.GetEnvironmentVariable("PRINTLY_FIREWALL_EXE");
if (!string.IsNullOrEmpty(firewallExe))
{
    var firewall = assembly.GetType("Printly.FirewallSetup")!;
    if (!(bool)firewall.GetMethod("HasRequiredRules")!.Invoke(null, [firewallExe, 631])!) throw new Exception("Existing firewall rules not recognized.");
    Console.WriteLine("PASS existing firewall access recognized without elevation.");
}
var codec = assembly.GetType("Printly.IppCodec")!;
var sendBytes = MakeRequest("ipp://localhost:631/ipp/test");
sendBytes[3] = 6;
var sendRequest = codec.GetMethod("Parse")!.Invoke(null, [sendBytes]);
var ack = (byte[])codec.GetMethod("Response")!.Invoke(null, [sendRequest, (ushort)0, printer, "ipp://localhost:631/ipp/test", 631, "Test", 42, "application/pdf", null])!;
var ackValues = ReadAttributes(ack);
if (!ackValues.TryGetValue("job-id", out var ids) || BinaryPrimitives.ReadInt32BigEndian(ids[0]) != 42 || !ackValues.ContainsKey("job-uri") || !ackValues.ContainsKey("job-state")) throw new Exception("Send-Document acknowledgement missing required job attributes.");
Console.WriteLine("PASS Send-Document acknowledgement and selected paper, quality, color and copies defaults.");

static byte[] MakeRequest(string uri)
{
    using var body = new MemoryStream();
    body.Write([2, 0, 0, 11]);
    WriteInt(body, 1);
    body.WriteByte(1);
    WriteAttribute(body, 0x47, "attributes-charset", "utf-8");
    WriteAttribute(body, 0x48, "attributes-natural-language", "en");
    WriteAttribute(body, 0x45, "printer-uri", uri);
    body.WriteByte(3);
    return body.ToArray();
}

static void WriteAttribute(Stream stream, byte tag, string name, string value)
{
    var n = Encoding.UTF8.GetBytes(name); var v = Encoding.UTF8.GetBytes(value);
    stream.WriteByte(tag); WriteShort(stream, (ushort)n.Length); stream.Write(n); WriteShort(stream, (ushort)v.Length); stream.Write(v);
}
static void WriteShort(Stream stream, ushort value) { Span<byte> bytes = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(bytes, value); stream.Write(bytes); }
static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }

static async Task<(string Headers, byte[] Body)> ReadHttpResponse(NetworkStream stream)
{
    using var all = new MemoryStream(); var buffer = new byte[8192];
    while (true) { int n = await stream.ReadAsync(buffer); if (n == 0) break; all.Write(buffer, 0, n); }
    var bytes = all.ToArray(); var marker = Encoding.ASCII.GetBytes("\r\n\r\n");
    int split = bytes.AsSpan().IndexOf(marker);
    if (split < 0) throw new Exception("Malformed HTTP response headers.");
    return (Encoding.ASCII.GetString(bytes, 0, split), bytes.AsSpan(split + marker.Length).ToArray());
}

static List<string> ReadTxt(byte[] txt)
{
    var values = new List<string>();
    for (int p = 0; p < txt.Length;)
    {
        int length = txt[p++];
        if (p + length > txt.Length) throw new Exception("Malformed DNS-SD TXT record.");
        values.Add(Encoding.UTF8.GetString(txt, p, length));
        p += length;
    }
    return values;
}

static Dictionary<string, List<byte[]>> ReadAttributes(byte[] ipp)
{
    var result = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
    int p = 8; string currentName = ""; byte group = 0; var names = new HashSet<string>();
    while (p < ipp.Length)
    {
        byte tag = ipp[p++];
        if (tag == 3) break;
        if (tag <= 0x0f) { group = tag; currentName = ""; names.Clear(); continue; }
        int nameLength = BinaryPrimitives.ReadUInt16BigEndian(ipp.AsSpan(p, 2)); p += 2;
        if (nameLength > 0) { currentName = Encoding.UTF8.GetString(ipp, p, nameLength); p += nameLength; if (!names.Add(currentName)) throw new Exception("Repeated named attribute instead of continuation: " + currentName); }
        if (currentName.StartsWith("printer-", StringComparison.Ordinal) && group != 4) throw new Exception("Printer attribute is outside Printer Attributes group: " + currentName);
        int valueLength = BinaryPrimitives.ReadUInt16BigEndian(ipp.AsSpan(p, 2)); p += 2;
        var value = ipp.AsSpan(p, valueLength).ToArray(); p += valueLength;
        if (!result.TryGetValue(currentName, out var values)) result[currentName] = values = [];
        values.Add(value);
    }
    return result;
}
