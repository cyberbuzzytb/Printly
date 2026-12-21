using System.Runtime.InteropServices;
using Printly.Service.Native;

namespace Printly.Service;

/// <summary>
/// Follows a job in the Windows print queue until the printer has finished it. Windows accepts a job long before
/// the paper comes out (or while the printer is unplugged), so "handed to Windows" is not "printed".
/// </summary>
internal static class SpoolerWatch
{
    /// <summary>
    /// Returns true when the job printed (or left the queue normally), false when the queue can't be read.
    /// Throws when someone deletes the job from the Windows queue, and deletes it when the token is canceled.
    /// </summary>
    public static bool WaitUntilPrinted(string printerName, uint jobId, Action<string>? status, Action<string> log, CancellationToken token)
    {
        if (!Winspool.OpenPrinter(printerName, out nint handle, 0)) return false;
        try
        {
            string? last = null;
            bool deleting = false;
            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    Winspool.SetJob(handle, jobId, 0, 0, Winspool.JOB_CONTROL_DELETE);
                    token.ThrowIfCancellationRequested();
                }
                var job = Read(handle, jobId);
                if (job is null)
                {
                    // Windows removes a finished job from the queue (unless "keep printed documents" is on).
                    if (deleting) throw new InvalidOperationException("The job was deleted from the Windows print queue.");
                    return true;
                }
                var (flags, pagesPrinted, totalPages, text) = job.Value;
                if ((flags & (Winspool.JOB_STATUS_PRINTED | Winspool.JOB_STATUS_COMPLETE)) != 0 && (flags & Winspool.JOB_STATUS_PRINTING) == 0) return true;
                deleting |= (flags & (Winspool.JOB_STATUS_DELETING | Winspool.JOB_STATUS_DELETED)) != 0;

                string message = Describe(flags, pagesPrinted, totalPages, text, PrinterOffline(handle));
                if (message != last)
                {
                    last = message;
                    status?.Invoke(message);
                    log($"SPOOLER job={jobId} printer={printerName} status=0x{flags:X} {message}");
                }
                token.WaitHandle.WaitOne(1000);
            }
        }
        finally { Winspool.ClosePrinter(handle); }
    }

    internal static string Describe(uint flags, uint pagesPrinted, uint totalPages, string? text, bool printerOffline)
    {
        if ((flags & Winspool.JOB_STATUS_PAPEROUT) != 0) return "The printer is out of paper";
        if ((flags & Winspool.JOB_STATUS_OFFLINE) != 0 || printerOffline) return "Waiting for the printer: it is offline or not connected";
        if ((flags & (Winspool.JOB_STATUS_ERROR | Winspool.JOB_STATUS_USER_INTERVENTION | Winspool.JOB_STATUS_BLOCKED_DEVQ)) != 0)
            return "The printer needs attention" + (string.IsNullOrWhiteSpace(text) ? "" : ": " + text.Trim());
        if ((flags & Winspool.JOB_STATUS_PAUSED) != 0) return "Paused in the Windows print queue";
        if ((flags & Winspool.JOB_STATUS_PRINTING) != 0)
            return totalPages > 0 ? $"Printing page {Math.Min(pagesPrinted + 1, totalPages)} of {totalPages}" : "Printing";
        return "Waiting in the Windows print queue";
    }

    private static unsafe (uint Status, uint PagesPrinted, uint TotalPages, string? Text)? Read(nint handle, uint jobId)
    {
        Winspool.GetJob(handle, jobId, 1, 0, 0, out int needed);
        if (needed <= 0) return null;
        nint buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!Winspool.GetJob(handle, jobId, 1, buffer, needed, out _)) return null;
            var info = (Winspool.JOB_INFO_1*)buffer;
            return (info->Status, info->PagesPrinted, info->TotalPages, info->pStatus == 0 ? null : Marshal.PtrToStringUni(info->pStatus));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static unsafe bool PrinterOffline(nint handle)
    {
        Winspool.GetPrinter(handle, 2, 0, 0, out int needed);
        if (needed <= 0) return false;
        nint buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!Winspool.GetPrinter(handle, 2, buffer, needed, out _)) return false;
            var info = (Winspool.PRINTER_INFO_2*)buffer;
            return (info->Attributes & Winspool.PRINTER_ATTRIBUTE_WORK_OFFLINE) != 0 || (info->Status & Winspool.PRINTER_STATUS_OFFLINE) != 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
