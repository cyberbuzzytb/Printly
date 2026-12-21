using Printly.Core;

// Usage: Printly.TestHost [port] [output-folder] [--no-bonjour]
int port = args.Length > 0 && int.TryParse(args[0], out int p) ? p : 8631;
string output = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : Path.Combine(Path.GetTempPath(), "printly-testhost");
bool bonjour = !args.Contains("--no-bonjour");
Directory.CreateDirectory(output);

IReadOnlyList<SharedPrinter> printers =
[
    new SharedPrinter { Name = "Test Color Duplex", MakeAndModel = "Simulated color duplex printer", IsColor = true, IsDuplex = true, DefaultMedia = "iso_a4_210x297mm" },
    new SharedPrinter { Name = "Test Mono", MakeAndModel = "Simulated monochrome printer", IsColor = false, IsDuplex = false, DefaultColorMode = "monochrome" },
];

var sink = new FolderSink(output);
await using var server = new PrintlyServer(() => printers, sink, Environment.GetEnvironmentVariable("PRINTLY_HOST") ?? "localhost", Console.WriteLine) { AdvertiseBonjour = bonjour };
server.Printer.Jobs.Changed += e => Console.WriteLine($"JOB {e.Job.Id} {e.Job.PrinterName}: {e.Summary}");
server.Start([port]);
Console.WriteLine($"READY port={server.Port}");
var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
await done.Task;

sealed class FolderSink(string folder) : IPrintSink
{
    public async Task PrintAsync(PrintJobRequest job, CancellationToken token)
    {
        string extension = job.Format switch { "application/pdf" => "pdf", "image/urf" => "urf", "image/pwg-raster" => "pwg", "image/jpeg" => "jpg", "image/png" => "png", _ => "bin" };
        if (Printly.Core.Raster.RasterDecoder.IsRasterFormat(job.Format))
        {
            int pages = Printly.Core.Raster.RasterDecoder.Decode(job.Document, new(), token).Count();
            Console.WriteLine($"Raster job {job.JobId}: {pages} page(s) decoded");
        }
        await File.WriteAllBytesAsync(Path.Combine(folder, $"job-{job.JobId}.{extension}"), job.Document, token);
        await File.WriteAllTextAsync(Path.Combine(folder, $"job-{job.JobId}.txt"), job.ToString().Replace(", Document = System.Byte[]", ""), token);
    }
}
