using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Printly.Service;

// PrintlyService.exe runs as the "Printly" Windows service (started before sign-in), or in a console
// window for troubleshooting: PrintlyService.exe --console
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(options => options.ServiceName = "Printly");
builder.Services.AddSingleton(AppPaths.Default);
builder.Services.AddSingleton<PrintlyController>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PrintlyController>());
builder.Services.AddHostedService<AdminServer>();
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(15);
    // A failure in one background loop is logged by the controller; never take the whole service down silently.
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});
await builder.Build().RunAsync();

namespace Printly.Service
{
    public sealed record AppPaths(string Data)
    {
        public static AppPaths Default { get; } = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Printly"));
        public string AdminFile => Path.Combine(Data, "admin.json");
    }
}
