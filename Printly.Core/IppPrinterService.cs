using System.Diagnostics;
using Printly.Core.Ipp;
using Printly.Core.Raster;
using static Printly.Core.Ipp.IppValue;

namespace Printly.Core;

public sealed record IppRequestContext(string ResourcePath, string HostHeader, string RemoteAddress);

/// <summary>
/// Implements the IPP/2.0 printer object for every shared queue: attribute reporting, job
/// creation, document submission and job queries (RFC 8011, PWG 5100.12, AirPrint TXT/URF).
/// Transport (HTTP framing) lives in <see cref="IppHttpServer"/>.
/// </summary>
public sealed class IppPrinterService
{
    /// <summary>
    /// Accepted formats. PDF, Apple Raster, JPEG and PNG serve AirPrint; PWG Raster and PCLm (a PDF subset made of
    /// raster strips) are what Android's Default Print Service and Mopria send to IPP Everywhere printers.
    /// </summary>
    public static readonly string[] DocumentFormats = ["application/pdf", "application/PCLm", "image/pwg-raster", "image/urf", "image/jpeg", "image/png"];
    public static readonly string[] UrfCapabilitiesBase = ["W8", "CP1", "IS1", "OB10", "PQ3-4-5", "MT1-2-3-4-5-6", "DM1"];
    private static readonly int[] Operations = [IppOperation.PrintJob, IppOperation.ValidateJob, IppOperation.CreateJob, IppOperation.SendDocument,
        IppOperation.CancelJob, IppOperation.GetJobAttributes, IppOperation.GetJobs, IppOperation.GetPrinterAttributes];
    private static readonly string[] JobTemplate = ["copies", "media", "media-col", "number-up", "orientation-requested", "page-ranges", "presentation-direction-number-up", "print-color-mode", "print-quality", "print-scaling", "sides"];
    private static readonly HashSet<string> PrinterDescriptionGroupNames = ["all", "printer-description", "job-template"];
    private static readonly HashSet<string> JobDescriptionGroupNames = ["all", "job-description", "job-template"];

    private readonly Func<IReadOnlyList<SharedPrinter>> printers;
    private readonly Stopwatch upTime = Stopwatch.StartNew();
    public JobManager Jobs { get; }
    public string HostName { get; }
    public int Port { get; set; }
    public long MaxDocumentBytes { get; init; } = 256L * 1024 * 1024;

    public IppPrinterService(Func<IReadOnlyList<SharedPrinter>> printers, IPrintSink sink, string hostName)
    {
        this.printers = printers;
        HostName = hostName;
        Jobs = new JobManager(sink, () => UpTime);
    }

    /// <summary>printer-up-time in seconds; always at least 1 (RFC 8011 5.4.29).</summary>
    public int UpTime => (int)Math.Min(int.MaxValue, upTime.ElapsedMilliseconds / 1000 + 1);

    public IReadOnlyDictionary<string, SharedPrinter> Routes => PrinterRoutes.Build(printers());

    public string PrinterUri(SharedPrinter printer, string? host = null) => $"ipp://{host ?? HostName}:{Port}/{PrinterRoutes.ResourcePath(Routes, printer)}";

    /// <summary>Resolves a queue from the request path or printer-uri, tolerating legacy and double-escaped paths.</summary>
    public SharedPrinter? Resolve(string resourcePath, string? printerUri)
    {
        var routes = Routes;
        foreach (string candidate in Candidates(resourcePath, printerUri))
        {
            string path = candidate.Trim('/');
            if (path.StartsWith(PrinterRoutes.Prefix, StringComparison.OrdinalIgnoreCase) && routes.TryGetValue(path[PrinterRoutes.Prefix.Length..], out var bySlug)) return bySlug;
            // Printly 0.2 advertised rp=ipp/<escaped name>; iOS may have cached that record.
            string last = path.Split('/').LastOrDefault() ?? "";
            for (int i = 0; i < 3 && last.Length > 0; i++)
            {
                var byName = routes.Values.FirstOrDefault(p => p.Name.Equals(last, StringComparison.OrdinalIgnoreCase));
                if (byName is not null) return byName;
                string unescaped = Uri.UnescapeDataString(last);
                if (unescaped == last) break;
                last = unescaped;
            }
            if (path is "ipp/print" or "ipp" or "" && routes.Count == 1) return routes.Values.First();
        }
        return null;
    }

    private static IEnumerable<string> Candidates(string resourcePath, string? printerUri)
    {
        if (Uri.TryCreate(printerUri, UriKind.Absolute, out var uri)) yield return uri.AbsolutePath;
        int query = resourcePath.IndexOf('?');
        yield return query >= 0 ? resourcePath[..query] : resourcePath;
    }

    public IppMessage Handle(IppMessage request, ReadOnlyMemory<byte> body, IppRequestContext context)
    {
        var response = new IppMessage { Major = request.Major is 1 or 2 ? request.Major : (byte)2, Minor = request.Major is 1 or 2 ? request.Minor : (byte)0, RequestId = request.RequestId, Code = IppStatus.Ok };
        var operation = response.Group(IppTag.OperationGroup);
        operation.Add("attributes-charset", Str(IppTag.Charset, "utf-8"));
        operation.Add("attributes-natural-language", Str(IppTag.NaturalLanguage, "en"));

        ushort status = Validate(request, out string message);
        SharedPrinter? printer = null;
        if (status == IppStatus.Ok)
        {
            printer = Resolve(context.ResourcePath, request.String("printer-uri") ?? request.String("job-uri"));
            if (printer is null) { status = IppStatus.NotFound; message = "The requested printer is not shared."; }
        }
        if (status == IppStatus.Ok)
        {
            try { status = Dispatch(request, body, printer!, response, context, out message); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status = IppStatus.InternalError; message = "Printly could not process the request: " + ex.Message; }
        }
        if (message.Length > 0) operation.Add("status-message", Str(IppTag.Text, Truncate(message, 255)));
        if (status >= 0x0400) response.Groups.RemoveAll(g => g.Tag != IppTag.OperationGroup && g.Tag != IppTag.UnsupportedGroup);
        return new IppMessage { Major = response.Major, Minor = response.Minor, RequestId = response.RequestId, Code = status }.With(response.Groups);
    }

    private static ushort Validate(IppMessage request, out string message)
    {
        message = "";
        if (request.Major is not (1 or 2)) { message = "Only IPP/1.1 and IPP/2.x are supported."; return IppStatus.VersionNotSupported; }
        if (request.RequestId <= 0) { message = "request-id must be greater than zero."; return IppStatus.BadRequest; }
        var first = request.Groups.FirstOrDefault();
        if (first is null || first.Tag != IppTag.OperationGroup || first.Attributes.Count < 2
            || first.Attributes[0].Name != "attributes-charset" || first.Attributes[1].Name != "attributes-natural-language")
        { message = "attributes-charset and attributes-natural-language must be the first operation attributes."; return IppStatus.BadRequest; }
        if (request.Groups.Count(g => g.Tag == IppTag.OperationGroup) > 1) { message = "Duplicate operation attributes group."; return IppStatus.BadRequest; }
        if (!first.Attributes[0].String!.Equals("utf-8", StringComparison.OrdinalIgnoreCase) && !first.Attributes[0].String!.Equals("us-ascii", StringComparison.OrdinalIgnoreCase))
        { message = "Unsupported charset."; return IppStatus.AttributesOrValuesNotSupported; }
        if (first.Attributes.All(a => a.Name is not ("printer-uri" or "job-uri"))) { message = "printer-uri is required."; return IppStatus.BadRequest; }
        return IppStatus.Ok;
    }

    private ushort Dispatch(IppMessage request, ReadOnlyMemory<byte> body, SharedPrinter printer, IppMessage response, IppRequestContext context, out string message)
    {
        message = "";
        string host = HostFrom(context.HostHeader);
        switch (request.Code)
        {
            case IppOperation.GetPrinterAttributes:
                {
                    var requested = Requested(request, PrinterDescriptionGroupNames);
                    // media-col-database is large and only returned when named explicitly (PWG 5100.7 6.6.4).
                    bool wantsDatabase = request.Find("requested-attributes")?.Strings.Contains("media-col-database") == true;
                    var group = response.Group(IppTag.PrinterGroup);
                    foreach (var attribute in PrinterAttributes(printer, host))
                    {
                        if (attribute.Name == "media-col-database" && !wantsDatabase) continue;
                        if (requested is null || requested.Contains(attribute.Name)) group.Add(attribute);
                    }
                    return IppStatus.Ok;
                }
            case IppOperation.ValidateJob:
                {
                    var status = CheckFormat(request, null, out message, out _);
                    if (status != IppStatus.Ok) return status;
                    ParseOptions(request, printer, response, out bool substituted);
                    return substituted ? IppStatus.OkIgnoredOrSubstituted : IppStatus.Ok;
                }
            case IppOperation.PrintJob:
                {
                    var document = body[request.DataOffset..];
                    if (document.Length == 0) { message = "Print-Job requires document data."; return IppStatus.BadRequest; }
                    var status = CheckFormat(request, document.Span, out message, out string format);
                    if (status != IppStatus.Ok) return status;
                    var options = ParseOptions(request, printer, response, out bool substituted);
                    if (IsPclm(request)) options = options with { PageRanges = null };
                    if (!CopiesDecided(request, printer) && CarriesCopies(request, format)) options = options with { Copies = 1 };
                    var job = Jobs.Create(printer.Name, JobName(request), UserName(request), options, awaitingDocument: false);
                    job.SetDocument(format, document.ToArray());
                    Jobs.Enqueue(job);
                    WriteJob(response.Group(IppTag.JobGroup), job, printer, host, ["job-id", "job-uri", "job-state", "job-state-reasons", "job-state-message"]);
                    return substituted ? IppStatus.OkIgnoredOrSubstituted : IppStatus.Ok;
                }
            case IppOperation.CreateJob:
                {
                    var options = ParseOptions(request, printer, response, out bool substituted);
                    var job = Jobs.Create(printer.Name, JobName(request), UserName(request), options, awaitingDocument: true);
                    job.CopiesDecided = CopiesDecided(request, printer);
                    WriteJob(response.Group(IppTag.JobGroup), job, printer, host, ["job-id", "job-uri", "job-state", "job-state-reasons", "job-state-message"]);
                    return substituted ? IppStatus.OkIgnoredOrSubstituted : IppStatus.Ok;
                }
            case IppOperation.SendDocument:
                {
                    var job = FindJob(request, printer, out var lookupStatus, out message);
                    if (job is null) return lookupStatus;
                    if (request.Find("last-document")?.First?.AsBool() is null) { message = "last-document is required."; return IppStatus.BadRequest; }
                    var document = body[request.DataOffset..];
                    var status = CheckFormat(request, document.Span, out message, out string format);
                    if (status != IppStatus.Ok) return status;
                    if (document.Length == 0) { message = "Printly accepts one document per job; send it with last-document=true."; return IppStatus.BadRequest; }
                    if (!job.TryAttachDocument(format, document.ToArray(), oneCopy: !job.CopiesDecided && CarriesCopies(request, format))) { message = "This job is no longer accepting documents."; return IppStatus.NotPossible; }
                    Jobs.Enqueue(job);
                    WriteJob(response.Group(IppTag.JobGroup), job, printer, host, ["job-id", "job-uri", "job-state", "job-state-reasons", "job-state-message"]);
                    return IppStatus.Ok;
                }
            case IppOperation.CancelJob:
                {
                    var job = FindJob(request, printer, out var lookupStatus, out message);
                    if (job is null) return lookupStatus;
                    if (!Jobs.Cancel(job)) { message = "The job has already finished."; return IppStatus.NotPossible; }
                    return IppStatus.Ok;
                }
            case IppOperation.GetJobAttributes:
                {
                    var job = FindJob(request, printer, out var lookupStatus, out message);
                    if (job is null) return lookupStatus;
                    WriteJob(response.Group(IppTag.JobGroup), job, printer, host, Requested(request, JobDescriptionGroupNames));
                    return IppStatus.Ok;
                }
            case IppOperation.GetJobs:
                {
                    string which = request.String("which-jobs") ?? "not-completed";
                    if (which is not ("not-completed" or "completed" or "all")) { UnsupportedValue(response, "which-jobs", Str(IppTag.Keyword, which)); message = "Unsupported which-jobs value."; return IppStatus.AttributesOrValuesNotSupported; }
                    int limit = request.Int("limit") is int l and > 0 ? l : int.MaxValue;
                    // RFC 8011 4.2.6.1: without requested-attributes, Get-Jobs returns job-id and job-uri only.
                    HashSet<string>? requested = request.Find("requested-attributes") is null ? ["job-id", "job-uri"] : Requested(request, JobDescriptionGroupNames);
                    // my-jobs (RFC 8011 4.2.6.1): only jobs submitted under the requesting user name.
                    bool mine = request.Find("my-jobs")?.First?.AsBool() ?? false;
                    string user = UserName(request);
                    var selected = Jobs.ForPrinter(printer.Name)
                        .Where(j => which == "all" || (which == "completed") == JobState.IsTerminal(j.State))
                        .Where(j => !mine || string.Equals(j.UserName, user, StringComparison.Ordinal))
                        .OrderBy(j => JobState.IsTerminal(j.State)).ThenByDescending(j => j.Id).Take(limit);
                    foreach (var job in selected) WriteJob(NewGroup(response, IppTag.JobGroup), job, printer, host, requested);
                    return IppStatus.Ok;
                }
            default:
                message = "Operation not supported.";
                return IppStatus.OperationNotSupported;
        }
    }

    private static IppGroup NewGroup(IppMessage response, byte tag)
    {
        // Each job in Get-Jobs gets its own job attributes group. Drop the empty one Group() may have created.
        response.Groups.RemoveAll(g => g.Tag == tag && g.Attributes.Count == 0);
        var group = new IppGroup(tag); response.Groups.Add(group); return group;
    }

    private PrintJob? FindJob(IppMessage request, SharedPrinter printer, out ushort status, out string message)
    {
        status = IppStatus.Ok; message = "";
        int? id = request.Int("job-id");
        if (id is null && Uri.TryCreate(request.String("job-uri"), UriKind.Absolute, out var uri) && int.TryParse(uri.Segments.LastOrDefault(), out int fromUri)) id = fromUri;
        if (id is null) { status = IppStatus.BadRequest; message = "job-id is required."; return null; }
        var job = Jobs.Get(id.Value);
        if (job is null || job.PrinterName != printer.Name) { status = IppStatus.NotFound; message = "The job does not exist."; return null; }
        return job;
    }

    private ushort CheckFormat(IppMessage request, ReadOnlySpan<byte> document, out string message, out string format)
    {
        message = "";
        string? compression = request.String("compression");
        if (compression is not null and not "none") { message = "Compression is not supported."; format = ""; return 0x040F; }
        format = (request.String("document-format") ?? "application/octet-stream").Trim().ToLowerInvariant();
        int semicolon = format.IndexOf(';');
        if (semicolon >= 0) format = format[..semicolon].Trim();
        if (format == "application/octet-stream") format = document.Length > 0 ? DetectFormat(document) : format;
        if (format == "application/octet-stream" && document.Length == 0) return IppStatus.Ok; // Validate-Job / Send-Document will detect later.
        if (!DocumentFormats.Contains(format, StringComparer.OrdinalIgnoreCase)) { message = $"Document format '{format}' is not supported."; return IppStatus.DocumentFormatNotSupported; }
        // PCLm is a strict subset of PDF, so it is printed (and saved) by the PDF path.
        if (format == "application/pclm") format = "application/pdf";
        return IppStatus.Ok;
    }

    /// <summary>
    /// PCLm documents are rendered by the phone with only the chosen pages, so page-ranges (if a client sends it
    /// anyway) must not be applied a second time.
    /// </summary>
    private static bool IsPclm(IppMessage request) =>
        request.String("document-format")?.Trim().StartsWith("application/pclm", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The phone named a number of copies, or the owner fixed one.</summary>
    private static bool CopiesDecided(IppMessage request, SharedPrinter printer) =>
        printer.Locks.HasFlag(PhoneLocks.Copies) || (request.Find(IppTag.JobGroup, "copies") ?? request.Find(IppTag.OperationGroup, "copies")) is not null;

    /// <summary>Pages drawn by the phone already repeat for each copy, so the owner's usual number must not multiply them.</summary>
    private static bool CarriesCopies(IppMessage request, string format) => IsPclm(request) || RasterDecoder.IsRasterFormat(format);

    public static string DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("%PDF-"u8)) return "application/pdf";
        if (data.StartsWith("UNIRAST\0"u8)) return "image/urf";
        if (data.StartsWith("RaS2"u8)) return "image/pwg-raster";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        if (data.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10])) return "image/png";
        return "application/octet-stream";
    }

    /// <summary>The print choices a phone sent, for the log: " copies=1 number-up=2". Empty when it sent none.</summary>
    internal static string Choices(IppMessage request) => string.Concat(JobTemplate
        .Select(name => request.Find(IppTag.JobGroup, name)).OfType<IppAttribute>()
        .Select(a => $" {a.Name}={a.String ?? a.Int?.ToString() ?? "(set)"}"));

    private PrintOptions ParseOptions(IppMessage request, SharedPrinter printer, IppMessage response, out bool substituted)
    {
        bool changed = false;
        void Unsupported(IppAttribute attribute) { changed = true; response.Group(IppTag.UnsupportedGroup).Add(new IppAttribute(attribute.Name, attribute.Values)); }
        IppAttribute? Job(string name) => request.Find(IppTag.JobGroup, name) ?? request.Find(IppTag.OperationGroup, name);
        // A locked choice is skipped, not refused: the job should print the owner's way instead of failing on the phone.
        IppAttribute? Open(PhoneLocks choice, string name) => printer.Locks.HasFlag(choice) ? null : Job(name);

        int copies = printer.DefaultCopies;
        if (Open(PhoneLocks.Copies, "copies") is { } c) { if (c.Int is int n and >= 1 and <= 99) copies = n; else Unsupported(c); }

        string sides = printer.EffectiveSides;
        if (Open(PhoneLocks.Sides, "sides") is { } s)
        {
            string v = s.String ?? "";
            if (v == "one-sided" || printer.IsDuplex && v is "two-sided-long-edge" or "two-sided-short-edge") sides = v; else Unsupported(s);
        }

        string color = printer.EffectiveColorMode;
        if (Open(PhoneLocks.Color, "print-color-mode") is { } cm)
        {
            string v = cm.String ?? "";
            if (v is "monochrome" or "auto-monochrome" or "process-monochrome") color = "monochrome";
            else if (v is "color" or "auto") color = printer.IsColor ? "color" : "monochrome";
            else Unsupported(cm);
        }

        string media = printer.EffectiveDefaultMedia;
        if (Open(PhoneLocks.Paper, "media") is { } m)
        {
            string v = m.String ?? "";
            if (printer.SupportedMedia.Contains(v)) media = v;
            else if (MediaCatalog.Find(v) is { } known && printer.SupportedMedia.Contains(known.Pwg)) media = known.Pwg;
            else Unsupported(m);
        }
        else if (Open(PhoneLocks.Paper, "media-col") is { } mc)
        {
            var size = mc.Member("media-size")?.First?.Members;
            int? x = size?.FirstOrDefault(a => a.Name == "x-dimension")?.Int, y = size?.FirstOrDefault(a => a.Name == "y-dimension")?.Int;
            string? sizeName = mc.Member("media-size-name")?.String ?? mc.Member("media-key")?.String;
            MediaSize? match = x is int w && y is int h ? MediaCatalog.Match(printer.SupportedMedia, w, h) : MediaCatalog.Find(sizeName);
            if (match is not null && printer.SupportedMedia.Contains(match.Pwg)) media = match.Pwg;
            else if (sizeName is not null && printer.SupportedMedia.Contains(sizeName)) media = sizeName;
            else if (x is not null || sizeName is not null) Unsupported(mc);
        }

        int? orientation = null;
        if (Job("orientation-requested") is { } o) { if (o.Int is int n and >= 3 and <= 7) orientation = n == 7 ? null : n; else Unsupported(o); }

        int quality = printer.DefaultQuality;
        if (Open(PhoneLocks.Quality, "print-quality") is { } q) { if (q.Int is int n and >= 3 and <= 5) quality = n; else Unsupported(q); }

        int perSheet = printer.PagesPerSheet;
        if (Open(PhoneLocks.PagesPerSheet, "number-up") is { } nu) { if (nu.Int is int n && printer.PagesPerSheetChoices.Contains(n)) perSheet = n; else Unsupported(nu); }

        if (Job("presentation-direction-number-up") is { } direction && direction.String != "toright-tobottom") Unsupported(direction);

        string scaling = "auto";
        if (Job("print-scaling") is { } ps) { string v = ps.String ?? ""; if (v is "auto" or "auto-fit" or "fill" or "fit" or "none") scaling = v; else Unsupported(ps); }

        List<PageRange>? ranges = null;
        if (Job("page-ranges") is { } pr)
        {
            var parsed = pr.Values.Select(v => v.AsRange()).ToList();
            if (parsed.Count is > 0 and <= 100 && parsed.All(r => r is { Lower: >= 1 } x && x.Upper >= x.Lower))
            {
                ranges = parsed.Select(r => new PageRange(r!.Value.Lower, r.Value.Upper)).OrderBy(r => r.First).ToList();
                if (ranges.Count == 1 && ranges[0].First == 1 && ranges[0].Last == int.MaxValue) ranges = null;
            }
            else Unsupported(pr);
        }

        substituted = changed;
        return new PrintOptions(copies, sides, color, media, orientation, quality, scaling, ranges,
            ManualDuplex: printer.ManualDuplex, BacksReversed: printer.BacksReversed, BacksRotated: printer.BacksRotated, DriverFlipGuide: printer.DriverFlipGuide,
            PagesPerSheet: perSheet);
    }

    private static void UnsupportedValue(IppMessage response, string name, IppValue value) => response.Group(IppTag.UnsupportedGroup).Add(name, value);

    private static HashSet<string>? Requested(IppMessage request, HashSet<string> groupNames)
    {
        var requested = request.Find("requested-attributes");
        if (requested is null) return null;
        var names = requested.Strings.ToHashSet(StringComparer.Ordinal);
        return names.Overlaps(groupNames) ? null : names;
    }

    private static string JobName(IppMessage request)
    {
        string? name = request.String("job-name") ?? request.String("document-name");
        if (string.IsNullOrWhiteSpace(name)) return "Print job";
        return Truncate(name.Trim(), 255);
    }

    private static string UserName(IppMessage request) => Truncate(request.String("requesting-user-name") is { Length: > 0 } user ? user : "anonymous", 255);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private string HostFrom(string hostHeader)
    {
        // Answer with the name the client used (IP literal or .local) so URIs stay reachable.
        if (string.IsNullOrWhiteSpace(hostHeader)) return HostName;
        string host = hostHeader.Trim();
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            return end > 0 ? host[..(end + 1)] : HostName;
        }
        int colon = host.LastIndexOf(':');
        if (colon > 0) host = host[..colon];
        return host.Length == 0 || host.Any(ch => ch is '/' or '@' or ' ' or '?' or '#') ? HostName : host;
    }

    private void WriteJob(IppGroup group, PrintJob job, SharedPrinter printer, string host, IEnumerable<string>? requested)
    {
        var want = requested?.ToHashSet(StringComparer.Ordinal);
        bool W(string name) => want is null || want.Contains(name);
        string printerUri = PrinterUri(printer, host);
        if (W("job-id")) group.Add("job-id", Int(job.Id));
        if (W("job-uri")) group.Add("job-uri", Str(IppTag.Uri, $"{printerUri}/jobs/{job.Id}"));
        if (W("job-printer-uri")) group.Add("job-printer-uri", Str(IppTag.Uri, printerUri));
        if (W("job-name")) group.Add("job-name", Str(IppTag.Name, job.Name));
        if (W("job-originating-user-name")) group.Add("job-originating-user-name", Str(IppTag.Name, job.UserName));
        if (W("job-state")) group.Add("job-state", Int(job.State, IppTag.Enum));
        if (W("job-state-reasons")) group.Add("job-state-reasons", Str(IppTag.Keyword, job.Reason));
        if (W("job-state-message") && job.Message.Length > 0) group.Add("job-state-message", Str(IppTag.Text, Truncate(job.Message, 255)));
        if (W("document-format") && job.Format != "application/octet-stream") group.Add("document-format", Str(IppTag.MimeMediaType, job.Format));
        if (W("job-printer-up-time")) group.Add("job-printer-up-time", Int(UpTime));
        if (W("time-at-creation")) group.Add("time-at-creation", Int((int)job.CreatedAt));
        if (W("time-at-processing")) group.Add("time-at-processing", job.ProcessingAt is long p ? Int((int)p) : NoValue());
        if (W("time-at-completed")) group.Add("time-at-completed", job.CompletedAt is long c ? Int((int)c) : NoValue());
        if (W("copies")) group.Add("copies", Int(job.Options.Copies));
        if (W("number-up")) group.Add("number-up", Int(job.Options.PagesPerSheet));
        if (W("media")) group.Add("media", Str(IppTag.Keyword, job.Options.Media));
        if (W("sides")) group.Add("sides", Str(IppTag.Keyword, job.Options.Sides));
        if (W("print-color-mode")) group.Add("print-color-mode", Str(IppTag.Keyword, job.Options.ColorMode));
        if (W("print-quality")) group.Add("print-quality", Int(job.Options.Quality, IppTag.Enum));
        if (W("page-ranges") && job.Options.PageRanges is { Count: > 0 } pages)
            group.Add(new IppAttribute("page-ranges", pages.Select(r => Range(r.First, r.Last)).ToList()));
        if (W("job-impressions-completed")) group.Add("job-impressions-completed", Int(0));
        if (W("number-of-documents")) group.Add("number-of-documents", Int(job.AwaitingDocument ? 0 : 1));
    }

    /// <summary>The full printer description. Kept consistent with the Bonjour TXT record built by <see cref="AirPrintTxt"/>.</summary>
    public IEnumerable<IppAttribute> PrinterAttributes(SharedPrinter printer, string? host = null)
    {
        string h = host ?? HostName;
        string uri = PrinterUri(printer, h);
        bool Locked(PhoneLocks choice) => printer.Locks.HasFlag(choice);
        int copies = Math.Clamp(printer.DefaultCopies, 1, 99), quality = printer.DefaultQuality is >= 3 and <= 5 ? printer.DefaultQuality : 4;
        static IppAttribute Make(string name, params IppValue[] values) => new(name, values);
        var list = new List<IppAttribute>
        {
            Make("printer-uri-supported", Str(IppTag.Uri, uri)),
            Make("uri-security-supported", Str(IppTag.Keyword, "none")),
            Make("uri-authentication-supported", Str(IppTag.Keyword, "none")),
            Make("printer-name", Str(IppTag.Name, Truncate(printer.Title, 127))),
            Make("printer-info", Str(IppTag.Text, Truncate(printer.Title, 127))),
            Make("printer-location", Str(IppTag.Text, printer.Location)),
            Make("printer-make-and-model", Str(IppTag.Text, Truncate(printer.MakeAndModel, 127))),
            Make("printer-more-info", Str(IppTag.Uri, $"http://{h}:{Port}/")),
            Make("printer-uuid", Str(IppTag.Uri, "urn:uuid:" + printer.StableId(HostName).ToString("D"))),
            Make("printer-device-id", Str(IppTag.Text, $"MFG:Printly;MDL:{DeviceIdSafe(printer.Title)};CMD:PDF,PCLM,PWG,URF,JPEG,PNG;CLS:PRINTER;")),
            Make("printer-state", Int(Jobs.IsBusy(printer.Name) ? 4 : 3, IppTag.Enum)),
            Make("printer-state-reasons", StateReasons(printer.StatusMessage).Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("printer-state-message", Str(IppTag.Text, Truncate(printer.StatusMessage, 255))),
            Make("printer-is-accepting-jobs", Bool(true)),
            Make("printer-up-time", Int(UpTime)),
            Make("queued-job-count", Int(Jobs.ForPrinter(printer.Name).Count(j => !JobState.IsTerminal(j.State)))),
            Make("ipp-versions-supported", Str(IppTag.Keyword, "1.1"), Str(IppTag.Keyword, "2.0")),
            Make("operations-supported", Operations.Select(o => Int(o, IppTag.Enum)).ToArray()),
            Make("charset-configured", Str(IppTag.Charset, "utf-8")),
            Make("charset-supported", Str(IppTag.Charset, "utf-8")),
            Make("natural-language-configured", Str(IppTag.NaturalLanguage, "en")),
            Make("generated-natural-language-supported", Str(IppTag.NaturalLanguage, "en")),
            Make("document-format-default", Str(IppTag.MimeMediaType, "application/octet-stream")),
            Make("document-format-supported", new[] { "application/octet-stream" }.Concat(DocumentFormats).Select(f => Str(IppTag.MimeMediaType, f)).ToArray()),
            Make("compression-supported", Str(IppTag.Keyword, "none")),
            Make("pdl-override-supported", Str(IppTag.Keyword, "attempted")),
            Make("multiple-document-jobs-supported", Bool(false)),
            Make("multiple-operation-time-out", Int(120)),
            Make("multiple-operation-time-out-action", Str(IppTag.Keyword, "abort-job")),
            Make("which-jobs-supported", Str(IppTag.Keyword, "completed"), Str(IppTag.Keyword, "not-completed")),
            Make("job-ids-supported", Bool(true)),
            Make("preferred-attributes-supported", Bool(false)),
            Make("job-creation-attributes-supported", JobTemplate.Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("copies-default", Int(copies)),
            Make("copies-supported", Locked(PhoneLocks.Copies) ? Range(copies, copies) : Range(1, 99)),
            Make("print-quality-default", Int(quality, IppTag.Enum)),
            Make("print-quality-supported", (Locked(PhoneLocks.Quality) ? new[] { quality } : [3, 4, 5]).Select(q => Int(q, IppTag.Enum)).ToArray()),
            Make("print-color-mode-default", Str(IppTag.Keyword, printer.EffectiveColorMode)),
            Make("print-color-mode-supported", (Locked(PhoneLocks.Color) ? new[] { printer.EffectiveColorMode } : printer.IsColor ? ["auto", "color", "monochrome"] : ["auto", "monochrome"]).Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("color-supported", Bool(printer.IsColor)),
            Make("sides-default", Str(IppTag.Keyword, printer.EffectiveSides)),
            Make("sides-supported", (Locked(PhoneLocks.Sides) ? new[] { printer.EffectiveSides } : printer.IsDuplex ? ["one-sided", "two-sided-long-edge", "two-sided-short-edge"] : ["one-sided"]).Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("orientation-requested-default", Int(3, IppTag.Enum)),
            Make("orientation-requested-supported", Int(3, IppTag.Enum), Int(4, IppTag.Enum), Int(5, IppTag.Enum), Int(6, IppTag.Enum)),
            Make("page-ranges-supported", Bool(true)),
            Make("number-up-default", Int(printer.PagesPerSheet)),
            Make("number-up-supported", printer.PagesPerSheetChoices.Select(n => Int(n)).ToArray()),
            Make("presentation-direction-number-up-default", Str(IppTag.Keyword, "toright-tobottom")),
            Make("presentation-direction-number-up-supported", Str(IppTag.Keyword, "toright-tobottom")),
            Make("print-scaling-default", Str(IppTag.Keyword, "auto")),
            Make("print-scaling-supported", new[] { "auto", "auto-fit", "fill", "fit", "none" }.Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("media-default", Str(IppTag.Keyword, printer.EffectiveDefaultMedia)),
            Make("media-ready", Str(IppTag.Keyword, printer.EffectiveDefaultMedia)),
            Make("media-supported", printer.SupportedMedia.Select(m => Str(IppTag.Keyword, m)).ToArray()),
            Make("media-col-default", MediaCol(printer.EffectiveDefaultMedia)),
            Make("media-col-ready", MediaCol(printer.EffectiveDefaultMedia)),
            Make("media-col-database", printer.SupportedMedia.Select(MediaCol).ToArray()),
            Make("media-source-default", Str(IppTag.Keyword, "auto")),
            Make("media-source-supported", Str(IppTag.Keyword, "auto")),
            Make("media-type-default", Str(IppTag.Keyword, "stationery")),
            Make("media-type-supported", Str(IppTag.Keyword, "stationery"), Str(IppTag.Keyword, "photographic")),
            Make("ipp-features-supported", Str(IppTag.Keyword, "none")),
            Make("media-col-supported", new[] { "media-size", "media-size-name", "media-top-margin", "media-bottom-margin", "media-left-margin", "media-right-margin" }.Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("media-size-supported", printer.SupportedMedia.Select(m => MediaCatalog.Find(m)).Where(m => m is not null).Select(m => Collection(
                new IppAttribute("x-dimension", Int(m!.WidthHundredthsMm)), new IppAttribute("y-dimension", Int(m.HeightHundredthsMm)))).ToArray()),
            Make("media-bottom-margin-supported", Int(Margin)),
            Make("media-left-margin-supported", Int(Margin)),
            Make("media-right-margin-supported", Int(Margin)),
            Make("media-top-margin-supported", Int(Margin)),
            Make("printer-resolution-default", Resolution(300, 300)),
            Make("printer-resolution-supported", Resolution(300, 300)),
            Make("pwg-raster-document-resolution-supported", Resolution(300, 300)),
            Make("pwg-raster-document-type-supported", (printer.IsColor ? new[] { "sgray_8", "srgb_8" } : ["sgray_8"]).Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("pwg-raster-document-sheet-back", Str(IppTag.Keyword, "normal")),
            Make("pclm-source-resolution-default", Resolution(300, 300)),
            Make("pclm-source-resolution-supported", Resolution(300, 300)),
            Make("pclm-strip-height-preferred", Int(16)),
            Make("pclm-strip-height-supported", Int(16)),
            Make("pclm-compression-method-preferred", Str(IppTag.Keyword, "flate")),
            Make("pclm-raster-back-side", Str(IppTag.Keyword, "normal")),
            Make("urf-supported", UrfCapabilities(printer).Select(k => Str(IppTag.Keyword, k)).ToArray()),
            Make("multiple-document-handling-supported", Str(IppTag.Keyword, "separate-documents-uncollated-copies"), Str(IppTag.Keyword, "separate-documents-collated-copies")),
            Make("finishings-default", Int(3, IppTag.Enum)),
            Make("finishings-supported", Int(3, IppTag.Enum)),
            Make("output-bin-default", Str(IppTag.Keyword, "face-down")),
            Make("output-bin-supported", Str(IppTag.Keyword, "face-down")),
            Make("pages-per-minute", Int(10)),
            Make("printer-kind", Str(IppTag.Keyword, "document"), Str(IppTag.Keyword, "photo")),
        };
        if (printer.IsColor) list.Add(Make("pages-per-minute-color", Int(5)));
        return list;
    }

    /// <summary>Margins in hundredths of a millimetre. Printly renders inside the driver's printable area.</summary>
    public const int Margin = 635;

    private static IppValue MediaCol(string pwg)
    {
        var size = MediaCatalog.Find(pwg);
        var members = new List<IppAttribute>();
        if (size is not null)
            members.Add(new IppAttribute("media-size", Collection(new IppAttribute("x-dimension", Int(size.WidthHundredthsMm)), new IppAttribute("y-dimension", Int(size.HeightHundredthsMm)))));
        members.Add(new IppAttribute("media-size-name", Str(IppTag.Keyword, pwg)));
        foreach (string side in new[] { "media-bottom-margin", "media-left-margin", "media-right-margin", "media-top-margin" })
            members.Add(new IppAttribute(side, Int(Margin)));
        return Collection(members);
    }

    public static IReadOnlyList<string> UrfCapabilities(SharedPrinter printer)
    {
        var list = new List<string> { "RS300" };
        if (printer.IsColor) list.Add("SRGB24");
        list.AddRange(UrfCapabilitiesBase);
        return list;
    }

    /// <summary>
    /// Maps the platform's status text to IPP reasons. Always reported as warnings with the printer idle, so phones
    /// show the problem but can still send (the job waits in the OS queue until the printer is fixed).
    /// </summary>
    public static IReadOnlyList<string> StateReasons(string status) => status switch
    {
        "Out of paper" => ["media-empty-warning"],
        "Paper jam" => ["media-jam-warning"],
        "Door open" => ["door-open-warning"],
        "Out of ink or toner" => ["marker-supply-empty-warning"],
        "Ink or toner low" => ["marker-supply-low-warning"],
        "Offline" => ["offline-report"],
        _ => ["none"],
    };

    private static string DeviceIdSafe(string value) => new(value.Where(c => c is not (':' or ';')).Take(64).ToArray());
}

internal static class IppMessageExtensions
{
    public static IppMessage With(this IppMessage message, IEnumerable<IppGroup> groups) { message.Groups.AddRange(groups); return message; }
}
