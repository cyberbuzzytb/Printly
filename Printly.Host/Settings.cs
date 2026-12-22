using System.Text.Json;
using System.Text.Json.Serialization;

namespace Printly.Host;

public sealed class PrinterSettings
{
    public string Name { get; set; } = "";
    public bool Shared { get; set; }
    public string? Media { get; set; }
    public int Copies { get; set; } = 1;
    public string? ColorMode { get; set; }
    public string? Sides { get; set; }
    public int Quality { get; set; } = 4;
    /// <summary>Some drivers report "duplex" for manual flipping, which needs someone at the PC. Lets the user hide it.</summary>
    public bool AllowTwoSided { get; set; } = true;
    /// <summary>Offer two-sided printing done by hand: fronts first, then the owner flips the stack and presses Continue.</summary>
    public bool ManualTwoSided { get; set; }
    public bool BacksReversed { get; set; } = true;
    public bool BacksRotated { get; set; }
    /// <summary>Name shown on phones; null means "Queue @ HOST".</summary>
    public string? DisplayName { get; set; }
    /// <summary>Location shown on phones; null means the operating system's location.</summary>
    public string? Location { get; set; }
    /// <summary>Extra printers on the phone that go to this queue with one thing already chosen.</summary>
    public bool ExtraMonochrome { get; set; }
    public bool ExtraTwoPerSheet { get; set; }
    public bool ExtraFourPerSheet { get; set; }
    /// <summary>Print the last page first, for printers that stack pages face up.</summary>
    public bool ReverseOrder { get; set; }
    /// <summary>Print an ink care page after this many days without printing; 0 is off.</summary>
    public int InkCareDays { get; set; }
    /// <summary>When this printer last printed, or when ink care was turned on.</summary>
    public DateTimeOffset? LastPrinted { get; set; }
}

/// <summary>The built-in "Save as PDF" printer that writes jobs to a folder.</summary>
public sealed class SaveFolderSettings
{
    public bool Enabled { get; set; }
    public string? Folder { get; set; }
    public string? DisplayName { get; set; }
}

public sealed class ServiceSettings
{
    public int Version { get; set; } = 1;
    public bool SharingEnabled { get; set; } = true;
    public List<PrinterSettings> Printers { get; set; } = [];
    public SaveFolderSettings SaveFolder { get; set; } = new();
}

/// <summary>Settings in %ProgramData%\Printly, written atomically so a crash never leaves a half file.</summary>
internal sealed class SettingsStore(string directory)
{
    private readonly object gate = new();
    public string FilePath { get; } = Path.Combine(directory, "settings.json");

    public ServiceSettings Load()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return new ServiceSettings();
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), PrintlyJson.Default.ServiceSettings) ?? new ServiceSettings();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Keep the unreadable file for diagnosis and start from defaults.
                try { File.Copy(FilePath, FilePath + ".corrupt", true); } catch { }
                return new ServiceSettings();
            }
        }
    }

    public void Save(ServiceSettings settings)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, PrintlyJson.Default.ServiceSettings));
            File.Move(temp, FilePath, overwrite: true);
        }
    }
}

// ---- Settings page API shapes ----

public sealed record MediaChoice(string Pwg, string Label);

public sealed record PrinterView(
    string Name, string Driver, string Location, string Status, bool IsColor, bool IsDuplex, bool IsVirtual, bool IsConnection,
    bool Shared, string Media, IReadOnlyList<MediaChoice> MediaChoices, int Copies, string ColorMode, string Sides, int Quality, string Path, bool AllowTwoSided,
    string? DisplayName, string? CustomLocation, string SharedAs,
    bool ManualTwoSided, bool BacksReversed, bool BacksRotated,
    bool DriverFlipGuide = false, string? DriverAdvice = null,
    bool ExtraMonochrome = false, bool ExtraTwoPerSheet = false, bool ExtraFourPerSheet = false, bool ReverseOrder = false, int InkCareDays = 0);

public sealed record FlipView(string Code, int JobId, string Printer, string Name, string Url, DateTimeOffset Expires);

public sealed record FlipRequest(string Code, bool Proceed);

public sealed record SaveFolderView(bool Enabled, string Folder, string DefaultFolder, string? DisplayName, string SharedAs, string Path);

public sealed record JobView(int Id, string Printer, string Name, string User, string State, string Message, DateTimeOffset Time);

public sealed record StateView(
    string Version, bool SharingEnabled, bool Running, string Host, int Port, string? Error, string? Warning,
    IReadOnlyList<PrinterView> Printers, IReadOnlyList<JobView> Jobs, SaveFolderView SaveFolder, IReadOnlyList<FlipView> Flips,
    IReadOnlyList<string>? Handoffs = null);

public sealed record SharingRequest(bool Enabled);

public sealed record PrinterUpdate(string Name, bool? Shared, string? Media, int? Copies, string? ColorMode, string? Sides, int? Quality, bool? AllowTwoSided,
    string? DisplayName = null, string? Location = null,
    bool? ManualTwoSided = null, bool? BacksReversed = null, bool? BacksRotated = null,
    bool? ExtraMonochrome = null, bool? ExtraTwoPerSheet = null, bool? ExtraFourPerSheet = null, bool? ReverseOrder = null, int? InkCareDays = null);

public sealed record SaveFolderUpdate(bool? Enabled, string? Folder, string? DisplayName);

public sealed record AdminEndpoint(int Port, string Token);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ServiceSettings))]
[JsonSerializable(typeof(StateView))]
[JsonSerializable(typeof(SharingRequest))]
[JsonSerializable(typeof(PrinterUpdate))]
[JsonSerializable(typeof(AdminEndpoint))]
[JsonSerializable(typeof(SaveFolderUpdate))]
[JsonSerializable(typeof(FlipRequest))]
[JsonSerializable(typeof(HandoffJob))]
[JsonSerializable(typeof(HandoffResult))]
[JsonSerializable(typeof(HandoffStatus))]
[JsonSerializable(typeof(HandoffClaim))]
[JsonSerializable(typeof(HandoffState))]
public sealed partial class PrintlyJson : JsonSerializerContext;
