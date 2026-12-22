using System.ComponentModel;
using System.Runtime.InteropServices;
using Printly.Core;
using Printly.Core.Raster;
using Printly.Host;
using Printly.Service.Native;

namespace Printly.Service;

/// <summary>
/// Prints through the Windows GDI print path: PDF pages are drawn as vectors by PDFium, photos by GDI+,
/// and Apple Raster pages with StretchDIBits. The printer driver does the device-specific encoding.
/// Works without a signed-in user, unlike WPF/XPS printing.
/// </summary>
internal sealed class GdiPrintSink(Func<string, PlatformPrinter?> lookup, string spoolDirectory, Action<string> log) : IPrintSink
{
    private const int MaxPdfPages = 500;
    private static readonly object PdfiumLock = new();
    private static bool pdfiumReady;
    private static readonly object GdiPlusLock = new();
    private static bool gdiPlusReady;

    public Task PrintAsync(PrintJobRequest job, CancellationToken token) =>
        Task.Factory.StartNew(() => Print(job, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Print(PrintJobRequest job, CancellationToken token)
    {
        var printer = lookup(job.PrinterName) ?? throw new InvalidOperationException($"The Windows printer '{job.PrinterName}' is no longer installed.");
        IDocument document = job.Format switch
        {
            "application/pdf" => new PdfDocument(job.Document),
            "image/urf" or "image/pwg-raster" => new RasterDocument(job.Document, token),
            "image/jpeg" or "image/png" => new ImageDocument(job.Document, spoolDirectory),
            _ => throw new NotSupportedException($"Document format {job.Format} is not supported."),
        };
        using (document)
        {
            bool landscape = job.Options.Orientation switch
            {
                4 or 5 => true,
                3 or 6 => false,
                _ => document.FirstPageIsLandscape,
            };
            int perSheet = job.Options.PagesPerSheet is 2 or 4 ? job.Options.PagesPerSheet : 1;
            landscape = SheetPlan.SheetIsLandscape(landscape, perSheet);
            string sheetSides = job.Options.SheetSides();
            int copies = Math.Clamp(job.Options.Copies, 1, 99);
            bool byHand = job.Options.Pass != DuplexPass.All;
            int driverMaxCopies = Winspool.DeviceCapabilities(printer.Name, null, Winspool.DC_COPIES, 0, 0);
            // Two-sided by hand interleaves copies itself so each copy starts on a fresh sheet.
            bool driverCopies = !byHand && (copies == 1 || driverMaxCopies >= copies);
            var paperIds = printer.Native as IReadOnlyDictionary<string, short> ?? new Dictionary<string, short>();
            var ticket = byHand ? job.Options with { Sides = "one-sided", Copies = 1 } : job.Options with { Sides = sheetSides };
            nint devMode = DevMode.ForJob(printer.Name, ticket, paperIds, landscape, driverCopies);
            nint hdc = 0;
            nint docName = Marshal.StringToHGlobalUni(job.JobName.Length > 0 ? job.JobName : "Printly job");
            bool started = false;
            try
            {
                hdc = Gdi.CreateDC("WINSPOOL", printer.Name, null, devMode);
                if (hdc == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Windows could not open printer '{printer.Name}'.");
                var info = new Gdi.DOCINFOW { cbSize = Marshal.SizeOf<Gdi.DOCINFOW>(), lpszDocName = docName };
                int spoolerJob = Gdi.StartDoc(hdc, info);
                if (spoolerJob <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows refused to start the print job.");
                started = true;
                var area = PrintableArea.Of(hdc);
                int pagesSent = 0;
                // Page ranges apply to PDFs only: phones send raster and photo jobs already cut down to the chosen pages.
                var ranges = job.Format == "application/pdf" ? job.Options.PageRanges : null;
                var selected = Enumerable.Range(1, document.PageCount).Where(p => PageRange.Includes(ranges, p)).ToList();
                if (selected.Count == 0)
                    throw new InvalidDataException($"The selected pages ({PageRange.Describe(ranges)}) are not in this {document.PageCount}-page document.");
                // From here on the plan counts sheet sides; each side holds one or more pages.
                var sides = SheetPlan.Sides(selected, perSheet);
                var sideNumbers = Enumerable.Range(1, sides.Count).ToList();
                int planCopies = driverCopies ? 1 : copies;
                var plan = job.Options.PrintsLastPageFirst()
                    ? Enumerable.Repeat(SheetPlan.LastFirst(sides.Count, job.Options.Sides != "one-sided"), planCopies).SelectMany(p => p).ToList()
                    : ManualDuplexPlan.Pages(sideNumbers, planCopies, job.Options.Pass, job.Options.BacksReversed);
                if (job.Options.Pass == DuplexPass.Fronts) job.Report.BackSides = ManualDuplexPlan.BackSides(sideNumbers, copies);
                var cells = area.Cells(SheetPlan.Grid(perSheet, area.PaperWidth > area.PaperHeight));
                // Backs are turned 180° when the owner asked for it, or for short-edge binding (the flip is always the same by hand).
                bool rotate = job.Options.Pass == DuplexPass.Backs && (job.Options.BacksRotated ^ (sheetSides == "two-sided-short-edge"));
                foreach (int? side in plan)
                {
                    token.ThrowIfCancellationRequested();
                    if (Gdi.StartPage(hdc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The printer driver refused a new page.");
                    if (side is int number)
                    {
                        int saved = rotate ? Gdi.SaveDC(hdc) : 0;
                        if (rotate) RotateHalfTurn(hdc, area);
                        int[] pages = sides[number - 1];
                        // Small copies always fit their cell; "actual size" and "fill" only make sense for a whole sheet.
                        for (int i = 0; i < pages.Length; i++) document.DrawPage(pages[i] - 1, hdc, cells[i], perSheet == 1 ? job.Options.Scaling : "fit");
                        if (rotate) Gdi.RestoreDC(hdc, saved);
                    }
                    if (Gdi.EndPage(hdc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The printer driver could not finish a page.");
                    pagesSent++;
                }
                if (Gdi.EndDoc(hdc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows could not finish the print job.");
                started = false;
                if (job.Report.WaitUntilPrinted) job.Report.Printed = SpoolerWatch.WaitUntilPrinted(printer.Name, (uint)spoolerJob, job.Report.Status, log, token);
                log($"PRINTED job={job.JobId} printer={printer.Name} pages={pagesSent} copies={copies} driverCopies={driverCopies} format={job.Format} media={job.Options.Media} sides={job.Options.Sides} color={job.Options.ColorMode} pages-selected={PageRange.Describe(ranges)} pass={job.Options.Pass} perSheet={perSheet} lastFirst={job.Options.PrintsLastPageFirst()} rotated={rotate} confirmed={job.Report.Printed}");
            }
            finally
            {
                if (started) Gdi.AbortDoc(hdc);
                if (hdc != 0) Gdi.DeleteDC(hdc);
                if (devMode != 0) Marshal.FreeHGlobal(devMode);
                Marshal.FreeHGlobal(docName);
            }
        }
    }

    /// <summary>Turns everything drawn next by 180° around the centre of the sheet (manual two-sided backs).</summary>
    private static void RotateHalfTurn(nint hdc, PrintableArea area)
    {
        Gdi.SetGraphicsMode(hdc, Gdi.GM_ADVANCED);
        // Device (0,0) is the printable area's corner; the sheet's centre sits at (PaperWidth/2 - OffsetX, PaperHeight/2 - OffsetY).
        var flip = new Gdi.XFORM { eM11 = -1, eM22 = -1, eDx = area.PaperWidth - 2f * area.OffsetX, eDy = area.PaperHeight - 2f * area.OffsetY };
        if (!Gdi.SetWorldTransform(hdc, flip)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The printer driver can't turn pages upside down. Turn off \"Turn back pages upside down\".");
    }

    /// <summary>Device geometry in device pixels; (0,0) is the top-left of the printable area.</summary>
    private readonly record struct PrintableArea(int Width, int Height, int PaperWidth, int PaperHeight, int OffsetX, int OffsetY, int DpiX, int DpiY)
    {
        /// <summary>Where this area starts on the page; not zero for the cells of a sheet that holds several pages.</summary>
        public int Left { get; init; }
        public int Top { get; init; }

        /// <summary>Splits the printable area into equal cells, left to right then top to bottom, with a small gap between them.</summary>
        public PrintableArea[] Cells((int Columns, int Rows) grid)
        {
            if (grid == (1, 1)) return [this];
            int gapX = DpiX / 8, gapY = DpiY / 8;
            int w = Math.Max(1, (Width - gapX * (grid.Columns - 1)) / grid.Columns), h = Math.Max(1, (Height - gapY * (grid.Rows - 1)) / grid.Rows);
            var cells = new PrintableArea[grid.Columns * grid.Rows];
            for (int i = 0; i < cells.Length; i++)
                cells[i] = new PrintableArea(w, h, w, h, 0, 0, DpiX, DpiY) { Left = i % grid.Columns * (w + gapX), Top = i / grid.Columns * (h + gapY) };
            return cells;
        }

        public static PrintableArea Of(nint hdc) => new(
            Gdi.GetDeviceCaps(hdc, Gdi.HORZRES), Gdi.GetDeviceCaps(hdc, Gdi.VERTRES),
            Gdi.GetDeviceCaps(hdc, Gdi.PHYSICALWIDTH), Gdi.GetDeviceCaps(hdc, Gdi.PHYSICALHEIGHT),
            Gdi.GetDeviceCaps(hdc, Gdi.PHYSICALOFFSETX), Gdi.GetDeviceCaps(hdc, Gdi.PHYSICALOFFSETY),
            Math.Max(1, Gdi.GetDeviceCaps(hdc, Gdi.LOGPIXELSX)), Math.Max(1, Gdi.GetDeviceCaps(hdc, Gdi.LOGPIXELSY)));

        /// <summary>
        /// Chooses where content of the given physical size (inches) goes. Content already shaped like the
        /// paper (what iOS sends) is placed at true size on the whole sheet so its built-in margins line up
        /// with the paper; anything else is fitted into, or filled over, the printable area.
        /// </summary>
        public (int X, int Y, int W, int H) Place(double widthInches, double heightInches, string scaling)
        {
            if (widthInches <= 0 || heightInches <= 0) return (Left, Top, Width, Height);
            double paperW = PaperWidth / (double)DpiX, paperH = PaperHeight / (double)DpiY;
            bool samePaper = Math.Abs(widthInches - paperW) / paperW < 0.02 && Math.Abs(heightInches - paperH) / paperH < 0.02;
            if (samePaper && scaling is "auto" or "auto-fit" or "none")
                return (Left - OffsetX, Top - OffsetY, PaperWidth, PaperHeight);
            double contentW = widthInches * DpiX, contentH = heightInches * DpiY;
            double scale = scaling switch
            {
                "none" => 1,
                "fill" => Math.Max(Width / contentW, Height / contentH),
                "auto" or "auto-fit" when contentW <= Width && contentH <= Height => 1,
                _ => Math.Min(Width / contentW, Height / contentH),
            };
            int w = Math.Max(1, (int)Math.Round(contentW * scale)), h = Math.Max(1, (int)Math.Round(contentH * scale));
            return (Left + (Width - w) / 2, Top + (Height - h) / 2, w, h);
        }
    }

    /// <summary>A printable document. DrawPage is called with indices 0..PageCount-1 in order, once per copy.</summary>
    private interface IDocument : IDisposable
    {
        int PageCount { get; }
        bool FirstPageIsLandscape { get; }
        void DrawPage(int index, nint hdc, PrintableArea area, string scaling);
    }

    private sealed class PdfDocument : IDocument
    {
        private readonly GCHandle pin;
        private readonly nint document;
        public int PageCount { get; }
        public bool FirstPageIsLandscape { get; }

        public PdfDocument(byte[] bytes)
        {
            Monitor.Enter(PdfiumLock);
            try
            {
                if (!pdfiumReady) { Pdfium.FPDF_InitLibrary(); pdfiumReady = true; }
                pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                document = Pdfium.FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (nuint)bytes.Length, 0);
                if (document == 0)
                {
                    uint error = Pdfium.FPDF_GetLastError();
                    throw new InvalidDataException(error == 4 ? "This PDF is password-protected. Unlock it before printing." : $"This PDF could not be opened (PDFium error {error}).");
                }
                PageCount = Pdfium.FPDF_GetPageCount(document);
                if (PageCount < 1) throw new InvalidDataException("This PDF has no pages.");
                if (PageCount > MaxPdfPages) throw new InvalidDataException($"This PDF has {PageCount} pages. Printly prints up to {MaxPdfPages} pages per job.");
                var (w, h) = Size(0);
                FirstPageIsLandscape = w > h;
            }
            catch
            {
                Release();
                throw;
            }
        }

        private (float W, float H) Size(int index)
        {
            nint page = Pdfium.FPDF_LoadPage(document, index);
            if (page == 0) throw new InvalidDataException($"Page {index + 1} of this PDF could not be read.");
            try { return (Pdfium.FPDF_GetPageWidthF(page), Pdfium.FPDF_GetPageHeightF(page)); }
            finally { Pdfium.FPDF_ClosePage(page); }
        }

        public void DrawPage(int index, nint hdc, PrintableArea area, string scaling)
        {
            nint page = Pdfium.FPDF_LoadPage(document, index);
            if (page == 0) throw new InvalidDataException($"Page {index + 1} of this PDF could not be read.");
            try
            {
                double w = Pdfium.FPDF_GetPageWidthF(page) / 72.0, h = Pdfium.FPDF_GetPageHeightF(page) / 72.0;
                bool paperLandscape = area.PaperWidth > area.PaperHeight;
                int rotate = (w > h) != paperLandscape && Math.Abs(w - h) > 0.01 ? 1 : 0; // rotate 90° to match the sheet
                if (rotate == 1) (w, h) = (h, w);
                var (x, y, dw, dh) = area.Place(w, h, scaling);
                int saved = Gdi.SaveDC(hdc);
                Gdi.IntersectClipRect(hdc, area.Left, area.Top, area.Left + area.Width, area.Top + area.Height);
                Pdfium.FPDF_RenderPage(hdc, page, x, y, dw, dh, rotate, Pdfium.FPDF_ANNOT | Pdfium.FPDF_PRINTING);
                Gdi.RestoreDC(hdc, saved);
            }
            finally { Pdfium.FPDF_ClosePage(page); }
        }

        private void Release()
        {
            if (document != 0) Pdfium.FPDF_CloseDocument(document);
            if (pin.IsAllocated) pin.Free();
            Monitor.Exit(PdfiumLock);
        }

        public void Dispose() => Release();
    }

    private sealed class RasterDocument : IDocument
    {
        private static readonly RasterLimits Limits = new(MaxPages: 500, MaxPixels: 1_500_000_000);
        private readonly byte[] bytes;
        private readonly CancellationToken token;
        private readonly List<int> offsets = [];
        public int PageCount => offsets.Count;
        public bool FirstPageIsLandscape { get; }

        public RasterDocument(byte[] bytes, CancellationToken token)
        {
            this.bytes = bytes; this.token = token;
            // Validate the whole stream before any paper is used, holding only one page in memory at a time.
            foreach (var page in RasterDecoder.Decode(bytes, Limits, token))
            {
                if (offsets.Count == 0) FirstPageIsLandscape = page.Width > page.Height;
                offsets.Add(page.Offset);
            }
        }

        public unsafe void DrawPage(int index, nint hdc, PrintableArea area, string scaling)
        {
            var page = RasterDecoder.DecodeAt(bytes, offsets[index], Limits, token); // any order: copies, backs, last page first
            bool gray = page.Format == RasterFormat.Gray8;
            int bytesPerPixel = gray ? 1 : 3;
            int stride = (page.Width * bytesPerPixel + 3) & ~3;
            byte[] dib = new byte[checked(stride * page.Height)];
            for (int y = 0; y < page.Height; y++)
            {
                int src = y * page.Stride, dst = y * stride;
                if (gray) Buffer.BlockCopy(page.Pixels, src, dib, dst, page.Width);
                else for (int x = 0; x < page.Width; x++, src += 3, dst += 3) { dib[dst] = page.Pixels[src + 2]; dib[dst + 1] = page.Pixels[src + 1]; dib[dst + 2] = page.Pixels[src]; }
            }

            int headerSize = sizeof(Gdi.BITMAPINFOHEADER);
            byte[] info = new byte[headerSize + (gray ? 256 * 4 : 0)];
            var header = new Gdi.BITMAPINFOHEADER
            {
                biSize = (uint)headerSize, biWidth = page.Width, biHeight = -page.Height, biPlanes = 1,
                biBitCount = (ushort)(gray ? 8 : 24), biClrUsed = gray ? 256u : 0u,
                biXPelsPerMeter = (int)(page.Dpi / 0.0254), biYPelsPerMeter = (int)(page.Dpi / 0.0254),
            };
            MemoryMarshal.Write(info, in header);
            if (gray) for (int i = 0; i < 256; i++) { info[headerSize + i * 4] = (byte)i; info[headerSize + i * 4 + 1] = (byte)i; info[headerSize + i * 4 + 2] = (byte)i; }

            var (x0, y0, w, h) = area.Place(page.Width / (double)page.Dpi, page.Height / (double)page.Dpi, scaling);
            Gdi.SetStretchBltMode(hdc, Gdi.HALFTONE);
            fixed (byte* bits = dib)
            fixed (byte* bitmapInfo = info)
            {
                if (Gdi.StretchDIBits(hdc, x0, y0, w, h, 0, 0, page.Width, page.Height, (nint)bits, (nint)bitmapInfo, Gdi.DIB_RGB_COLORS, Gdi.SRCCOPY) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "The printer driver could not draw the page image.");
            }
        }

        public void Dispose() { }
    }

    private sealed class ImageDocument : IDocument
    {
        private readonly string path;
        private readonly nint image;
        private readonly uint width, height;
        public int PageCount => 1;
        public bool FirstPageIsLandscape => width > height;

        public ImageDocument(byte[] bytes, string spoolDirectory)
        {
            EnsureGdiPlus();
            Directory.CreateDirectory(spoolDirectory);
            path = Path.Combine(spoolDirectory, Guid.NewGuid().ToString("N") + ".img");
            File.WriteAllBytes(path, bytes);
            try
            {
                if (GdiPlus.GdipLoadImageFromFile(path, out image) != 0 || image == 0) throw new InvalidDataException("This image could not be decoded.");
                ApplyExifOrientation();
                GdiPlus.GdipGetImageWidth(image, out width);
                GdiPlus.GdipGetImageHeight(image, out height);
                if (width == 0 || height == 0 || (long)width * height > 200_000_000) throw new InvalidDataException("This image is too large to print safely.");
            }
            catch { Dispose(); throw; }
        }

        private void ApplyExifOrientation()
        {
            const int PropertyTagOrientation = 0x0112;
            if (GdiPlus.GdipGetPropertyItemSize(image, PropertyTagOrientation, out uint size) != 0 || size < 16 || size > 1024) return;
            nint buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GdiPlus.GdipGetPropertyItem(image, PropertyTagOrientation, size, buffer) != 0) return;
                // PropertyItem { int id; uint length; ushort type; void* value; }
                nint value = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 16 : 12);
                int orientation = Marshal.ReadInt16(value);
                int rotateFlip = orientation switch { 2 => 4, 3 => 2, 4 => 6, 5 => 5, 6 => 1, 7 => 7, 8 => 3, _ => 0 };
                if (rotateFlip != 0) GdiPlus.GdipImageRotateFlip(image, rotateFlip);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public void DrawPage(int index, nint hdc, PrintableArea area, string scaling)
        {
            // Photos default to fitting the printable area at 300 dpi-equivalent size or larger.
            double inchesW = width / 300.0, inchesH = height / 300.0;
            var (x, y, w, h) = area.Place(inchesW, inchesH, scaling == "auto" ? "fit" : scaling);
            if (GdiPlus.GdipCreateFromHDC(hdc, out nint graphics) != 0) throw new InvalidOperationException("GDI+ could not draw on this printer.");
            try
            {
                GdiPlus.GdipSetPageUnit(graphics, 2); // UnitPixel = device pixels
                GdiPlus.GdipSetInterpolationMode(graphics, 7); // HighQualityBicubic
                if (GdiPlus.GdipDrawImageRectI(graphics, image, x, y, w, h) != 0) throw new InvalidOperationException("GDI+ could not draw the image.");
            }
            finally { GdiPlus.GdipDeleteGraphics(graphics); }
        }

        public void Dispose()
        {
            if (image != 0) GdiPlus.GdipDisposeImage(image);
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static void EnsureGdiPlus()
        {
            lock (GdiPlusLock)
            {
                if (gdiPlusReady) return;
                var input = new GdiPlus.StartupInput { Version = 1 };
                if (GdiPlus.GdiplusStartup(out _, input, 0) != 0) throw new InvalidOperationException("GDI+ is unavailable.");
                gdiPlusReady = true;
            }
        }
    }
}
