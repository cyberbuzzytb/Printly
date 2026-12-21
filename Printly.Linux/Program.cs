using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Printly.Host;
using Printly.Linux;

// printly            run the service (under systemd, or in a terminal for troubleshooting)
// printly settings   print the one-time link to the settings page (run with sudo when installed as a service)
string data = DataDirectory();
if (args.Length > 0 && args[0] is "settings" or "--settings")
{
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data, "admin.json")));
        int port = doc.RootElement.GetProperty("port").GetInt32();
        string token = doc.RootElement.GetProperty("token").GetString() ?? "";
        Console.WriteLine($"Open this link on this computer (it only works from here):");
        Console.WriteLine($"  http://127.0.0.1:{port}/#token={token}");
        Console.WriteLine();
        Console.WriteLine($"From another computer, tunnel it first:  ssh -L {port}:127.0.0.1:{port} {Environment.UserName}@{Environment.MachineName}.local");
        return 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
    {
        Console.Error.WriteLine($"Could not read {Path.Combine(data, "admin.json")}: {ex.Message}");
        Console.Error.WriteLine("Is the service running (systemctl status printly)? Try: sudo printly settings");
        return 1;
    }
}
if (args.Length > 0 && args[0] is "--version" or "version") { Console.WriteLine("Printly " + typeof(CupsPlatform).Assembly.GetName().Version?.ToString(3)); return 0; }

Directory.CreateDirectory(data);
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddSystemd();
builder.Services.AddPrintly(new AppPaths(data), new CupsPlatform());
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(15);
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});
await builder.Build().RunAsync();
return 0;

// systemd sets STATE_DIRECTORY for StateDirectory=printly; otherwise use /var/lib/printly when writable,
// falling back to the user's state folder for a manual run.
static string DataDirectory()
{
    string? state = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
    if (!string.IsNullOrEmpty(state)) return state.Split(':')[0];
    string system = "/var/lib/printly";
    if (Directory.Exists(system) || Environment.UserName == "root") return system;
    string home = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
    return Path.Combine(home, "printly");
}
