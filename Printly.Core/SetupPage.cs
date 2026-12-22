using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Printly.Core;

/// <summary>The guide at /setup that walks a phone's owner through their first print, with Mopria as the Android fallback.</summary>
internal static class SetupPage
{
    private static readonly Lazy<string> Template = new(() =>
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("setup.html") ?? throw new InvalidOperationException("setup.html is missing from this build.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    public static byte[] Render(IEnumerable<SharedPrinter> printers, string hostName)
    {
        using var memory = new MemoryStream();
        // The default encoder escapes <, > and &, so names can't break out of the script.
        using (var json = new Utf8JsonWriter(memory))
        {
            json.WriteStartArray();
            foreach (var p in printers) json.WriteStringValue(PrintlyServer.InstanceName(p, hostName));
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetBytes(Template.Value.Replace("/*PRINTERS*/[]", Encoding.UTF8.GetString(memory.ToArray()), StringComparison.Ordinal));
    }
}
