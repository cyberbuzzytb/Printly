using System.Buffers.Binary;
using System.Text;

namespace Printly;

internal sealed record IppAttribute(byte Tag, string Name, byte[] Value);
internal sealed record IppRequest(byte Major, byte Minor, ushort Operation, int RequestId, List<IppAttribute> Attributes, byte[] Document)
{
    public string? Text(string name) => Attributes.FirstOrDefault(a => a.Name == name) is { } a ? Encoding.UTF8.GetString(a.Value) : null;
    public string? Value(string name) => Text(name);
}

internal static class IppCodec
{
    public static IppRequest Parse(byte[] bytes)
    {
        if (bytes.Length < 9) throw new InvalidDataException("IPP request is shorter than its header.");
        int p = 8;
        var attrs = new List<IppAttribute>();
        string currentName = "";
        while (p < bytes.Length)
        {
            byte tag = bytes[p++];
            if (tag == 0x03) break;
            if (tag <= 0x0f) { currentName = ""; continue; }
            if (p + 2 > bytes.Length) throw new InvalidDataException("Truncated IPP attribute name.");
            int nameLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p, 2)); p += 2;
            if (p + nameLen + 2 > bytes.Length) throw new InvalidDataException("Truncated IPP attribute.");
            if (nameLen > 0) currentName = Encoding.UTF8.GetString(bytes, p, nameLen);
            p += nameLen;
            int valueLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p, 2)); p += 2;
            if (p + valueLen > bytes.Length) throw new InvalidDataException("Truncated IPP attribute value.");
            attrs.Add(new(tag, currentName, bytes.AsSpan(p, valueLen).ToArray()));
            p += valueLen;
        }
        if (p > bytes.Length) throw new InvalidDataException("Malformed IPP attribute sequence.");
        return new(bytes[0], bytes[1], BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2, 2)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(4, 4)), attrs, bytes.AsSpan(p).ToArray());
    }

    public static byte[] Response(IppRequest request, ushort status, PrinterEntry printer, string printerUri, int port, string jobName = "", int jobId = 0, string? format = null, IReadOnlyList<JobSnapshot>? jobs = null)
    {
        using var ms = new AttributeStream();
        ms.WriteByte(request.Major); ms.WriteByte(request.Minor); U16(ms, status); U32(ms, request.RequestId);
        ms.WriteByte(0x01);
        Attr(ms, 0x47, "attributes-charset", "utf-8");
        Attr(ms, 0x48, "attributes-natural-language", "en");
        if (status >= 0x0400) { ms.WriteByte(0x03); return ms.ToArray(); }
        switch (request.Operation)
        {
            case 0x000b: // Get-Printer-Attributes
                ms.WriteByte(0x04); // Printer Attributes group (RFC 8010).
                Attr(ms, 0x45, "printer-uri-supported", printerUri);
                Attr(ms, 0x42, "printer-name", printer.Name);
                Attr(ms, 0x41, "printer-info", printer.Name + " via Printly");
                Attr(ms, 0x41, "printer-make-and-model", printer.Driver);
                foreach (string reason in printer.IppStateReasons) Attr(ms, 0x44, "printer-state-reasons", reason);
                AttrInt(ms, 0x23, "printer-state", printer.IppState);
                AttrBool(ms, "printer-is-accepting-jobs", true);
                AttrBool(ms, "color-supported", printer.IsColor);
                AttrInt(ms, 0x21, "queued-job-count", 0);
                Attr(ms, 0x47, "charset-configured", "utf-8");
                Attr(ms, 0x44, "ipp-versions-supported", "2.0");
                Attr(ms, 0x44, "ipp-versions-supported", "1.1");
                foreach (int operation in new[] { 2, 4, 5, 6, 8, 9, 10, 11 }) AttrInt(ms, 0x23, "operations-supported", operation);
                Attr(ms, 0x49, "document-format-supported", "application/pdf");
                Attr(ms, 0x49, "document-format-supported", "image/urf");
                Attr(ms, 0x49, "document-format-supported", "image/jpeg");
                Attr(ms, 0x49, "document-format-supported", "image/png");
                Attr(ms, 0x49, "document-format-default", "application/pdf");
                Attr(ms, 0x47, "charset-supported", "utf-8");
                Attr(ms, 0x48, "natural-language-supported", "en");
                Attr(ms, 0x44, "job-creation-attributes-supported", "copies");
                Attr(ms, 0x44, "job-creation-attributes-supported", "document-format");
                Attr(ms, 0x44, "job-creation-attributes-supported", "job-name");
                Attr(ms, 0x44, "job-creation-attributes-supported", "media");
                Attr(ms, 0x44, "job-creation-attributes-supported", "print-color-mode");
                Attr(ms, 0x44, "job-creation-attributes-supported", "print-quality");
                Attr(ms, 0x44, "job-creation-attributes-supported", "sides");
                AttrRange(ms, "copies-supported", 1, 99);
                AttrInt(ms, 0x21, "copies-default", printer.Copies);
                AttrInt(ms, 0x23, "print-quality-default", printer.Quality);
                foreach (int quality in new[] { 3, 4, 5 }) AttrInt(ms, 0x23, "print-quality-supported", quality);
                Attr(ms, 0x44, "multiple-document-handling-supported", "separate-documents-uncollated-copies");
                Attr(ms, 0x44, "multiple-document-handling-supported", "separate-documents-collated-copies");
                Attr(ms, 0x44, "print-color-mode-supported", printer.IsColor ? "color" : "monochrome");
                if (printer.IsColor) Attr(ms, 0x44, "print-color-mode-supported", "monochrome");
                Attr(ms, 0x44, "print-color-mode-default", printer.ColorMode);
                Attr(ms, 0x44, "sides-supported", "one-sided");
                if (printer.IsDuplex) Attr(ms, 0x44, "sides-supported", "two-sided-long-edge");
                if (printer.IsDuplex) Attr(ms, 0x44, "sides-supported", "two-sided-short-edge");
                Attr(ms, 0x44, "sides-default", printer.Sides);
                string defaultMedia = PaperCatalog.MediaFor(printer.Paper);
                Attr(ms, 0x44, "media-default", defaultMedia);
                foreach (var paper in printer.PaperChoices) Attr(ms, 0x44, "media-supported", paper.Media);
                var urfCapabilities = new List<string> { "RS300" };
                if (printer.IsColor) urfCapabilities.Add("SRGB24");
                urfCapabilities.AddRange(["W8", "CP1", "IS1", "OB10", "PQ3-4-5", "MT1-2-3-4-5-6", "DM3"]);
                foreach (string urf in urfCapabilities)
                    Attr(ms, 0x44, "urf-supported", urf);
                AttrResolution(ms, "printer-resolution-default", 300, 300);
                AttrResolution(ms, "printer-resolution-supported", 300, 300);
                Attr(ms, 0x41, "printer-device-id", "MFG:Windows;MDL:" + printer.Name + ";CMD:PDF,JPEG,PNG,URF;CLS:PRINTER;");
                Attr(ms, 0x41, "printer-location", "");
                Attr(ms, 0x44, "uri-security-supported", "none");
                Attr(ms, 0x44, "uri-authentication-supported", "none");
                break;
            case 0x0002: // Print-Job
            case 0x0005: // Create-Job
            case 0x0006: // Send-Document: same job attributes as Print-Job (RFC 8011 4.3.1.2).
                ms.WriteByte(0x02);
                AttrInt(ms, 0x21, "job-id", jobId);
                Attr(ms, 0x45, "job-uri", $"ipp://{Environment.MachineName}.local:{port}/ipp/jobs/{jobId}");
                Attr(ms, 0x42, "job-name", jobName);
                AttrInt(ms, 0x23, "job-state", request.Operation == 0x0005 ? 3 : 9);
                Attr(ms, 0x44, "job-state-reasons", "none");
                Attr(ms, 0x49, "document-format", format ?? "application/pdf");
                break;
            case 0x0004: // Validate-Job
                break;
            case 0x0009: // Get-Job-Attributes
                if (jobs is not null && jobs.FirstOrDefault(j => j.Id == jobId) is { } one) WriteJob(ms, one, port);
                break;
            case 0x000a: // Get-Jobs
                if (jobs is not null) foreach (var job in jobs) WriteJob(ms, job, port);
                break;
            case 0x0008: // Cancel-Job
                break;
        }
        ms.WriteByte(0x03);
        return ms.ToArray();
    }

    private sealed class AttributeStream : MemoryStream
    {
        public string? LastName { get; set; }
    }
    private static void WriteName(Stream s, string name)
    {
        // Additional values of a set use a zero-length name (RFC 8010).
        bool continuation = s is AttributeStream prior && prior.LastName == name;
        var bytes = continuation ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(name);
        U16(s, (ushort)bytes.Length);
        s.Write(bytes);
        if (s is AttributeStream output) output.LastName = name;
    }
    private static void Attr(Stream s, byte tag, string name, string value)
    {
        s.WriteByte(tag); var v = Encoding.UTF8.GetBytes(value); WriteName(s, name); U16(s, (ushort)v.Length); s.Write(v);
    }
    private static void AttrInt(Stream s, byte tag, string name, int value)
    {
        s.WriteByte(tag); WriteName(s, name); U16(s, 4); Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); s.Write(b);
    }
    private static void AttrBool(Stream s, string name, bool value)
    {
        s.WriteByte(0x22); WriteName(s, name); U16(s, 1); s.WriteByte(value ? (byte)1 : (byte)0);
    }
    private static void AttrRange(Stream s, string name, int lower, int upper)
    {
        s.WriteByte(0x33); WriteName(s, name); U16(s, 8); Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt32BigEndian(b, lower); BinaryPrimitives.WriteInt32BigEndian(b[4..], upper); s.Write(b);
    }
    private static void AttrResolution(Stream s, string name, int xDpi, int yDpi)
    {
        s.WriteByte(0x32); WriteName(s, name); U16(s, 9);
        Span<byte> b = stackalloc byte[9]; BinaryPrimitives.WriteInt32BigEndian(b, xDpi); BinaryPrimitives.WriteInt32BigEndian(b[4..], yDpi); b[8] = 3; s.Write(b);
    }
    private static void WriteJob(Stream s, JobSnapshot job, int port)
    {
        s.WriteByte(0x02); AttrInt(s, 0x21, "job-id", job.Id); Attr(s, 0x45, "job-uri", $"ipp://{Environment.MachineName}.local:{port}/ipp/jobs/{job.Id}");
        Attr(s, 0x42, "job-name", job.Name); AttrInt(s, 0x23, "job-state", job.State); Attr(s, 0x44, "job-state-reasons", job.State == 8 ? "aborted-by-system" : "none");
        Attr(s, 0x49, "document-format", job.Format); Attr(s, 0x42, "printer-name", job.Printer);
    }
    private static string NormalizeMedia(string paper) => paper switch
    {
        "NorthAmericaLetter" => "na_letter_8.5x11in",
        "ISOA4" or "A4" => "iso_a4_210x297mm",
        "NorthAmericaLegal" => "na_legal_8.5x14in",
        "NorthAmericaA4" => "na_letter_8.5x11in",
        _ => "na_letter_8.5x11in"
    };
    private static void U16(Stream s, ushort n) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, n); s.Write(b); }
    private static void U32(Stream s, int n) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); s.Write(b); }
}
