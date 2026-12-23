using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>All that is on the desktop at one moment. The windows are made to match it; it never changes, so any thread may read it.</summary>
/// <param name="Pieces">In the order they were added, which is the order they take free places in</param>
internal sealed record WidgetScene(
    IReadOnlyList<ScenePiece> Pieces, WidgetSnapshot Snapshot, ToolsEnvironmentKind Environment, bool Dark, float Opacity,
    bool Hidden, bool Locked, bool ClickThrough, bool OnTop)
{
    public WidgetPace Pace { get; init; } = WidgetBoard.DefaultPace;
    public WidgetPreset Preset { get; init; } = WidgetPreset.Mine;
    /// <summary>There is a My layout, on the desktop or kept</summary>
    public bool HasMine { get; init; }
    /// <summary>The monitors there are now, numbered</summary>
    public IReadOnlyList<ScreenArea> Screens { get; init; } = [];
    /// <summary>The one that was chosen for the widgets (<see cref="WidgetBoard.Screen"/>); null is the main one</summary>
    public string? Screen { get; init; }
    /// <summary>Those no screen has room for now</summary>
    public IReadOnlyCollection<WidgetKind> Waiting { get; init; } = [];
    /// <summary>This computer's own import queue</summary>
    public LocalImports Imports { get; init; } = LocalImports.None;
    /// <summary>A video's picture by its ID, null until it has come</summary>
    public Func<string, SKImage?>? Pictures { get; init; }
    /// <summary>How many pictures have come: a scene with another number is worth drawing again</summary>
    public int PicturesCome { get; init; }

    public bool PassesClicks => Locked && ClickThrough;

    public WidgetFace Face(WidgetKind kind, WidgetSize size, DateTimeOffset now) => WidgetFaces.Of(kind, size, Snapshot, Environment, now, Imports);
}

internal sealed record ScenePiece(WidgetKind Kind, WidgetSize Size, int Days, WidgetSpot? Spot);

/// <summary>Why nobody can see the widgets now: nothing is asked of the server meanwhile.</summary>
[Flags]
internal enum WidgetAway
{
    None = 0,
    Locked = 1,
    Asleep = 2,
    ScreenOff = 4,
    /// <summary>Other windows cover all of them</summary>
    Covered = 8,
}

/// <summary>What a person does on a widget or in a menu. The desktop reports it; <see cref="WidgetService"/> does it.</summary>
internal interface IWidgetCommands
{
    /// <summary>What the desktop should show now</summary>
    WidgetScene Scene { get; }
    /// <param name="page">The admin page, for <see cref="WidgetAction.OpenPage"/></param>
    void Do(WidgetKind kind, WidgetAction action, string? page = null);
    /// <param name="byHand">A person dragged it there; otherwise it was given that place</param>
    void Move(WidgetKind kind, WidgetSpot spot, bool byHand);
    void Choose(WidgetPreset preset);
    /// <summary>The monitors, their resolution or their scaling may be others than before.</summary>
    /// <returns>Whether they are: then there is a new scene for them</returns>
    bool LookAtScreens();
    /// <param name="id">The screen for all of them; null for the main one</param>
    void ChooseScreen(string? id);
    /// <summary>One widget to a screen, beside those that are there</summary>
    void SendTo(WidgetKind kind, string id);
    void Resize(WidgetKind kind, WidgetSize size);
    void SetDays(WidgetKind kind, int days);
    void SetPace(WidgetPace pace);
    void Remove(WidgetKind kind);
    void Set(WidgetSwitch which, bool on);
    /// <returns>All the reasons there are now</returns>
    WidgetAway Away(WidgetAway why, bool away);
    void OpenTools(bool widgetsPage);
    void Refresh();
    void Wake();
    void Quit();
}

internal enum WidgetSwitch
{
    Hidden,
    Locked,
    ClickThrough,
    OnTop,
}
