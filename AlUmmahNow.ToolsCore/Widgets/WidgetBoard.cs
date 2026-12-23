using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlUmmahNow.ToolsCore.Widgets;

public enum WidgetSize
{
    Small,
    Medium,
    Large,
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
    /// <summary>Null until it was first placed: it takes the next free place</summary>
    public WidgetSpot? Spot { get; set; }
}

/// <summary>What the admin chose for the desktop widgets: a small JSON file beside the preferences, per computer.</summary>
public sealed class WidgetBoard
{
    /// <summary>Below this a bright photo behind the panel makes text hard to read (WidgetPaletteTests)</summary>
    public const int LeastOpacity = 75;
    public const int DefaultOpacity = 85;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public List<WidgetEntry> Widgets { get; set; } = [];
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

    /// <summary>Users has nothing more to say in a large widget, so it is not offered one.</summary>
    public static IReadOnlyList<WidgetSize> SizesOf(WidgetKind kind) =>
        kind == WidgetKind.Users ? [WidgetSize.Small, WidgetSize.Medium] : [WidgetSize.Small, WidgetSize.Medium, WidgetSize.Large];

    /// <summary>Reads the file; anything missing, unreadable or unknown falls back to the defaults.</summary>
    public static WidgetBoard Load(string path)
    {
        try
        {
            if (AtomicFile.TryReadBytes(path) is not { } bytes) return new WidgetBoard();
            var board = JsonSerializer.Deserialize<WidgetBoard>(bytes, Json) ?? new WidgetBoard();
            board.Widgets = (board.Widgets ?? []).Where(w => w is not null && Enum.IsDefined(w.Kind)).DistinctBy(w => w.Kind).ToList();
            foreach (var widget in board.Widgets)
            {
                if (!SizesOf(widget.Kind).Contains(widget.Size)) widget.Size = WidgetSize.Medium;
                if (widget.Spot is { } spot && !(double.IsFinite(spot.X) && double.IsFinite(spot.Y))) widget.Spot = null;
            }
            board.Opacity = Math.Clamp(board.Opacity, LeastOpacity, 100);
            return board;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new WidgetBoard();
        }
    }

    public void Save(string path) => AtomicFile.Write(path, JsonSerializer.Serialize(this, Json));
}
