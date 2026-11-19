using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Printly;

internal sealed class MdnsAdvertiser(Func<IReadOnlyList<PrinterEntry>> printers, Func<string, string> routeFor, Func<int> port)
{
    private const int MdnsPort = 5353;
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private readonly string host = Environment.MachineName.TrimEnd('.') + ".local";
    private const string ServiceType = "_ipp._tcp.local";
    private const string AirPrintSubtype = "_universal._sub._ipp._tcp.local";
    private const string ServiceEnumeration = "_services._dns-sd._udp.local";

    public async Task RunAsync(CancellationToken token)
    {
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Client.ExclusiveAddressUse = false;
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        var lanAddress = GetLanAddress();
        if (!IPAddress.IsLoopback(lanAddress)) socket.JoinMulticastGroup(Group, lanAddress);
        socket.MulticastLoopback = true;
        socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);

        var announce = AnnounceLoopAsync(socket, token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult received;
                try { received = await socket.ReceiveAsync(token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (token.IsCancellationRequested) { break; }

                var result = BuildResponse(received.Buffer, received.RemoteEndPoint);
                if (result is { } response && response.Bytes.Length > 12)
                    await socket.SendAsync(response.Bytes, response.Destination, token);
            }
        }
        finally
        {
            try { await socket.SendAsync(BuildAnnouncement(ttl: 0), new IPEndPoint(Group, MdnsPort), CancellationToken.None); } catch { }
            try { await announce; } catch (OperationCanceledException) { }
        }
    }

    private async Task AnnounceLoopAsync(UdpClient socket, CancellationToken token)
    {
        // An unsolicited announcement makes the service visible to Bonjour browsers already
        // watching the network; periodic refreshes keep records alive between printer menu opens.
        try
        {
            await Task.Delay(Random.Shared.Next(100, 251), token);
            await socket.SendAsync(BuildAnnouncement(ttl: 120), new IPEndPoint(Group, MdnsPort), token);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            while (await timer.WaitForNextTickAsync(token))
                await socket.SendAsync(BuildAnnouncement(ttl: 120), new IPEndPoint(Group, MdnsPort), token);
        }
        catch (OperationCanceledException) { }
    }

    private (byte[] Bytes, IPEndPoint Destination)? BuildResponse(byte[] query, IPEndPoint sender)
    {
        if (query.Length < 12 || (BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(2, 2)) & 0x8000) != 0) return null;
        int qd = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(4, 2)); int p = 12;
        var questions = new List<(string Name, ushort Type, ushort Class)>();
        for (int i = 0; i < qd && p < query.Length; i++)
        {
            string name = ReadName(query, ref p);
            if (p + 4 > query.Length) return null;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(p, 2));
            ushort @class = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(p + 2, 2)); p += 4;
            questions.Add((name.TrimEnd('.'), type, @class));
        }
        if (questions.Count == 0) return null;
        var answers = new List<byte[]>(); var additionals = new List<byte[]>();
        var available = printers().Where(x => x.Shared).ToList();
        if (available.Count == 0) return null;
        bool wantsUnicast = questions.Any(q => (q.Class & 0x8000) != 0);

        foreach (var question in questions)
        {
            if (question.Type == 12 && question.Name.Equals(ServiceEnumeration, StringComparison.OrdinalIgnoreCase))
                answers.Add(Record(ServiceEnumeration, 12, NameBytes("_ipp._tcp.local"), 120, 1));
        }
        foreach (var printer in available)
        {
            string instance = InstanceName(printer);
            string rp = routeFor(printer.Name);
            foreach (var question in questions)
            {
                bool isPtrQuery = question.Type is 12 or 255;
                if (isPtrQuery && question.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase))
                {
                    answers.Add(Record(ServiceType, 12, NameBytes(instance), 120, 1));
                    answers.Add(Record(AirPrintSubtype, 12, NameBytes(instance), 120, 1));
                    additionals.Add(Record(instance, 33, BuildSrv(), 120, 0x8001));
                    additionals.Add(Record(instance, 16, BuildTxt(printer, rp), 120, 0x8001));
                    additionals.Add(Record(host, 1, GetLanAddress().GetAddressBytes(), 120, 0x8001));
                }
                else if (isPtrQuery && question.Name.Equals(AirPrintSubtype, StringComparison.OrdinalIgnoreCase))
                {
                    answers.Add(Record(AirPrintSubtype, 12, NameBytes(instance), 120, 1));
                    additionals.Add(Record(instance, 33, BuildSrv(), 120, 0x8001));
                    additionals.Add(Record(instance, 16, BuildTxt(printer, rp), 120, 0x8001));
                    additionals.Add(Record(host, 1, GetLanAddress().GetAddressBytes(), 120, 0x8001));
                }
                else if (question.Name.Equals(instance, StringComparison.OrdinalIgnoreCase) && question.Type is 16 or 255)
                    answers.Add(Record(instance, 16, BuildTxt(printer, rp), 120, 0x8001));
                else if (question.Name.Equals(instance, StringComparison.OrdinalIgnoreCase) && question.Type is 33 or 255)
                    answers.Add(Record(instance, 33, BuildSrv(), 120, 0x8001));
                else if (question.Name.Equals(host, StringComparison.OrdinalIgnoreCase) && question.Type is 1 or 255)
                    answers.Add(Record(host, 1, GetLanAddress().GetAddressBytes(), 120, 0x8001));
            }
        }
        if (answers.Count == 0 && additionals.Count == 0) return null;

        bool legacyUnicast = sender.Port != MdnsPort;
        bool unicast = legacyUnicast || wantsUnicast;
        using var output = new MemoryStream();
        WriteU16(output, legacyUnicast && query.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(0, 2)) : (ushort)0);
        WriteU16(output, 0x8400);
        WriteU16(output, legacyUnicast ? (ushort)questions.Count : (ushort)0);
        WriteU16(output, (ushort)answers.Count); WriteU16(output, 0); WriteU16(output, (ushort)additionals.Count);
        if (legacyUnicast) output.Write(query.AsSpan(12, p - 12));
        foreach (var record in answers) output.Write(record);
        foreach (var record in additionals) output.Write(record);
        return (output.ToArray(), unicast ? sender : new IPEndPoint(Group, MdnsPort));
    }

    private byte[] BuildAnnouncement(uint ttl)
    {
        var answers = new List<byte[]>(); var additionals = new List<byte[]>();
        foreach (var printer in printers().Where(p => p.Shared))
        {
            string instance = InstanceName(printer); string rp = routeFor(printer.Name);
            answers.Add(Record(ServiceType, 12, NameBytes(instance), ttl, 1));
            answers.Add(Record(AirPrintSubtype, 12, NameBytes(instance), ttl, 1));
            additionals.Add(Record(instance, 33, BuildSrv(), ttl, 0x8001));
            additionals.Add(Record(instance, 16, BuildTxt(printer, rp), ttl, 0x8001));
            additionals.Add(Record(host, 1, GetLanAddress().GetAddressBytes(), ttl, 0x8001));
        }
        using var output = new MemoryStream();
        WriteU16(output, 0); WriteU16(output, 0x8400); WriteU16(output, 0); WriteU16(output, (ushort)answers.Count); WriteU16(output, 0); WriteU16(output, (ushort)additionals.Count);
        foreach (var record in answers) output.Write(record);
        foreach (var record in additionals) output.Write(record);
        return output.ToArray();
    }

    private string InstanceName(PrinterEntry printer) => DnsLabel(printer.Name + " @ " + Environment.MachineName + " (Printly " + port().ToString(System.Globalization.CultureInfo.InvariantCulture) + ")") + "." + ServiceType;
    private byte[] BuildSrv() { using var s = new MemoryStream(); WriteU16(s, 0); WriteU16(s, 0); WriteU16(s, checked((ushort)port())); s.Write(NameBytes(host)); return s.ToArray(); }
    private static byte[] BuildTxt(PrinterEntry printer, string rp)
    {
        string state = printer.IppState.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var urfCapabilities = new List<string> { "RS300" };
        if (printer.IsColor) urfCapabilities.Add("SRGB24");
        urfCapabilities.AddRange(["W8", "CP1", "IS1", "OB10", "PQ3-4-5", "MT1-2-3-4-5-6", "DM3"]);
        string urf = string.Join(',', urfCapabilities);
        var strings = new List<string> { "txtvers=1", "qtotal=1", "rp=" + rp, "ty=" + printer.Name, "product=(Printly)", "note=Shared by Printly", "priority=0", "printer-state=" + state, "printer-type=0x" + (0x1004 | (printer.IsColor ? 0x8 : 0) | (printer.IsDuplex ? 0x10 : 0)).ToString("X", System.Globalization.CultureInfo.InvariantCulture), "Color=" + (printer.IsColor ? "T" : "F"), "Duplex=" + (printer.IsDuplex ? "T" : "F"), "Copies=T", "Collate=T", "Binary=T", "Transparent=T", "URF=" + urf, "pdl=application/pdf,image/jpeg,image/png,image/urf" };
        using var s = new MemoryStream(); foreach (var value in strings) { var b = Encoding.UTF8.GetBytes(value); if (b.Length > 255) continue; s.WriteByte((byte)b.Length); s.Write(b); } return s.ToArray();
    }
    private static byte[] Record(string name, ushort type, byte[] data, uint ttl, ushort @class)
    {
        using var r = new MemoryStream(); r.Write(NameBytes(name)); WriteU16(r, type); WriteU16(r, @class); WriteU32(r, ttl); WriteU16(r, (ushort)data.Length); r.Write(data); return r.ToArray();
    }
    private static byte[] NameBytes(string name)
    {
        using var s = new MemoryStream(); foreach (var label in name.TrimEnd('.').Split('.')) { var bytes = Encoding.UTF8.GetBytes(label); if (bytes.Length > 63) throw new InvalidDataException("DNS label exceeds 63 bytes."); s.WriteByte((byte)bytes.Length); s.Write(bytes); } s.WriteByte(0); return s.ToArray();
    }
    private static string DnsLabel(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name.Replace('.', '-').Trim());
        if (bytes.Length <= 63) return Encoding.UTF8.GetString(bytes);
        string suffix = "-" + Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 4)).ToLowerInvariant();
        int limit = 63 - Encoding.UTF8.GetByteCount(suffix);
        int end = limit;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
        return Encoding.UTF8.GetString(bytes, 0, end) + suffix;
    }
    private static IPAddress GetLanAddress()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address)).Select(a => (Address: a.Address, Gateway: n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))))
            .OrderByDescending(x => x.Gateway).ToList();
        return candidates.FirstOrDefault().Address ?? IPAddress.Loopback;
    }
    private static string ReadName(byte[] data, ref int p)
    {
        var labels = new List<string>(); int jumps = 0; int restore = -1;
        while (p < data.Length)
        {
            byte n = data[p++]; if (n == 0) break;
            if ((n & 0xC0) == 0xC0)
            {
                if (p >= data.Length || ++jumps > 10) throw new InvalidDataException("Malformed compressed DNS name.");
                int off = ((n & 0x3F) << 8) | data[p++]; if (off >= data.Length) throw new InvalidDataException("DNS compression offset is invalid."); if (restore < 0) restore = p; p = off; continue;
            }
            if (p + n > data.Length) throw new InvalidDataException("Truncated DNS label."); labels.Add(Encoding.UTF8.GetString(data, p, n)); p += n;
        }
        if (restore >= 0) p = restore;
        return string.Join('.', labels);
    }
    private static void WriteU16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
}
