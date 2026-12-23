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
    /// <summary>The admin page of one line</summary>
    OpenPage,
}

/// <summary>A small drawn sign. Shapes, not glyphs: the font has no icons.</summary>
internal enum WidgetSign
{
    None,
    People,
    Eye,
    Coin,
    Bell,
    Pulse,
    Broadcast,
    Play,
    Ranking,
    Film,
    Gear,
    Cloud,
    Mail,
    Up,
    Down,
    Level,
    Check,
    Warning,
    Cross,
    Dot,
    Clock,
    Offline,
    Lock,
    Key,
}

internal enum Tone
{
    Quiet,
    Good,
    /// <summary>Worth a look, not wrong yet</summary>
    Warn,
    Bad,
}

/// <summary>
/// The one number of a widget: its main part large, the rest smaller. <see cref="Cents"/> belong to the number and follow it left
/// to right in both languages; <see cref="After"/> ("K", «ألف», «دولار») follows in the reading direction.
/// </summary>
internal sealed record Headline(string Before, string Number, string Cents, string After)
{
    /// <summary>A state in words ("All working") and not a number: drawn smaller</summary>
    public bool Words { get; init; }

    public override string ToString() => Before + Number + Cents + After;
}

/// <summary>The second thing a widget says: a short figure with its sign, and a line that explains it.</summary>
internal sealed record Aside(WidgetSign Sign, string Figure, Tone Tone, string Caption)
{
    /// <summary>The figure is an amount and keeps the main text's colour; only its sign has the tone's</summary>
    public bool Plain { get; init; }
}

/// <summary>What the pointer brings up over a point or a line: exact figures, by name.</summary>
internal sealed record WidgetTip(string Title, IReadOnlyList<(string Name, string Value)> Lines);

/// <summary>A drawing over time. <see cref="Tips"/> has one entry per point, or none.</summary>
internal abstract record WidgetChart(string From, string To, string? Top)
{
    public IReadOnlyList<WidgetTip> Tips { get; init; } = [];
    /// <summary>A few words under its middle, when it does not say itself what it is</summary>
    public string? Label { get; init; }
    /// <summary>The last day's figure at the end of the scale's line: under a second chart it would read as that one's</summary>
    public string? Latest { get; init; }
}

/// <summary>A line over the days with the light under it. Today is last and not over: the way to it is dotted.</summary>
internal sealed record LineChart(IReadOnlyList<double> Values, string From, string To, string? Top) : WidgetChart(From, To, Top);

/// <summary>A bar per day. The last seven full days are lit; today, which is not over, is an outline.</summary>
internal sealed record BarChart(IReadOnlyList<double> Values, string From, string To, string? Top) : WidgetChart(From, To, Top)
{
    /// <summary>Quiet bars of one colour: a second chart under the first</summary>
    public bool Quiet { get; init; }
    public Tone Tone { get; init; }
}

/// <summary>Two amounts per bar, one on the other. <see cref="Bad"/>: the upper one is what went wrong.</summary>
internal sealed record StackChart(IReadOnlyList<double> Lower, IReadOnlyList<double> Upper, bool Bad, string From, string To, string? Top) : WidgetChart(From, To, Top)
{
    /// <summary>What the two colours are</summary>
    public (string Lower, string Upper)? Legend { get; init; }
}

/// <summary>One upright mark per day, coloured by how well it went; null where nothing was measured.</summary>
internal sealed record StripChart(IReadOnlyList<Tone?> Days, string From, string To) : WidgetChart(From, To, null);

/// <summary>The month's running total, the way to its forecast, and the budget over them. A large widget has each day's own amount under it.</summary>
internal sealed record MonthChart(IReadOnlyList<(int Day, double Usd)> Running, int Days, double Projected, double? Budget, string? BudgetLabel, bool Over, string From, string To)
    : WidgetChart(From, To, null)
{
    /// <summary>The amounts of the same days, for the small bars under a large one</summary>
    public IReadOnlyList<(int Day, double Usd)> Daily { get; init; } = [];
}

/// <summary>How much of the budget is used, with a mark where the month is heading.</summary>
internal sealed record Meter(double Used, double Heading, bool Over, string Caption);

/// <summary>One of the short figures in a row across a large widget.</summary>
internal sealed record WidgetStat(string Label, string Value, WidgetSign Sign = WidgetSign.None, Tone Tone = Tone.Quiet, string? Change = null);

/// <summary>A line of a list. <see cref="Share"/> is 0 to 1 of the longest; null draws no bar.</summary>
internal sealed record WidgetRow(string Name, string Value, double? Share = null, string? Note = null)
{
    public WidgetSign Sign { get; init; }
    public Tone Tone { get; init; }
    /// <summary>A quieter line under the name</summary>
    public string? Under { get; init; }
    /// <summary>The ID of a public video whose picture stands before the name</summary>
    public string? Picture { get; init; }
    /// <summary>The admin page a press opens</summary>
    public string? Page { get; init; }
    public WidgetTip? Tip { get; init; }
    /// <summary>The value is a change and carries the tone's colour</summary>
    public bool ValueToned { get; init; }
}

internal sealed record WidgetList(string? Title, IReadOnlyList<WidgetRow> Rows);

/// <summary>In place of figures: what is the matter, and what to do about it.</summary>
internal sealed record WidgetMessage(WidgetSign Sign, string Title, string Body, string? Button, WidgetAction Action);

/// <summary>
/// One widget's content, worded and formatted, ready to be drawn anywhere: on the desktop, in the app's preview, in a picture.
/// Either <see cref="Message"/>, <see cref="Loading"/>, or figures: a headline, lists, or both. <see cref="FaceLayout"/> places it.
/// </summary>
internal sealed record WidgetFace(WidgetKind Kind, WidgetSize Size, bool RightToLeft, string Label, string Context)
{
    /// <summary>QA or Stage; null on production</summary>
    public string? Environment { get; init; }
    public Headline? Headline { get; init; }
    /// <summary>The exact figure behind a compact headline</summary>
    public WidgetTip? HeadlineTip { get; init; }
    public Aside? Aside { get; init; }
    public WidgetChart? Chart { get; init; }
    /// <summary>A second, smaller chart under the first</summary>
    public WidgetChart? Under { get; init; }
    public Meter? Meter { get; init; }
    public IReadOnlyList<WidgetStat> Stats { get; init; } = [];
    public IReadOnlyList<WidgetList> Lists { get; init; } = [];
    /// <summary>Two lists side by side; otherwise one under the other</summary>
    public bool SideBySide { get; init; }
    /// <summary>The first of two lists' part of the width</summary>
    public float Split { get; init; } = 0.5f;
    /// <summary>How sure the figures are (Estimate, Measured, Final)</summary>
    public string? Pill { get; init; }
    /// <summary>The figures are old: since when, and the sign for why</summary>
    public (WidgetSign Sign, string Text)? Stamp { get; init; }
    public WidgetMessage? Message { get; init; }
    public bool Loading { get; init; }
    /// <summary>All of it in words, for screen readers and as the window's name</summary>
    public string Spoken { get; init; } = "";

    public bool HasFigures => Message is null && !Loading;
    public IEnumerable<WidgetRow> Rows => Lists.SelectMany(l => l.Rows);
}
