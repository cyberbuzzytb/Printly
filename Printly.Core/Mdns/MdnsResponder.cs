using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Printly.Core.Mdns;

/// <summary>One advertised IPP printer instance.</summary>
public sealed record ServiceAdvertisement(string InstanceName, int Port, IReadOnlyList<string> Txt);

/// <summary>
/// Multicast DNS responder (RFC 6762) advertising IPP printers through DNS-SD (RFC 6763) with the
/// AirPrint "_universal" subtype. Joins the mDNS group on every usable IPv4 interface and answers on
/// the interface a query arrived on with that interface's own address, so PCs with VPN, Hyper-V or
/// several adapters still hand the phone a reachable address.
/// </summary>
public sealed class MdnsResponder
{
    public const string ServiceType = "_ipp._tcp.local";
    public const string AirPrintSubtype = "_universal._sub._ipp._tcp.local";
    public const string PrintSubtype = "_print._sub._ipp._tcp.local";
    private const string ServiceEnumeration = "_services._dns-sd._udp.local";
    private const int MdnsPort = 5353;
    private const uint HostTtl = 120, ServiceTtl = 4500;
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");

    private readonly Func<IReadOnlyList<ServiceAdvertisement>> services;
    private readonly Action<string> log;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly HashSet<int> joined = [];
    private readonly Dictionary<int, IPAddress> interfaces = [];

    public string HostName { get; }

    public MdnsResponder(string hostName, Func<IReadOnlyList<ServiceAdvertisement>> services, Action<string>? log = null)
    {
        HostName = hostName.TrimEnd('.');
        this.services = services;
        this.log = log ?? (_ => { });
    }

    /// <summary>Returns a DNS-safe single-label host name ending in .local for this machine.</summary>
    public static string LocalHostName(string machineName)
    {
        var sb = new StringBuilder();
        foreach (char c in machineName)
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        string label = sb.ToString().Trim('-');
        if (label.Length == 0) label = "printly";
        if (label.Length > 63) label = label[..63].TrimEnd('-');
        return label + ".local";
    }

    public async Task RunAsync(CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.ExclusiveAddressUse = false;
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        socket.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        RefreshInterfaces(socket);

        var announcer = AnnounceLoopAsync(socket, token);
        var buffer = new byte[9000];
        try
        {
            while (!token.IsCancellationRequested)
            {
                SocketReceiveMessageFromResult received;
                try { received = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize) { continue; }
                var sender = (IPEndPoint)received.RemoteEndPoint;
                int index = received.PacketInformation.Interface;
                IPAddress? local;
                lock (interfaces) local = interfaces.GetValueOrDefault(index) ?? AddressOnSameSubnet(sender.Address);
                if (local is null) continue; // not an interface we serve
                byte[]? response;
                bool unicast;
                try { response = BuildResponse(buffer.AsSpan(0, received.ReceivedBytes), sender, local, out unicast); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException) { continue; }
                if (response is null) continue;
                await SendAsync(socket, response, unicast ? sender : new IPEndPoint(Group, MdnsPort), local, token);
            }
        }
        finally
        {
            // Goodbye packets (TTL 0) so phones drop the printers promptly (RFC 6762 10.1).
            foreach (var (_, address) in Snapshot())
                try { await SendAsync(socket, BuildAnnouncement(address, goodbye: true), new IPEndPoint(Group, MdnsPort), address, CancellationToken.None); } catch { }
            try { await announcer; } catch (OperationCanceledException) { }
        }
    }

    private async Task AnnounceLoopAsync(Socket socket, CancellationToken token)
    {
        try
        {
            // Startup: announce twice, one second apart (RFC 6762 8.3), then refresh well inside the TTL.
            await Task.Delay(Random.Shared.Next(20, 120), token);
            for (int round = 0; !token.IsCancellationRequested; round++)
            {
                RefreshInterfaces(socket);
                foreach (var (_, address) in Snapshot())
                {
                    try { await SendAsync(socket, BuildAnnouncement(address, goodbye: false), new IPEndPoint(Group, MdnsPort), address, token); }
                    catch (SocketException ex) { log($"MDNS-SEND-ERROR {address} {ex.SocketErrorCode}"); }
                }
                await Task.Delay(round == 0 ? TimeSpan.FromSeconds(1) : round < 3 ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(60), token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private List<(int Index, IPAddress Address)> Snapshot() { lock (interfaces) return interfaces.Select(i => (i.Key, i.Value)).ToList(); }

    private async Task SendAsync(Socket socket, byte[] payload, IPEndPoint destination, IPAddress viaInterface, CancellationToken token)
    {
        if (payload.Length <= 12) return;
        await sendLock.WaitAsync(token);
        try
        {
            if (destination.Address.Equals(Group))
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, viaInterface.GetAddressBytes());
            await socket.SendToAsync(payload, SocketFlags.None, destination, token);
        }
        finally { sendLock.Release(); }
    }

    private void RefreshInterfaces(Socket socket)
    {
        var current = UsableInterfaces();
        lock (interfaces)
        {
            interfaces.Clear();
            foreach (var (index, address) in current) interfaces[index] = address;
        }
        foreach (var (index, address) in current)
        {
            if (joined.Contains(index)) continue;
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address));
                joined.Add(index);
                log($"MDNS-JOIN if={index} address={address}");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) { joined.Add(index); }
            catch (SocketException ex) { log($"MDNS-JOIN-ERROR if={index} address={address} {ex.SocketErrorCode}"); }
        }
    }

    internal static List<(int Index, IPAddress Address)> UsableInterfaces()
    {
        var result = new List<(int, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.SupportsMulticast) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                var v4 = props.GetIPv4Properties();
                if (v4 is null) continue;
                var address = props.UnicastAddresses.Select(a => a.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !IsLinkLocal(a));
                if (address is not null) result.Add((v4.Index, address));
            }
            catch (NetworkInformationException) { }
        }
        return result;
    }

    private static bool IsLinkLocal(IPAddress address) { var b = address.GetAddressBytes(); return b[0] == 169 && b[1] == 254; }

    private IPAddress? AddressOnSameSubnet(IPAddress remote)
    {
        // Fallback when packet info is unavailable: pick the interface on the sender's subnet.
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && SameSubnet(unicast.Address, remote, unicast.IPv4Mask))
                    return unicast.Address;
        lock (interfaces) return interfaces.Count == 1 ? interfaces.Values.First() : null;
    }

    private static bool SameSubnet(IPAddress a, IPAddress b, IPAddress? mask)
    {
        if (mask is null || b.AddressFamily != AddressFamily.InterNetwork) return false;
        var x = a.GetAddressBytes(); var y = b.GetAddressBytes(); var m = mask.GetAddressBytes();
        for (int i = 0; i < 4; i++) if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        return true;
    }

    internal byte[]? BuildResponse(ReadOnlySpan<byte> query, IPEndPoint sender, IPAddress local, out bool unicast)
    {
        unicast = false;
        if (query.Length < 12) return null;
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(query[2..]);
        if ((flags & 0x8000) != 0 || (flags & 0x7800) != 0) return null; // responses and non-QUERY opcodes are ignored
        int qd = BinaryPrimitives.ReadUInt16BigEndian(query[4..]);
        int p = 12;
        var questions = new List<(string Name, ushort Type, bool Unicast)>();
        for (int i = 0; i < qd; i++)
        {
            string name = ReadName(query, ref p);
            if (p + 4 > query.Length) return null;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(query[p..]);
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(query[(p + 2)..]);
            p += 4;
            if ((cls & 0x7FFF) is 1 or 255) questions.Add((name, type, (cls & 0x8000) != 0));
        }
        if (questions.Count == 0) return null;

        var all = services();
        var answers = new RecordSet(); var additionals = new RecordSet();
        foreach (var (name, type, _) in questions)
        {
            bool any = type == 255;
            if ((type == 12 || any) && Is(name, ServiceEnumeration) && all.Count > 0)
            {
                answers.Add(Record(ServiceEnumeration, 12, NameBytes(ServiceType), ServiceTtl, false));
            }
            foreach (string pointer in new[] { ServiceType, AirPrintSubtype, PrintSubtype })
            {
                if (!(type == 12 || any) || !Is(name, pointer)) continue;
                foreach (var service in all)
                {
                    answers.Add(Record(pointer, 12, NameBytes(Instance(service)), ServiceTtl, false));
                    AddServiceRecords(additionals, service, local, ServiceTtl);
                }
            }
            foreach (var service in all)
            {
                string instance = Instance(service);
                if (!Is(name, instance)) continue;
                if (type == 33 || any) { answers.Add(Record(instance, 33, Srv(service), HostTtl, true)); additionals.Add(Record(HostName, 1, local.GetAddressBytes(), HostTtl, true)); }
                if (type == 16 || any) answers.Add(Record(instance, 16, Txt(service), ServiceTtl, true));
            }
            if ((type == 1 || any) && Is(name, HostName) && all.Count > 0) answers.Add(Record(HostName, 1, local.GetAddressBytes(), HostTtl, true));
            if (type == 28 && Is(name, HostName) && all.Count > 0) additionals.Add(NsecForAOnly());
        }
        if (answers.Count == 0) return null;
        foreach (var record in answers.Items) additionals.Remove(record);

        bool legacy = sender.Port != MdnsPort;
        unicast = legacy || questions.All(q => q.Unicast);
        using var output = new MemoryStream();
        U16(output, legacy ? BinaryPrimitives.ReadUInt16BigEndian(query) : (ushort)0);
        U16(output, 0x8400);
        U16(output, legacy ? (ushort)questions.Count : (ushort)0);
        U16(output, (ushort)answers.Count); U16(output, 0); U16(output, (ushort)additionals.Count);
        if (legacy) output.Write(query[12..p]);
        foreach (var record in answers.Items) output.Write(legacy ? WithoutCacheFlush(record, Math.Min(10u, HostTtl)) : record);
        foreach (var record in additionals.Items) output.Write(legacy ? WithoutCacheFlush(record, Math.Min(10u, HostTtl)) : record);
        return output.ToArray();
    }

    internal byte[] BuildAnnouncement(IPAddress local, bool goodbye)
    {
        var answers = new RecordSet();
        var all = services();
        foreach (var service in all)
        {
            uint ttl = goodbye ? 0 : ServiceTtl;
            answers.Add(Record(ServiceType, 12, NameBytes(Instance(service)), ttl, false));
            answers.Add(Record(AirPrintSubtype, 12, NameBytes(Instance(service)), ttl, false));
            answers.Add(Record(PrintSubtype, 12, NameBytes(Instance(service)), ttl, false));
            AddServiceRecords(answers, service, local, ttl, goodbye);
        }
        if (all.Count > 0 && !goodbye) answers.Add(Record(ServiceEnumeration, 12, NameBytes(ServiceType), ServiceTtl, false));
        using var output = new MemoryStream();
        U16(output, 0); U16(output, 0x8400); U16(output, 0); U16(output, (ushort)answers.Count); U16(output, 0); U16(output, 0);
        foreach (var record in answers.Items) output.Write(record);
        return output.ToArray();
    }

    private void AddServiceRecords(RecordSet set, ServiceAdvertisement service, IPAddress local, uint ttl, bool goodbye = false)
    {
        string instance = Instance(service);
        set.Add(Record(instance, 33, Srv(service), goodbye ? 0 : HostTtl, true));
        set.Add(Record(instance, 16, Txt(service), ttl, true));
        if (!goodbye) set.Add(Record(HostName, 1, local.GetAddressBytes(), HostTtl, true));
    }

    private byte[] NsecForAOnly()
    {
        // Tells clients asking for AAAA that only an A record exists, so they stop waiting (RFC 6762 6.1).
        using var data = new MemoryStream();
        data.Write(NameBytes(HostName));
        data.Write([0x00, 0x04, 0x40, 0x00, 0x00, 0x00]); // window 0, bitmap length 4, bit for type 1 (A)
        return Record(HostName, 47, data.ToArray(), HostTtl, true);
    }

    public string Instance(ServiceAdvertisement service) => DnsLabel(service.InstanceName) + "." + ServiceType;

    private static bool Is(string a, string b) => a.TrimEnd('.').Equals(b, StringComparison.OrdinalIgnoreCase);

    private byte[] Srv(ServiceAdvertisement service)
    {
        using var s = new MemoryStream();
        U16(s, 0); U16(s, 0); U16(s, checked((ushort)service.Port)); s.Write(NameBytes(HostName));
        return s.ToArray();
    }

    internal static byte[] Txt(ServiceAdvertisement service)
    {
        using var s = new MemoryStream();
        foreach (var value in service.Txt)
        {
            var b = Encoding.UTF8.GetBytes(value);
            if (b.Length is 0 or > 255) continue;
            s.WriteByte((byte)b.Length); s.Write(b);
        }
        if (s.Length == 0) s.WriteByte(0);
        return s.ToArray();
    }

    private static byte[] Record(string name, ushort type, byte[] data, uint ttl, bool cacheFlush)
    {
        using var r = new MemoryStream();
        r.Write(NameBytes(name)); U16(r, type); U16(r, (ushort)(cacheFlush ? 0x8001 : 0x0001)); U32(r, ttl); U16(r, checked((ushort)data.Length)); r.Write(data);
        return r.ToArray();
    }

    private static byte[] WithoutCacheFlush(byte[] record, uint maxTtl)
    {
        // Legacy unicast responses must not set cache-flush and should use short TTLs (RFC 6762 6.7).
        var copy = (byte[])record.Clone();
        int p = 0;
        while (copy[p] != 0) p += copy[p] + 1;
        p += 1 + 2;
        copy[p] &= 0x7F;
        uint ttl = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(p + 2));
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(p + 2), Math.Min(ttl, maxTtl));
        return copy;
    }

    internal static byte[] NameBytes(string name)
    {
        // Instance labels never contain dots: DnsLabel replaces them before names are built.
        using var s = new MemoryStream();
        foreach (var label in SplitName(name))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new InvalidDataException("Invalid DNS label length.");
            s.WriteByte((byte)bytes.Length); s.Write(bytes);
        }
        s.WriteByte(0);
        return s.ToArray();
    }

    private static IEnumerable<string> SplitName(string name) => name.TrimEnd('.').Split('.');

    internal static string DnsLabel(string name)
    {
        string cleaned = name.Replace('.', '-').Trim();
        var bytes = Encoding.UTF8.GetBytes(cleaned);
        if (bytes.Length == 0) return "Printer";
        if (bytes.Length <= 63) return cleaned;
        string suffix = "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes).AsSpan(0, 3)).ToLowerInvariant();
        int limit = 63 - suffix.Length;
        while (limit > 0 && (bytes[limit] & 0xC0) == 0x80) limit--;
        return Encoding.UTF8.GetString(bytes, 0, limit) + suffix;
    }

    internal static string ReadName(ReadOnlySpan<byte> data, ref int p)
    {
        var labels = new List<string>(); int jumps = 0; int restore = -1; int total = 0;
        int q = p;
        while (true)
        {
            if (q >= data.Length) throw new InvalidDataException("Truncated DNS name.");
            byte n = data[q++];
            if (n == 0) break;
            if ((n & 0xC0) == 0xC0)
            {
                if (q >= data.Length || ++jumps > 16) throw new InvalidDataException("Malformed compressed DNS name.");
                int offset = ((n & 0x3F) << 8) | data[q++];
                if (restore < 0) restore = q;
                if (offset >= data.Length) throw new InvalidDataException("Invalid DNS compression offset.");
                q = offset; continue;
            }
            if ((n & 0xC0) != 0) throw new InvalidDataException("Unsupported DNS label type.");
            if (q + n > data.Length || (total += n + 1) > 255) throw new InvalidDataException("Invalid DNS label.");
            labels.Add(Encoding.UTF8.GetString(data.Slice(q, n))); q += n;
        }
        p = restore >= 0 ? restore : q;
        return string.Join('.', labels);
    }

    private static void U16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void U32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }

    private sealed class RecordSet
    {
        private readonly List<byte[]> items = [];
        public IReadOnlyList<byte[]> Items => items;
        public int Count => items.Count;
        public void Add(byte[] record) { if (!items.Any(r => r.AsSpan().SequenceEqual(record))) items.Add(record); }
        public void Remove(byte[] record) => items.RemoveAll(r => r.AsSpan().SequenceEqual(record));
    }
}

/// <summary>Builds the AirPrint TXT record so it always matches the IPP printer attributes.</summary>
public static class AirPrintTxt
{
    public static IReadOnlyList<string> Build(SharedPrinter printer, string resourcePath, string hostName, int port)
    {
        var urf = string.Join(',', IppPrinterService.UrfCapabilities(printer));
        // CUPS printer-type bits: 0x4 black, 0x8 color, 0x10 duplex, 0x1000 small media.
        int type = 0x0004 | 0x1000 | (printer.IsColor ? 0x0008 : 0) | (printer.IsDuplex ? 0x0010 : 0);
        bool a3 = printer.SupportedMedia.Contains("iso_a3_297x420mm") || printer.SupportedMedia.Contains("na_ledger_11x17in");
        bool legal = printer.SupportedMedia.Contains("na_legal_8.5x14in");
        return [
            "txtvers=1",
            "qtotal=1",
            "rp=" + resourcePath,
            "ty=" + Clip(printer.Title),
            "adminurl=" + $"http://{hostName}:{port.ToString(CultureInfo.InvariantCulture)}/",
            "note=" + Clip(printer.Location),
            "priority=0",
            "product=(Printly)",
            "pdl=" + string.Join(',', ["application/octet-stream", .. IppPrinterService.DocumentFormats]),
            "UUID=" + printer.StableId(hostName).ToString("D"),
            "URF=" + urf,
            "Color=" + (printer.IsColor ? "T" : "F"),
            "Duplex=" + (printer.IsDuplex ? "T" : "F"),
            "Copies=T",
            "Collate=T",
            "Transparent=T",
            "Binary=T",
            "PaperMax=" + (a3 ? "tabloid-A3" : legal ? "legal-A4" : "<legal-A4"),
            "kind=document,photo",
            "printer-state=3",
            "printer-type=0x" + type.ToString("X", CultureInfo.InvariantCulture),
            "air=none",
        ];
    }

    private static string Clip(string value) => Encoding.UTF8.GetByteCount(value) <= 200 ? value : value[..Math.Min(value.Length, 100)];
}
