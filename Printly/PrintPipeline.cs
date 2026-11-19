using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using PDFiumCore;

namespace Printly;

internal static class PrintPipeline
{
    private const int RenderDpi = 150;
    private const int MaxPages = 50;
    private const long MaxTotalPixels = 50_000_000;
    private static readonly object PdfLock = new();
    private static bool pdfiumInitialized;

    public static Task SendAsync(string printerName, string jobName, string format, byte[] document, PrintOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { Send(printerName, jobName, format, document, options, token); completion.SetResult(); }
            catch (OperationCanceledException ex) { completion.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Printly XPS print worker" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }

    private static void Send(string printerName, string jobName, string format, byte[] bytes, PrintOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length == 0) throw new InvalidDataException("The print job did not contain document data.");
        if (bytes.Length > 256 * 1024 * 1024) throw new InvalidDataException("The document is larger than Printly's 256 MB job limit.");

        var pageSources = new List<BitmapSource>();
        if (format.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) || StartsWith(bytes, "%PDF-"u8))
        {
            pageSources.AddRange(RenderPdf(bytes, token));
        }
        else if (format.Equals("image/urf", StringComparison.OrdinalIgnoreCase) || bytes.AsSpan().StartsWith("UNIRAST\0"u8))
        {
            pageSources.AddRange(UrfDecoder.Decode(bytes, token));
        }
        else if (format.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) || format.Equals("image/png", StringComparison.OrdinalIgnoreCase) || LooksLikeImage(bytes))
        {
            using var input = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth * (long)frame.PixelHeight > MaxTotalPixels) throw new InvalidDataException("This image is too large to print safely.");
            frame.Freeze(); pageSources.Add(frame);
        }
        else throw new NotSupportedException($"The document format '{format}' is not supported. Printly accepts Apple Raster (URF), PDF, JPEG, and PNG.");

        token.ThrowIfCancellationRequested();
        using var server = new LocalPrintServer();
        var queue = server.GetPrintQueue(printerName);
        queue.Refresh();
        var ticket = queue.DefaultPrintTicket ?? new PrintTicket();
        ticket.CopyCount = Math.Clamp(options.Copies, 1, 99);
        if (options.Sides is not null) ticket.Duplexing = options.Sides switch
        {
            "two-sided-long-edge" => Duplexing.TwoSidedLongEdge,
            "two-sided-short-edge" => Duplexing.TwoSidedShortEdge,
            "one-sided" => Duplexing.OneSided,
            _ => ticket.Duplexing
        };
        if (options.ColorMode is not null) ticket.OutputColor = options.ColorMode switch
        {
            "color" => OutputColor.Color,
            "monochrome" => OutputColor.Monochrome,
            _ => ticket.OutputColor
        };
        if (options.Media is not null) ticket.PageMediaSize = options.Media switch
        {
            "iso_a5_148x210mm" => new PageMediaSize(PageMediaSizeName.ISOA5),
            "na_index-4x6_4x6in" => new PageMediaSize(PageMediaSizeName.NorthAmerica4x6),
            "na_5x7_5x7in" => new PageMediaSize(PageMediaSizeName.NorthAmerica5x7),
            "iso_a4_210x297mm" => new PageMediaSize(PageMediaSizeName.ISOA4),
            "na_letter_8.5x11in" => new PageMediaSize(PageMediaSizeName.NorthAmericaLetter),
            "na_legal_8.5x14in" => new PageMediaSize(PageMediaSizeName.NorthAmericaLegal),
            _ => ticket.PageMediaSize
        };
        if (options.Orientation is 4 or 5) ticket.PageOrientation = PageOrientation.Landscape;
        else if (options.Orientation is 3 or 6) ticket.PageOrientation = PageOrientation.Portrait;
        if (options.Quality is not null) ticket.OutputQuality = options.Quality.Value switch
        {
            3 => OutputQuality.Draft,
            4 => OutputQuality.Normal,
            5 => OutputQuality.High,
            _ => ticket.OutputQuality
        };
        var media = ticket.PageMediaSize;
        double width = media?.Width ?? 816;
        double height = media?.Height ?? 1056;
        if (width < 100 || height < 100) { width = 816; height = 1056; }
        if (options.Orientation is 4 or 5 && width < height) (width, height) = (height, width);
        else if (options.Orientation is 3 or 6 && width > height) (width, height) = (height, width);

        var document = new FixedDocument();
        document.DocumentPaginator.PageSize = new System.Windows.Size(width, height);
        foreach (var source in pageSources)
        {
            token.ThrowIfCancellationRequested();
            var page = new FixedPage { Width = width, Height = height, Background = System.Windows.Media.Brushes.White };
            var image = new System.Windows.Controls.Image { Source = source, Stretch = Stretch.Uniform, Width = width, Height = height, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Center };
            page.Children.Add(image);
            var content = new PageContent { Child = page }; document.Pages.Add(content);
        }

        var writer = PrintQueue.CreateXpsDocumentWriter(queue);
        writer.Write(document, ticket);
        queue.Refresh();
        queue.Commit();
    }

    private static IReadOnlyList<BitmapSource> RenderPdf(byte[] bytes, CancellationToken token)
    {
        lock (PdfLock)
        {
            if (!pdfiumInitialized) { fpdfview.FPDF_InitLibrary(); pdfiumInitialized = true; }
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            FpdfDocumentT? doc = null;
            try
            {
                doc = fpdfview.FPDF_LoadMemDocument(pin.AddrOfPinnedObject(), bytes.Length, null);
                if (doc is null) throw PdfError("PDFium could not open this PDF.");
                int count = fpdfview.FPDF_GetPageCount(doc);
                if (count < 1 || count > MaxPages) throw new InvalidDataException($"This PDF has {count} pages. Printly accepts 1 to {MaxPages} pages per job.");
                var result = new List<BitmapSource>(count);
                long totalPixels = 0;
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var page = fpdfview.FPDF_LoadPage(doc, i);
                    if (page is null) throw PdfError($"PDFium could not open page {i + 1}.");
                    try
                    {
                        int width = Math.Max(1, (int)Math.Ceiling(fpdfview.FPDF_GetPageWidthF(page) / 72f * RenderDpi));
                        int height = Math.Max(1, (int)Math.Ceiling(fpdfview.FPDF_GetPageHeightF(page) / 72f * RenderDpi));
                        totalPixels += (long)width * height;
                        if (totalPixels > MaxTotalPixels) throw new InvalidDataException("This PDF is too large to rasterize safely. Reduce the page count or page size and try again.");
                        var bitmap = fpdfview.FPDFBitmapCreate(width, height, 1);
                        if (bitmap is null) throw PdfError("PDFium could not allocate a page bitmap.");
                        try
                        {
                            fpdfview.FPDFBitmapFillRect(bitmap, 0, 0, width, height, 0xFFFFFFFFUL);
                            fpdfview.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 0);
                            int stride = fpdfview.FPDFBitmapGetStride(bitmap);
                            int actualWidth = fpdfview.FPDFBitmapGetWidth(bitmap), actualHeight = fpdfview.FPDFBitmapGetHeight(bitmap);
                            var pixels = new byte[checked(stride * actualHeight)];
                            Marshal.Copy(fpdfview.FPDFBitmapGetBuffer(bitmap), pixels, 0, pixels.Length);
                            var source = BitmapSource.Create(actualWidth, actualHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                            source.Freeze(); result.Add(source);
                        }
                        finally { fpdfview.FPDFBitmapDestroy(bitmap); }
                    }
                    finally { fpdfview.FPDF_ClosePage(page); }
                }
                return result;
            }
            finally
            {
                if (doc is not null) fpdfview.FPDF_CloseDocument(doc);
                pin.Free();
            }
        }
    }
    private static InvalidDataException PdfError(string message) => new($"{message} (PDFium error {fpdfview.FPDF_GetLastError()}).");
    private static bool StartsWith(byte[] bytes, ReadOnlySpan<byte> signature) => bytes.AsSpan().StartsWith(signature);
    private static bool LooksLikeImage(byte[] bytes) => bytes.Length > 8 && (bytes[0] == 0xFF && bytes[1] == 0xD8 || bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
}
