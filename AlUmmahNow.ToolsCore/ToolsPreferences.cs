using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlUmmahNow.ToolsCore;

public enum ToolsTheme
{
    Dark,
    Light,
}

/// <summary>
/// What one brand's staff chose for its imports: environment, the speech model, where videos are encoded and whether hardware
/// encodes them. Al Ummah Now's are in <see cref="ToolsPreferences"/>, as before there were brands; another brand has a file of its own.
/// </summary>
public class BrandPreferences
{
    protected static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public ToolsEnvironmentKind Environment { get; set; } = ToolsEnvironmentKind.Production;
    /// <summary>The whisper model for transcription on this computer (TA-13); null: the default</summary>
    public string? SpeechModel { get; set; }
    /// <summary>Videos are encoded on this computer before their upload (TA-12); off: the server encodes them after it</summary>
    public bool EncodeHere { get; set; } = true;
    /// <summary>
    /// Opt-in, experimental: encode on this computer's graphics hardware (VideoToolbox, NVENC, Quick Sync, AMF, VA-API, Media
    /// Foundation) first. Off: libx264, then libopenh264, and no hardware encoder is probed. <c>TOOLS_ENCODER</c> overrides it.
    /// </summary>
    public bool HardwareEncoding { get; set; } = false;
    /// <summary>Opt-in: attach scrubbed item diagnostic logs to failed error reports (stored in R2, 30-day expiry).</summary>
    public bool SendDiagnosticLogs { get; set; } = false;

    /// <summary>Reads the file; anything missing or unreadable falls back to the defaults.</summary>
    public static BrandPreferences LoadBrand(string path) => Read<BrandPreferences>(path);

    protected static T Read<T>(string path) where T : BrandPreferences, new()
    {
        try
        {
            if (!File.Exists(path)) return new T();
            var loaded = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T();
            if (!Enum.IsDefined(loaded.Environment)) loaded.Environment = ToolsEnvironmentKind.Production;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new T();
        }
    }

    public void Save(string path)
    {
        // With every property of what it is, not only this class's
        AtomicFile.Write(path, JsonSerializer.Serialize(this, GetType(), Json));
    }
}

/// <summary>
/// What the app remembers between runs: language (device/en/ar), theme, the open brand, and Al Ummah Now's own choices. A small JSON file
/// next to the app's other data. Theme is Light or Dark, never "System" (wiki Theming, owner
/// 2026-11-13): until the first click nothing is saved and the app follows the device.
/// </summary>
public sealed class ToolsPreferences : BrandPreferences
{
    // Keep the original JSON key, including explicit choices made before device matching.
    [JsonPropertyName("Language")] public string LanguageChoice { get; set; } = AppLanguage.Device;
    [JsonIgnore] public string? PrimaryLanguage { get; set; } = AppLanguage.Primary();
    [JsonIgnore] public string Language
    {
        get => AppLanguage.Resolve(LanguageChoice, PrimaryLanguage);
        set => LanguageChoice = value;
    }

    /// <summary>Null until the viewer picks one: follow the device</summary>
    public ToolsTheme? Theme { get; set; }

    public bool NavigationCollapsed { get; set; }

    /// <summary>The ID of the brand that is open; null: Al Ummah Now, and then the file does not mention it</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Brand { get; set; }

    [JsonIgnore] public bool IsRightToLeft => Language == "ar";

    /// <summary>The theme to show: the saved choice, else the device's</summary>
    public ToolsTheme EffectiveTheme(bool deviceIsDark) => Theme ?? (deviceIsDark ? ToolsTheme.Dark : ToolsTheme.Light);

    public static string DefaultPath =>
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "AlUmmahNow", "Tools", "preferences.json");

    /// <summary>Reads the file; anything missing or unreadable falls back to the defaults.</summary>
    public static ToolsPreferences Load(string path)
    {
        var loaded = Read<ToolsPreferences>(path);
        if (loaded.LanguageChoice is not ("en" or "ar" or AppLanguage.Device)) loaded.LanguageChoice = AppLanguage.Device;
        if (loaded.Theme is { } theme && !Enum.IsDefined(theme)) loaded.Theme = null;
        return loaded;
    }
}
