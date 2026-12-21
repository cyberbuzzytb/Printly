using System.Buffers.Binary;
using System.Text;

namespace Printly.Core.Ipp;

/// <summary>IPP value tags (RFC 8010 section 3.5).</summary>
public static class IppTag
{
    public const byte OperationGroup = 0x01, JobGroup = 0x02, End = 0x03, PrinterGroup = 0x04, UnsupportedGroup = 0x05;
    public const byte Unsupported = 0x10, Unknown = 0x12, NoValue = 0x13;
    public const byte Integer = 0x21, Boolean = 0x22, Enum = 0x23;
    public const byte OctetString = 0x30, DateTime = 0x31, Resolution = 0x32, RangeOfInteger = 0x33, BeginCollection = 0x34, TextWithLanguage = 0x35, NameWithLanguage = 0x36, EndCollection = 0x37;
    public const byte Text = 0x41, Name = 0x42, Keyword = 0x44, Uri = 0x45, UriScheme = 0x46, Charset = 0x47, NaturalLanguage = 0x48, MimeMediaType = 0x49, MemberAttrName = 0x4A;

    public static bool IsDelimiter(byte tag) => tag <= 0x0F;
}

/// <summary>IPP status codes used by Printly (RFC 8011 appendix B).</summary>
public static class IppStatus
{
    public const ushort Ok = 0x0000, OkIgnoredOrSubstituted = 0x0001;
    public const ushort BadRequest = 0x0400, Forbidden = 0x0401, NotAuthenticated = 0x0402, NotPossible = 0x0404, NotFound = 0x0406,
        RequestEntityTooLarge = 0x0409, DocumentFormatNotSupported = 0x040A, AttributesOrValuesNotSupported = 0x040B,
        ConflictingAttributes = 0x040D, JobCanceled = 0x0408, DocumentFormatError = 0x0410;
    public const ushort InternalError = 0x0500, OperationNotSupported = 0x0501, VersionNotSupported = 0x0503, Busy = 0x0507;
}

public static class IppOperation
{
    public const ushort PrintJob = 0x0002, ValidateJob = 0x0004, CreateJob = 0x0005, SendDocument = 0x0006, CancelJob = 0x0008,
        GetJobAttributes = 0x0009, GetJobs = 0x000A, GetPrinterAttributes = 0x000B, CloseJob = 0x003B, IdentifyPrinter = 0x003C;
}

/// <summary>One IPP value. Collections carry their members; every other value carries raw bytes.</summary>
public sealed class IppValue
{
    public byte Tag { get; }
    public byte[] Bytes { get; }
    public IReadOnlyList<IppAttribute>? Members { get; }

    public IppValue(byte tag, byte[] bytes) { Tag = tag; Bytes = bytes; }
    private IppValue(IReadOnlyList<IppAttribute> members) { Tag = IppTag.BeginCollection; Bytes = []; Members = members; }

    public static IppValue Collection(params IppAttribute[] members) => new(members);
    public static IppValue Collection(IReadOnlyList<IppAttribute> members) => new(members);
    public static IppValue Str(byte tag, string value) => new(tag, Encoding.UTF8.GetBytes(value));
    public static IppValue Int(int value, byte tag = IppTag.Integer) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); return new(tag, b); }
    public static IppValue Bool(bool value) => new(IppTag.Boolean, [value ? (byte)1 : (byte)0]);
    public static IppValue Range(int lower, int upper) { var b = new byte[8]; BinaryPrimitives.WriteInt32BigEndian(b, lower); BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), upper); return new(IppTag.RangeOfInteger, b); }
    public static IppValue Resolution(int x, int y) { var b = new byte[9]; BinaryPrimitives.WriteInt32BigEndian(b, x); BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), y); b[8] = 3; return new(IppTag.Resolution, b); }
    public static IppValue NoValue() => new(IppTag.NoValue, []);

    public bool IsString => Tag is >= 0x40 and <= 0x5F && Tag != IppTag.MemberAttrName || Tag == IppTag.OctetString;
    public string AsString() => Tag is IppTag.TextWithLanguage or IppTag.NameWithLanguage ? DecodeWithLanguage() : Encoding.UTF8.GetString(Bytes);
    public int? AsInt() => Tag is IppTag.Integer or IppTag.Enum && Bytes.Length == 4 ? BinaryPrimitives.ReadInt32BigEndian(Bytes) : null;
    public bool? AsBool() => Tag == IppTag.Boolean && Bytes.Length == 1 ? Bytes[0] != 0 : null;
    public (int Lower, int Upper)? AsRange() => Tag == IppTag.RangeOfInteger && Bytes.Length == 8 ? (BinaryPrimitives.ReadInt32BigEndian(Bytes), BinaryPrimitives.ReadInt32BigEndian(Bytes.AsSpan(4))) : null;

    private string DecodeWithLanguage()
    {
        // textWithLanguage: u16 language length, language, u16 text length, text.
        if (Bytes.Length < 4) return "";
        int langLength = BinaryPrimitives.ReadUInt16BigEndian(Bytes);
        int textAt = 2 + langLength;
        if (textAt + 2 > Bytes.Length) return "";
        int textLength = BinaryPrimitives.ReadUInt16BigEndian(Bytes.AsSpan(textAt));
        if (textAt + 2 + textLength > Bytes.Length) return "";
        return Encoding.UTF8.GetString(Bytes, textAt + 2, textLength);
    }
}

public sealed class IppAttribute(string name, List<IppValue> values)
{
    public string Name { get; } = name;
    public List<IppValue> Values { get; } = values;
    public IppAttribute(string name, params IppValue[] values) : this(name, values.ToList()) { }

    public IppValue? First => Values.Count > 0 ? Values[0] : null;
    public string? String => First is { IsString: true } v ? v.AsString() : null;
    public int? Int => First?.AsInt();
    public IEnumerable<string> Strings => Values.Where(v => v.IsString).Select(v => v.AsString());
    public IppAttribute? Member(string memberName) => First?.Members?.FirstOrDefault(m => m.Name == memberName);
}

public sealed class IppGroup(byte tag)
{
    public byte Tag { get; } = tag;
    public List<IppAttribute> Attributes { get; } = [];
    public IppGroup Add(string name, params IppValue[] values) { Attributes.Add(new IppAttribute(name, values)); return this; }
    public IppGroup Add(IppAttribute attribute) { Attributes.Add(attribute); return this; }
}

public sealed class IppMessage
{
    public byte Major { get; init; } = 2;
    public byte Minor { get; init; }
    /// <summary>Operation id for requests, status code for responses.</summary>
    public ushort Code { get; init; }
    public int RequestId { get; init; }
    public List<IppGroup> Groups { get; } = [];
    /// <summary>Offset of the document data that follows the end-of-attributes tag.</summary>
    public int DataOffset { get; init; }

    public IppAttribute? Find(string name) => Groups.SelectMany(g => g.Attributes).FirstOrDefault(a => a.Name == name);
    public IppAttribute? Find(byte groupTag, string name) => Groups.Where(g => g.Tag == groupTag).SelectMany(g => g.Attributes).FirstOrDefault(a => a.Name == name);
    public string? String(string name) => Find(name)?.String;
    public int? Int(string name) => Find(name)?.Int;
    public IppGroup Group(byte tag)
    {
        var group = Groups.FirstOrDefault(g => g.Tag == tag);
        if (group is null) { group = new IppGroup(tag); Groups.Add(group); }
        return group;
    }
}
