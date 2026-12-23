using AlUmmahNow.ToolsCore.Widgets;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>What a press on a part of a widget does.</summary>
internal enum WidgetAction
{
    None,
    Refresh,
    OpenInAdmin,
    Menu,
    SignIn,
}

/// <summary>A small drawn sign. Shapes, not glyphs: the font has no icons.</summary>
internal enum WidgetSign
{
    None,
    People,
    Eye,
    Coin,
    Up,
    Down,
    Level,
    Check,
    Warning,
    Clock,
    Offline,
    Lock,
    Key,
}

internal enum Tone
{
    Quiet,
    Good,
    Bad,
}

/// <summary>
/// The one number of a widget: its main part large, the rest smaller. <see cref="Cents"/> belong to the number and follow it left
/// to right in both languages; <see cref="After"/> ("K", «ألف», «دولار») follows in the reading direction.
/// </summary>
internal sealed record Headline(string Before, string Number, string Cents, string After);

/// <summary>The second thing a widget says: a short figure with its sign, and a line that explains it.</summary>
internal sealed record Aside(WidgetSign Sign, string Figure, Tone Tone, string Caption);

internal abstract record WidgetChart(string From, string To, string? Top);

/// <summary>A line over the days with the light under it. Today is last and not over: the way to it is dotted.</summary>
internal sealed record LineChart(IReadOnlyList<double> Values, string From, string To, string? Top) : WidgetChart(From, To, Top);

/// <summary>A bar per day. The last seven full days are lit; today, which is not over, is an outline.</summary>
internal sealed record BarChart(IReadOnlyList<double> Values, string From, string To, string? Top) : WidgetChart(From, To, Top);

/// <summary>The month's running total, the way to its forecast, and the budget over them. A large widget has each day's own amount under it.</summary>
internal sealed record MonthChart(IReadOnlyList<(int Day, double Usd)> Running, int Days, double Projected, double? Budget, string? BudgetLabel, bool Over, IReadOnlyList<(int Day, double Usd)> Daily, string DailyLabel, string From, string To)
    : WidgetChart(From, To, null);

/// <summary>How much of the budget is used, with a mark where the month is heading.</summary>
internal sealed record Meter(double Used, double Heading, bool Over, string Caption);

/// <summary>A line of the list in a large widget. <see cref="Share"/> is 0 to 1 of the longest.</summary>
internal sealed record WidgetRow(string Name, string Value, double Share, string? Note = null);

/// <summary>In place of figures: what is the matter, and what to do about it.</summary>
internal sealed record WidgetMessage(WidgetSign Sign, string Title, string Body, string? Button, WidgetAction Action);

/// <summary>
/// One widget's content, worded and formatted, ready to be drawn anywhere: on the desktop, in the app's preview, in a picture.
/// Exactly one of <see cref="Message"/>, <see cref="Loading"/> and <see cref="Headline"/> applies.
/// </summary>
internal sealed record WidgetFace(WidgetKind Kind, WidgetSize Size, bool RightToLeft, string Label, string Context)
{
    /// <summary>QA or Stage; null on production</summary>
    public string? Environment { get; init; }
    public Headline? Headline { get; init; }
    public Aside? Aside { get; init; }
    public WidgetChart? Chart { get; init; }
    public Meter? Meter { get; init; }
    public IReadOnlyList<WidgetRow> Rows { get; init; } = [];
    /// <summary>How sure the figures are (Estimate, Measured, Final)</summary>
    public string? Pill { get; init; }
    /// <summary>The figures are old: since when, and the sign for why</summary>
    public (WidgetSign Sign, string Text)? Stamp { get; init; }
    public WidgetMessage? Message { get; init; }
    public bool Loading { get; init; }
    /// <summary>All of it in words, for screen readers and as the window's name</summary>
    public string Spoken { get; init; } = "";
}
