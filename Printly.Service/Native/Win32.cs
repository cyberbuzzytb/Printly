using System.Runtime.InteropServices;

namespace Printly.Service.Native;

// Win32 declarations used by the service. LibraryImport keeps them Native AOT compatible.
internal static partial class Winspool
{
    public const int PRINTER_ENUM_LOCAL = 0x2, PRINTER_ENUM_CONNECTIONS = 0x4;
    public const int PRINTER_ATTRIBUTE_SHARED = 0x8, PRINTER_ATTRIBUTE_NETWORK = 0x10, PRINTER_ATTRIBUTE_LOCAL = 0x40;
    public const uint PRINTER_STATUS_PAUSED = 0x1, PRINTER_STATUS_ERROR = 0x2, PRINTER_STATUS_PAPER_JAM = 0x8, PRINTER_STATUS_PAPER_OUT = 0x10,
        PRINTER_STATUS_OFFLINE = 0x80, PRINTER_STATUS_DOOR_OPEN = 0x400000, PRINTER_STATUS_TONER_LOW = 0x20000, PRINTER_STATUS_NO_TONER = 0x40000;

    public const ushort DC_PAPERS = 2, DC_PAPERSIZE = 3, DC_DUPLEX = 7, DC_COPIES = 18, DC_COLLATE = 22, DC_COLORDEVICE = 32;
    public const int DM_OUT_BUFFER = 2, DM_IN_BUFFER = 8;

    [StructLayout(LayoutKind.Sequential)]
    public struct PRINTER_INFO_2
    {
        public nint pServerName, pPrinterName, pShareName, pPortName, pDriverName, pComment, pLocation, pDevMode,
            pSepFile, pPrintProcessor, pDatatype, pParameters, pSecurityDescriptor;
        public uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, cJobs, AveragePPM;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [LibraryImport("winspool.drv", EntryPoint = "EnumPrintersW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumPrinters(int flags, string? name, int level, nint buffer, int size, out int needed, out int returned);

    [LibraryImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenPrinter(string name, out nint handle, nint defaults);

    [LibraryImport("winspool.drv", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClosePrinter(nint handle);

    public const uint JOB_STATUS_PAUSED = 0x1, JOB_STATUS_ERROR = 0x2, JOB_STATUS_DELETING = 0x4, JOB_STATUS_SPOOLING = 0x8, JOB_STATUS_PRINTING = 0x10,
        JOB_STATUS_OFFLINE = 0x20, JOB_STATUS_PAPEROUT = 0x40, JOB_STATUS_PRINTED = 0x80, JOB_STATUS_DELETED = 0x100, JOB_STATUS_BLOCKED_DEVQ = 0x200,
        JOB_STATUS_USER_INTERVENTION = 0x400, JOB_STATUS_COMPLETE = 0x1000;
    public const uint PRINTER_ATTRIBUTE_WORK_OFFLINE = 0x400;
    public const int JOB_CONTROL_DELETE = 5, ERROR_INVALID_PARAMETER = 87;

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEMTIME { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOB_INFO_1
    {
        public uint JobId;
        public nint pPrinterName, pMachineName, pUserName, pDocument, pDatatype, pStatus;
        public uint Status, Priority, Position, TotalPages, PagesPrinted;
        public SYSTEMTIME Submitted;
    }

    [LibraryImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetJob(nint printer, uint jobId, int level, nint buffer, int size, out int needed);

    [LibraryImport("winspool.drv", EntryPoint = "SetJobW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetJob(nint printer, uint jobId, int level, nint info, int command);

    [StructLayout(LayoutKind.Sequential)]
    public struct DRIVER_INFO_3
    {
        public uint cVersion;
        public nint pName, pEnvironment, pDriverPath, pDataFile, pConfigFile, pHelpFile, pDependentFiles, pMonitorName, pDefaultDataType;
    }

    [LibraryImport("winspool.drv", EntryPoint = "GetPrinterDriverW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPrinterDriver(nint printer, nint environment, int level, nint buffer, int size, out int needed);

    [LibraryImport("winspool.drv", EntryPoint = "GetPrinterW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPrinter(nint printer, int level, nint buffer, int size, out int needed);

    [LibraryImport("winspool.drv", EntryPoint = "DocumentPropertiesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int DocumentProperties(nint hwnd, nint printer, string deviceName, nint devModeOutput, nint devModeInput, int mode);

    [LibraryImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int DeviceCapabilities(string device, string? port, ushort capability, nint output, nint devMode);
}

internal static partial class Gdi
{
    public const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90, PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111, PHYSICALOFFSETX = 112, PHYSICALOFFSETY = 113;
    public const int HALFTONE = 4, DIB_RGB_COLORS = 0;
    public const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DOCINFOW
    {
        public int cbSize;
        public nint lpszDocName, lpszOutput, lpszDatatype;
        public uint fwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [LibraryImport("gdi32.dll", EntryPoint = "CreateDCW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateDC(string driver, string device, string? output, nint devMode);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true)]
    public static partial int StartDoc(nint hdc, in DOCINFOW info);

    [LibraryImport("gdi32.dll", SetLastError = true)] public static partial int StartPage(nint hdc);
    [LibraryImport("gdi32.dll", SetLastError = true)] public static partial int EndPage(nint hdc);
    [LibraryImport("gdi32.dll", SetLastError = true)] public static partial int EndDoc(nint hdc);
    [LibraryImport("gdi32.dll", SetLastError = true)] public static partial int AbortDoc(nint hdc);
    [LibraryImport("gdi32.dll")] public static partial int GetDeviceCaps(nint hdc, int index);
    [LibraryImport("gdi32.dll")] public static partial int SetStretchBltMode(nint hdc, int mode);
    [LibraryImport("gdi32.dll")] public static partial int SaveDC(nint hdc);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool RestoreDC(nint hdc, int saved);
    [LibraryImport("gdi32.dll")] public static partial int IntersectClipRect(nint hdc, int left, int top, int right, int bottom);
    public const int GM_ADVANCED = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct XFORM { public float eM11, eM12, eM21, eM22, eDx, eDy; }

    [LibraryImport("gdi32.dll")] public static partial int SetGraphicsMode(nint hdc, int mode);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetWorldTransform(nint hdc, in XFORM xform);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    public static partial int StretchDIBits(nint hdc, int xDest, int yDest, int destWidth, int destHeight, int xSrc, int ySrc, int srcWidth, int srcHeight,
        nint bits, nint bitmapInfo, uint usage, uint rop);
}

/// <summary>GDI+ flat API: decodes JPEG/PNG (with EXIF orientation) and draws onto a printer DC.</summary>
internal static partial class GdiPlus
{
    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInput { public uint Version; public nint DebugCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }

    [LibraryImport("gdiplus.dll")] public static partial int GdiplusStartup(out nint token, in StartupInput input, nint output);
    [LibraryImport("gdiplus.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int GdipLoadImageFromFile(string file, out nint image);
    [LibraryImport("gdiplus.dll")] public static partial int GdipDisposeImage(nint image);
    [LibraryImport("gdiplus.dll")] public static partial int GdipGetImageWidth(nint image, out uint width);
    [LibraryImport("gdiplus.dll")] public static partial int GdipGetImageHeight(nint image, out uint height);
    [LibraryImport("gdiplus.dll")] public static partial int GdipGetPropertyItemSize(nint image, int propId, out uint size);
    [LibraryImport("gdiplus.dll")] public static partial int GdipGetPropertyItem(nint image, int propId, uint size, nint buffer);
    [LibraryImport("gdiplus.dll")] public static partial int GdipImageRotateFlip(nint image, int rotateFlipType);
    [LibraryImport("gdiplus.dll")] public static partial int GdipCreateFromHDC(nint hdc, out nint graphics);
    [LibraryImport("gdiplus.dll")] public static partial int GdipDeleteGraphics(nint graphics);
    [LibraryImport("gdiplus.dll")] public static partial int GdipSetPageUnit(nint graphics, int unit);
    [LibraryImport("gdiplus.dll")] public static partial int GdipSetInterpolationMode(nint graphics, int mode);
    [LibraryImport("gdiplus.dll")] public static partial int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int width, int height);
}

/// <summary>The few PDFium entry points Printly needs (pdfium.dll from bblanchon.PDFium.Win32).</summary>
internal static partial class Pdfium
{
    public const int FPDF_ANNOT = 0x01, FPDF_PRINTING = 0x800;

    [LibraryImport("pdfium")] public static partial void FPDF_InitLibrary();
    [LibraryImport("pdfium")] public static partial nint FPDF_LoadMemDocument64(nint data, nuint size, nint password);
    [LibraryImport("pdfium")] public static partial void FPDF_CloseDocument(nint document);
    [LibraryImport("pdfium")] public static partial int FPDF_GetPageCount(nint document);
    [LibraryImport("pdfium")] public static partial nint FPDF_LoadPage(nint document, int index);
    [LibraryImport("pdfium")] public static partial void FPDF_ClosePage(nint page);
    [LibraryImport("pdfium")] public static partial float FPDF_GetPageWidthF(nint page);
    [LibraryImport("pdfium")] public static partial float FPDF_GetPageHeightF(nint page);
    [LibraryImport("pdfium")] public static partial uint FPDF_GetLastError();
    [LibraryImport("pdfium")] public static partial void FPDF_RenderPage(nint hdc, nint page, int x, int y, int width, int height, int rotate, int flags);
}
