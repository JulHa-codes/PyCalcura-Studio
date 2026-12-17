using System.Text.Json;
using System.Text.Json.Serialization;

namespace PyCalcuraStudio;

/// Preferences kept between runs in %LOCALAPPDATA%\PyCalcura Studio\settings.json
/// (last active folder, console history, window placement). Smoke and benchmark runs never write it.
public sealed class Settings
{
    public static Settings Shared { get; } = Load();

    [JsonIgnore] public bool ReadOnly { get; set; }

    public string? LastFolder { get; set; }
    public List<string> CommandHistory { get; set; } = [];
    public WindowPlacement? MainWindow { get; set; }
    /// Null until the user answered the question before the first automatic update check.
    public bool? AutomaticUpdateChecks { get; set; }
    public DateTime? LastUpdateCheck { get; set; }
    /// Last format chosen in the model editor's Export Code dialog (0 C, 1 Python, 2 FMU).
    public int ModelExportTarget { get; set; }

    public sealed class WindowPlacement
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
    }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PyCalcura Studio");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    private static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsContext.Default.Settings) ?? new Settings();
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return new Settings();
    }

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Folder);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, SettingsContext.Default.Settings));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// The remembered folder if it still exists.
    public string? RestoreFolder() =>
        LastFolder is { Length: > 0 } folder && Directory.Exists(folder) ? folder : null;

    public void Remember(string folder)
    {
        if (LastFolder == folder) return;
        LastFolder = folder;
        Save();
    }
}

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class SettingsContext : JsonSerializerContext;
