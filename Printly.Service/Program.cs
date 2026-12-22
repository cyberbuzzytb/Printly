using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Printly.Host;
using Printly.Service;

// PrintlyService.exe runs as the "Printly" Windows service (started before sign-in), or in a console
// window for troubleshooting: PrintlyService.exe --console
// PrintlyService.exe --print-handoff ID: started by the tray to print one job on the signed-in desktop.
if (args is ["--print-handoff", var handoff]) return await DesktopPrintMode.RunAsync(handoff);

// PrintlyService.exe --scan-helper: started by the tray when a phone wants to scan, because Windows keeps scanners from services.
if (args is ["--scan-helper"])
{
    string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly");
    var log = new Printly.Core.ProtocolLog(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Printly"));
    await ScanHelper.RunAsync(Path.Combine(data, "admin.json"), new WiaScanner(Path.GetTempPath(), log.Write), TimeSpan.FromMinutes(2));
    return 0;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(options => options.ServiceName = "Printly");
builder.Services.AddPrintly(new AppPaths(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly"))
{
    // C:\Users\Public\Documents\Printly: visible to every user, and writable by services.
    DefaultSaveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Printly"),
}, new WindowsPlatform());
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(15);
    // A failure in one background loop is logged by the controller; never take the whole service down silently.
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});
await builder.Build().RunAsync();
return 0;
