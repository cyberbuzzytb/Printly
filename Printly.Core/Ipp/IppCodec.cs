using System.Buffers.Binary;
using System.Text;

namespace Printly.Core.Ipp;

/// <summary>Binary IPP encoding and decoding (RFC 8010), including nested collections.</summary>
public static class IppCodec
{
    private const int MaxCollectionDepth = 16;
    private const int MaxAttributes = 4096;

    public static IppMessage Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 9) throw new IppParseException("IPP message is shorter than its header.");
        var groups = new List<IppGroup>();
        int p = 8;
        IppGroup? group = null;
        IppAttribute? current = null;
        int attributeCount = 0;
        while (true)
        {
            if (p >= bytes.Length) throw new IppParseException("IPP message has no end-of-attributes tag.");
            byte tag = bytes[p++];
            if (tag == IppTag.End) break;
            if (IppTag.IsDelimiter(tag))
            {
                group = new IppGroup(tag);
                groups.Add(group);
                current = null;
                continue;
            }
            if (group is null) throw new IppParseException("IPP attribute appears before any attribute group.");
            string name = ReadName(bytes, ref p);
            if (tag == IppTag.EndCollection || tag == IppTag.MemberAttrName)
                throw new IppParseException("Collection syntax appears outside a collection.");
            IppValue value = tag == IppTag.BeginCollection ? ReadCollection(bytes, ref p, 1) : ReadValue(bytes, ref p, tag);
            if (name.Length > 0)
            {
                if (++attributeCount > MaxAttributes) throw new IppParseException("Too many IPP attributes.");
                current = new IppAttribute(name, new List<IppValue> { value });
                group.Attributes.Add(current);
            }
            else if (current is null) throw new IppParseException("Additional IPP value has no attribute.");
            else current.Values.Add(value);
        }
        var message = new IppMessage
        {
            Major = bytes[0],
            Minor = bytes[1],
            Code = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]),
            RequestId = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]),
            DataOffset = p,
        };
        message.Groups.AddRange(groups);
        return message;
    }

    private static string ReadName(ReadOnlySpan<byte> bytes, ref int p)
    {
        if (p + 2 > bytes.Length) throw new IppParseException("Truncated IPP attribute name length.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[p..]); p += 2;
        if (p + length > bytes.Length) throw new IppParseException("Truncated IPP attribute name.");
        string name = Encoding.UTF8.GetString(bytes.Slice(p, length)); p += length;
        return name;
    }

    private static IppValue ReadValue(ReadOnlySpan<byte> bytes, ref int p, byte tag)
    {
        if (p + 2 > bytes.Length) throw new IppParseException("Truncated IPP value length.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[p..]); p += 2;
        if (p + length > bytes.Length) throw new IppParseException("Truncated IPP value.");
        var value = new IppValue(tag, bytes.Slice(p, length).ToArray()); p += length;
        return value;
    }

    private static IppValue ReadCollection(ReadOnlySpan<byte> bytes, ref int p, int depth)
    {
        if (depth > MaxCollectionDepth) throw new IppParseException("IPP collections are nested too deeply.");
        ReadValue(bytes, ref p, IppTag.BeginCollection); // begCollection value is normally empty and is ignored.
        var members = new List<IppAttribute>();
        IppAttribute? member = null;
        while (true)
        {
            if (p >= bytes.Length) throw new IppParseException("Unterminated IPP collection.");
            byte tag = bytes[p++];
            string name = ReadName(bytes, ref p);
            if (name.Length != 0) throw new IppParseException("IPP collection member values must have empty names.");
            if (tag == IppTag.EndCollection) { ReadValue(bytes, ref p, tag); return IppValue.Collection(members); }
            if (tag == IppTag.MemberAttrName)
            {
                var memberName = ReadValue(bytes, ref p, tag);
                member = new IppAttribute(Encoding.UTF8.GetString(memberName.Bytes), new List<IppValue>());
                members.Add(member);
                continue;
            }
            if (IppTag.IsDelimiter(tag)) throw new IppParseException("Unterminated IPP collection.");
            if (member is null) throw new IppParseException("IPP collection value has no member name.");
            member.Values.Add(tag == IppTag.BeginCollection ? ReadCollection(bytes, ref p, depth + 1) : ReadValue(bytes, ref p, tag));
        }
    }

    public static byte[] Encode(IppMessage message)
    {
        using var s = new MemoryStream();
        s.WriteByte(message.Major); s.WriteByte(message.Minor); U16(s, message.Code); I32(s, message.RequestId);
        foreach (var group in message.Groups)
        {
            s.WriteByte(group.Tag);
            foreach (var attribute in group.Attributes) WriteAttribute(s, attribute);
        }
        s.WriteByte(IppTag.End);
        return s.ToArray();
    }

    private static void WriteAttribute(Stream s, IppAttribute attribute)
    {
        if (attribute.Values.Count == 0) { WriteValue(s, attribute.Name, IppValue.NoValue()); return; }
        for (int i = 0; i < attribute.Values.Count; i++) WriteValue(s, i == 0 ? attribute.Name : "", attribute.Values[i]);
    }

    private static void WriteValue(Stream s, string name, IppValue value)
    {
        s.WriteByte(value.Tag);
        Bytes16(s, Encoding.UTF8.GetBytes(name));
        if (value.Tag != IppTag.BeginCollection) { Bytes16(s, value.Bytes); return; }
        U16(s, 0);
        foreach (var member in value.Members ?? [])
        {
            s.WriteByte(IppTag.MemberAttrName); U16(s, 0); Bytes16(s, Encoding.UTF8.GetBytes(member.Name));
            var values = member.Values.Count == 0 ? [IppValue.NoValue()] : member.Values;
            foreach (var memberValue in values) WriteValue(s, "", memberValue);
        }
        s.WriteByte(IppTag.EndCollection); U16(s, 0); U16(s, 0);
    }

    private static void Bytes16(Stream s, byte[] bytes)
    {
        if (bytes.Length > ushort.MaxValue) throw new InvalidOperationException("IPP value exceeds 65535 bytes.");
        U16(s, (ushort)bytes.Length); s.Write(bytes);
    }
    private static void U16(Stream s, ushort n) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, n); s.Write(b); }
    private static void I32(Stream s, int n) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); s.Write(b); }
}

public sealed class IppParseException(string message) : Exception(message);
