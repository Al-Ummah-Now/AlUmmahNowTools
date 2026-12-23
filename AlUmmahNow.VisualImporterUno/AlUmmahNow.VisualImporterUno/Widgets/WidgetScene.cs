using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>All that is on the desktop at one moment. The windows are made to match it; it never changes, so any thread may read it.</summary>
internal sealed record WidgetScene(
    IReadOnlyList<ScenePiece> Pieces, WidgetSnapshot Snapshot, ToolsEnvironmentKind Environment, bool Dark, float Opacity,
    bool Hidden, bool Locked, bool ClickThrough, bool OnTop)
{
    public bool PassesClicks => Locked && ClickThrough;
}

internal sealed record ScenePiece(WidgetKind Kind, WidgetSize Size, WidgetSpot? Spot);

/// <summary>What a person does on a widget or in a menu. The desktop reports it; <see cref="WidgetService"/> does it.</summary>
internal interface IWidgetCommands
{
    /// <summary>What the desktop should show now</summary>
    WidgetScene Scene { get; }
    void Do(WidgetKind kind, WidgetAction action);
    void Move(WidgetKind kind, WidgetSpot spot);
    void Resize(WidgetKind kind, WidgetSize size);
    void Remove(WidgetKind kind);
    void Set(WidgetSwitch which, bool on);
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
