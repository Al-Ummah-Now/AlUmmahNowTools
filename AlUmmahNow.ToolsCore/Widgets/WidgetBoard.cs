using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlUmmahNow.ToolsCore.Widgets;

public enum WidgetSize
{
    Small,
    Medium,
    Large,
}

/// <summary>How often the widgets are brought up to date. The names are in saved boards.</summary>
public enum WidgetPace
{
    /// <summary>About once a minute, for what changes that fast; the rest at the pace the server collects it</summary>
    NearRealTime,
    FiveMinutes,
    FifteenMinutes,
    ThirtyMinutes,
    Hour,
    /// <summary>Only when asked. The first figures still come by themselves.</summary>
    Manual,
}

/// <summary>
/// Where a widget is: the distance of its nearest corner from that corner of the screen's work area, in effective pixels, so
/// one placed at the right edge stays there when the resolution or the scaling changes.
/// </summary>
public sealed class WidgetSpot
{
    public string Screen { get; set; } = "";
    public bool FromRight { get; set; }
    public bool FromBottom { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class WidgetEntry
{
    public WidgetKind Kind { get; set; }
    public WidgetSize Size { get; set; } = WidgetSize.Medium;
    /// <summary>The period its figures are for, one of <see cref="WidgetAsk.Periods"/>; null is the kind's usual one</summary>
    public int? Days { get; set; }
    /// <summary>Null until it was first placed: it takes the next free place</summary>
    public WidgetSpot? Spot { get; set; }

    [JsonIgnore] public WidgetAsk Ask => new(Kind, Days ?? WidgetAsk.UsualDays(Kind));

    public WidgetEntry Copy() => new() { Kind = Kind, Size = Size, Days = Days, Spot = Spot };
}

/// <summary>What the admin chose for the desktop widgets: a small JSON file beside the preferences, per computer.</summary>
public sealed class WidgetBoard
{
    /// <summary>Below this a bright photo behind the panel makes text hard to read (WidgetPaletteTests)</summary>
    public const int LeastOpacity = 75;
    public const int DefaultOpacity = 85;
    public const WidgetPace DefaultPace = WidgetPace.FifteenMinutes;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>In the order they were added, which is the order they take free places in</summary>
    public List<WidgetEntry> Widgets { get; set; } = [];
    public WidgetPace Pace { get; set; } = DefaultPace;
    /// <summary>Put away for now, from the tray: they stay chosen</summary>
    public bool Hidden { get; set; }
    /// <summary>They cannot be dragged</summary>
    public bool Locked { get; set; }
    /// <summary>While locked, clicks go to the desktop behind them; the tray icon and the app still reach them</summary>
    public bool ClickThrough { get; set; }
    /// <summary>In front of the other windows instead of on the desktop</summary>
    public bool OnTop { get; set; }
    /// <summary>How solid the panels are, in percent. Text and charts are always solid.</summary>
    public int Opacity { get; set; } = DefaultOpacity;

    [JsonIgnore] public bool PassesClicks => Locked && ClickThrough;

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ToolsPreferences.DefaultPath)!, "widgets.json");

    public WidgetEntry? Find(WidgetKind kind) => Widgets.Find(w => w.Kind == kind);

    /// <summary>The file as it is on disk. A widget or a pace that a later version added must not take the rest of the board with it.</summary>
    private sealed class Stored
    {
        public List<JsonElement>? Widgets { get; set; }
        public JsonElement Pace { get; set; }
        public bool Hidden { get; set; }
        public bool Locked { get; set; }
        public bool ClickThrough { get; set; }
        public bool OnTop { get; set; }
        public int Opacity { get; set; } = DefaultOpacity;
    }

    /// <summary>Reads the file; anything missing, unreadable or unknown falls back to the defaults.</summary>
    public static WidgetBoard Load(string path)
    {
        try
        {
            if (AtomicFile.TryReadBytes(path) is not { } bytes || JsonSerializer.Deserialize<Stored>(bytes, Json) is not { } stored) return new WidgetBoard();
            return new WidgetBoard
            {
                Widgets = (stored.Widgets ?? []).Select(Entry).OfType<WidgetEntry>().DistinctBy(w => w.Kind).ToList(),
                Pace = stored.Pace.ValueKind == JsonValueKind.String && Enum.TryParse<WidgetPace>(stored.Pace.GetString(), out var pace) && Enum.IsDefined(pace) ? pace : DefaultPace,
                Hidden = stored.Hidden, Locked = stored.Locked, ClickThrough = stored.ClickThrough, OnTop = stored.OnTop,
                Opacity = Math.Clamp(stored.Opacity, LeastOpacity, 100),
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new WidgetBoard();
        }
    }

    private static WidgetEntry? Entry(JsonElement saved)
    {
        try
        {
            if (saved.Deserialize<WidgetEntry>(Json) is not { } entry || !Enum.IsDefined(entry.Kind)) return null;
            if (!Enum.IsDefined(entry.Size)) entry.Size = WidgetSize.Medium;
            if (entry.Days is { } days && !(WidgetAsk.HasPeriod(entry.Kind) && WidgetAsk.Periods.Contains(days))) entry.Days = null;
            if (entry.Spot is { } spot && !(double.IsFinite(spot.X) && double.IsFinite(spot.Y))) entry.Spot = null;
            return entry;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Save(string path) => AtomicFile.Write(path, JsonSerializer.Serialize(this, Json));
}
