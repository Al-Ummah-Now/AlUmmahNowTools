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
    /// <summary>The monitor's id; empty is the main one, whichever it is</summary>
    public string Screen { get; set; } = "";
    public bool FromRight { get; set; }
    public bool FromBottom { get; set; }
    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>
    /// How large that monitor's work area was, in effective pixels. While it is not connected this tells how its widgets stood to
    /// each other, so they keep that on the main screen. Null for the main one, and in boards from before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Across { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Down { get; set; }

    public static bool Same(WidgetSpot? a, WidgetSpot? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && (a.Screen, a.FromRight, a.FromBottom, a.X, a.Y) == (b.Screen, b.FromRight, b.FromBottom, b.X, b.Y));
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

    /// <summary>The same widget at the same place</summary>
    internal bool Same(WidgetEntry other) => (Kind, Size, Days) == (other.Kind, other.Size, other.Days) && WidgetSpot.Same(Spot, other.Spot);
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
    /// <summary>What <see cref="Widgets"/> is now. A preset is laid out again for the screen that is there (<see cref="Fit"/>).</summary>
    public WidgetPreset Preset { get; set; } = WidgetPreset.Mine;
    /// <summary>My layout, kept while a preset is on the desktop. Null when there is none, or when it is on the desktop itself.</summary>
    public List<WidgetEntry>? Kept { get; set; }
    /// <summary>The periods that were chosen, by widget: also for those that are not on the desktop now</summary>
    public Dictionary<WidgetKind, int> Periods { get; set; } = [];
    public WidgetPace Pace { get; set; } = DefaultPace;
    /// <summary>
    /// The monitor that was chosen for the widgets; null is the main one, whichever it is. It stays while that monitor is not
    /// connected: they are on the main one until it is back (<see cref="WidgetScreens.Chosen"/>).
    /// </summary>
    public string? Screen { get; set; }
    /// <summary>What it is called, to speak of it while it is not connected</summary>
    public string? ScreenName { get; set; }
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

    // ---- Presets and My layout ----

    [JsonIgnore] public bool HasMine => Preset == WidgetPreset.Mine ? Widgets.Count > 0 : Kept is not null;

    /// <summary>A preset, or My layout again, in place of what is on the desktop. My layout is never lost by it.</summary>
    public void Choose(WidgetPreset preset, ScreenArea screen, bool iconsAtRight = false)
    {
        if (preset == WidgetPreset.Mine)
        {
            if (Preset == WidgetPreset.Mine || Kept is null) return;
            (Widgets, Kept, Preset) = (Kept, null, WidgetPreset.Mine);
            return;
        }
        if (Preset == WidgetPreset.Mine) Kept = Widgets.Count > 0 ? Widgets : null;
        Preset = preset;
        Fit(screen, iconsAtRight);
    }

    /// <summary>The preset laid out for this screen: when it is chosen, at the start, and when the screen changes. My layout keeps its places.</summary>
    /// <returns>Whether anything changed</returns>
    public bool Fit(ScreenArea screen, bool iconsAtRight = false)
    {
        if (Preset == WidgetPreset.Mine) return false;
        var entries = WidgetPresets.On(Preset, screen, iconsAtRight, followsMain: Screen is null);
        foreach (var entry in entries) entry.Days = DaysOf(entry.Kind);
        if (entries.Count == Widgets.Count && entries.Zip(Widgets).All(p => p.First.Same(p.Second))) return false;
        Widgets = entries;
        return true;
    }

    /// <summary>
    /// The person moves, resizes, adds or removes one: from now on this is My layout. What was kept as My layout until then gives way.
    /// </summary>
    public void MakeMine() => (Preset, Kept) = (WidgetPreset.Mine, null);

    // ---- The screen ----

    /// <summary>
    /// The screen for the widgets, by a person: all of them go there at once. A preset stays that preset and is laid out for it;
    /// My layout, on the desktop or kept, keeps its arrangement as far as it fits.
    /// </summary>
    /// <param name="id">Null for the main one, whichever it is</param>
    public void ChooseScreen(string? id, IReadOnlyList<ScreenArea> screens, bool iconsAtRight = false)
    {
        var chosen = WidgetScreens.Find(id, screens);
        if (id is not null && chosen is null) return;
        // As they stand before the choice, which is where new ones would have gone
        var (mine, kept) = (Preset == WidgetPreset.Mine ? Boxes(Widgets, screens, iconsAtRight) : null, Kept is null ? null : Boxes(Kept, screens, iconsAtRight));
        (Screen, ScreenName) = (chosen?.Id, chosen?.Name);
        var to = chosen ?? WidgetPlacer.Main(screens);
        if (mine is not null) Send(Widgets, mine, screens, to, iconsAtRight);
        else Fit(to, iconsAtRight);
        if (kept is not null) Send(Kept!, kept, screens, to, iconsAtRight);
    }

    /// <summary>One widget to a screen, beside those that are there. My layout only: see <see cref="MakeMine"/>.</summary>
    /// <returns>Whether there was room; without it nothing changes</returns>
    public bool SendTo(WidgetKind kind, ScreenArea to, IReadOnlyList<ScreenArea> screens, bool iconsAtRight = false)
    {
        var at = Widgets.FindIndex(w => w.Kind == kind);
        if (at < 0) return false;
        var boxes = Boxes(Widgets, screens, iconsAtRight);
        var others = boxes.Where((_, i) => i != at).OfType<PixelBox>().ToList();
        var follows = Screen is null;
        if (boxes[at] is { } box)
        {
            var (spot, fits) = WidgetScreens.Move([(Widgets[at].Size, box)], screens, to, others, iconsAtRight, follows)[0];
            if (fits) Widgets[at].Spot = spot;
            return fits;
        }
        if (WidgetPlacer.NextFree(Widgets[at].Size, to, others, iconsAtRight) is not { } free) return false;
        Widgets[at].Spot = WidgetPlacer.SpotOf(free, [to], follows);
        return true;
    }

    /// <summary>Where these stand on the screens there are now; null for one without room.</summary>
    public IReadOnlyList<PixelBox?> Boxes(IReadOnlyList<WidgetEntry> widgets, IReadOnlyList<ScreenArea> screens, bool iconsAtRight = false) =>
        WidgetPlacer.Lay(widgets.Select(w => (w.Size, w.Spot, (PixelBox?)null)).ToList(), screens, iconsAtRight, WidgetScreens.Chosen(Screen, screens));

    private void Send(List<WidgetEntry> widgets, IReadOnlyList<PixelBox?> boxes, IReadOnlyList<ScreenArea> screens, ScreenArea to, bool iconsAtRight)
    {
        // One that waits for room, or has had no place yet, takes a free one there
        foreach (var (widget, box) in widgets.Zip(boxes)) if (box is null) widget.Spot = null;
        var placed = widgets.Zip(boxes).Where(p => p.Second is not null).ToList();
        var spots = WidgetScreens.Move(placed.Select(p => (p.First.Size, p.Second!.Value)).ToList(), screens, to, [], iconsAtRight, followsMain: Screen is null);
        foreach (var ((widget, _), (spot, _)) in placed.Zip(spots)) widget.Spot = spot;
    }

    /// <summary>
    /// Boards from before have the display's name in their places. Once its monitor is there they get its lasting id; those on the
    /// main one, when no other was chosen, belong to the main screen, whichever it is.
    /// </summary>
    /// <returns>Whether anything changed</returns>
    public bool Adopt(IReadOnlyList<ScreenArea> screens)
    {
        var changed = false;
        foreach (var widget in Widgets.Concat(Kept ?? []))
        {
            if (widget.Spot is not { Screen.Length: > 0 } spot || screens.Any(s => string.Equals(s.Id, spot.Screen, StringComparison.OrdinalIgnoreCase))) continue;
            if (WidgetScreens.Find(spot.Screen, screens) is not { } screen) continue;
            widget.Spot = WidgetPlacer.On(screen, followsMain: Screen is null, spot.FromRight, spot.FromBottom, spot.X, spot.Y);
            changed = true;
        }
        return changed;
    }

    /// <summary>The period chosen for a widget, null for its usual one. Not a part of a layout: every one shows the same.</summary>
    public int? DaysOf(WidgetKind kind) => Periods.TryGetValue(kind, out var days) ? days : (Find(kind) ?? Kept?.Find(w => w.Kind == kind))?.Days;

    public void SetDays(WidgetKind kind, int days)
    {
        Periods[kind] = days;
        foreach (var entry in Widgets.Concat(Kept ?? []).Where(w => w.Kind == kind)) entry.Days = days;
    }

    /// <summary>The file as it is on disk. A widget or a pace that a later version added must not take the rest of the board with it.</summary>
    private sealed class Stored
    {
        public List<JsonElement>? Widgets { get; set; }
        public JsonElement Preset { get; set; }
        public List<JsonElement>? Kept { get; set; }
        public Dictionary<string, int>? Periods { get; set; }
        public JsonElement Pace { get; set; }
        public JsonElement Screen { get; set; }
        public JsonElement ScreenName { get; set; }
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
            var kept = stored.Kept is { Count: > 0 } ? Entries(stored.Kept) : null;
            // A board from before there were presets is My layout. So is one with a preset this version does not know: the kept one, if there is one
            var preset = Named(stored.Preset, WidgetPreset.Mine);
            var unknown = preset == WidgetPreset.Mine && kept is not null;
            return new WidgetBoard
            {
                Widgets = unknown ? kept! : Entries(stored.Widgets ?? []),
                Preset = preset,
                Kept = unknown ? null : kept,
                Periods = (stored.Periods ?? []).Where(p => Enum.TryParse<WidgetKind>(p.Key, out var kind) && Enum.IsDefined(kind) && WidgetAsk.HasPeriod(kind) && WidgetAsk.Periods.Contains(p.Value))
                    .ToDictionary(p => Enum.Parse<WidgetKind>(p.Key), p => p.Value),
                Pace = Named(stored.Pace, DefaultPace),
                Screen = Text(stored.Screen), ScreenName = Text(stored.ScreenName),
                Hidden = stored.Hidden, Locked = stored.Locked, ClickThrough = stored.ClickThrough, OnTop = stored.OnTop,
                Opacity = Math.Clamp(stored.Opacity, LeastOpacity, 100),
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new WidgetBoard();
        }
    }

    private static T Named<T>(JsonElement saved, T otherwise) where T : struct, Enum =>
        saved.ValueKind == JsonValueKind.String && Enum.TryParse<T>(saved.GetString(), out var value) && Enum.IsDefined(value) ? value : otherwise;

    private static string? Text(JsonElement saved) => saved.ValueKind == JsonValueKind.String && saved.GetString() is { Length: > 0 } text ? text : null;

    private static List<WidgetEntry> Entries(List<JsonElement> saved) => saved.Select(Entry).OfType<WidgetEntry>().DistinctBy(w => w.Kind).ToList();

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
