using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Printly;

public sealed class PrinterEntry : INotifyPropertyChanged
{
    private bool _shared;
    private int quality = 4;
    public int Quality { get => quality; set { if (quality == value) return; quality = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Quality))); } }
    public IReadOnlyList<QualityChoice> QualityChoices { get; init; } = [new(3, "Draft"), new(4, "Normal"), new(5, "High")];
    private int copies = 1;
    private string colorMode = "monochrome", sides = "one-sided";
    public int Copies { get => copies; set { value = Math.Clamp(value, 1, 20); if (copies == value) return; copies = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Copies))); } }
    public string ColorMode { get => colorMode; set { if (colorMode == value) return; colorMode = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColorMode))); } }
    public string Sides { get => sides; set { if (sides == value) return; sides = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Sides))); } }
    public IReadOnlyList<int> CopyChoices { get; } = Enumerable.Range(1,20).ToArray();
    public IReadOnlyList<SettingChoice> ColorChoices => IsColor ? [new("color", "Color"), new("monochrome", "Black & white")] : [new("monochrome", "Black & white")];
    public IReadOnlyList<SettingChoice> SidesChoices => IsDuplex ? [new("one-sided", "Single-sided"), new("two-sided-long-edge", "Double-sided · long edge"), new("two-sided-short-edge", "Double-sided · short edge")] : [new("one-sided", "Single-sided")];
    public required string Name { get; init; }
    public required string Driver { get; init; }
    public required string State { get; init; }
    private string paper = "NorthAmericaLetter";
    public required string Paper { get => paper; set { if (paper == value) return; paper = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Paper))); } }
    public IReadOnlyList<PaperChoice> PaperChoices { get; init; } = PaperCatalog.All;
    public bool IsColor { get; init; }
    public bool IsDuplex { get; init; }
    public int IppState { get; init; } = 3;
    public IReadOnlyList<string> IppStateReasons { get; init; } = ["none"];
    public bool Shared { get => _shared; set { if (_shared == value) return; _shared = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Shared))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class JobEntry
{
    public string Time { get; init; } = DateTime.Now.ToString("g");
    public string Name { get; init; } = "Print job";
    public string Printer { get; init; } = "";
    public string Result { get; init; } = "Sent to Windows";
}

internal sealed record PrintOptions(int Copies = 1, string? Sides = null, string? ColorMode = null, string? Media = null, int? Orientation = null, int? Quality = null);
internal sealed record JobSnapshot(int Id, string Name, string Printer, string Format, int State, DateTime CreatedAt, PrintOptions Options);

internal sealed class UserSettings
{
    public List<string> SharedPrinters { get; set; } = [];
    public bool AutoStartSharing { get; set; } = true;
    public string Accent { get; set; } = "Violet";
    public Dictionary<string, PrinterPreferences> PrinterPreferences { get; set; } = [];
    public string Theme { get; set; } = "System";
    public bool CloseToTray { get; set; } = true;
    public Dictionary<string, int> DefaultQualities { get; set; } = [];
    public Dictionary<string, string> DefaultPaperSizes { get; set; } = [];
    public string HostLabel { get; set; } = "Printly";
    public bool HasConfiguredPrinters { get; set; }
}

internal static class SettingsStore
{
    private static readonly string PathName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Printly", "settings.json");
    public static UserSettings Load()
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(PathName)) ?? new(); }
        catch { return new(); }
    }
    public static void Save(UserSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        File.WriteAllText(PathName, System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record PaperChoice(string Key, string Label, string Media);
public static class PaperCatalog
{
    public static IReadOnlyList<PaperChoice> All { get; } = [
        new("ISOA4", "A4 · 210 × 297 mm", "iso_a4_210x297mm"),
        new("ISOA5", "A5 · 148 × 210 mm", "iso_a5_148x210mm"),
        new("NorthAmericaLetter", "Letter · 8.5 × 11 in", "na_letter_8.5x11in"),
        new("NorthAmericaLegal", "Legal · 8.5 × 14 in", "na_legal_8.5x14in"),
        new("NorthAmerica4x6", "Photo · 4 × 6 in", "na_index-4x6_4x6in"),
        new("NorthAmerica5x7", "Photo · 5 × 7 in", "na_5x7_5x7in")
    ];
    public static string MediaFor(string key) => All.FirstOrDefault(p => p.Key == key || p.Media == key)?.Media ?? "na_letter_8.5x11in";
}

public sealed record QualityChoice(int Value, string Label);

public sealed record SettingChoice(string Value, string Label);
public sealed record PrinterPreferences(int Copies = 1, string ColorMode = "color", string Sides = "one-sided");
