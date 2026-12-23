using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>A part of a widget the pointer can be over.</summary>
internal enum FacePart
{
    None,
    Headline,
    Chart,
    Row,
}

/// <summary>What the pointer is over: the part, and which point or line of it.</summary>
internal readonly record struct WidgetHover(FacePart Part, int Index)
{
    public static readonly WidgetHover None = new(FacePart.None, 0);
}

/// <summary>
/// Where everything on a widget goes, in effective pixels from the panel's corner, as if it read left to right; the painter and
/// the pointer mirror it for Arabic. Lists and figures take what they need from the foot up, and the chart has the rest, so
/// nothing can meet. The painter, the pointer and the tests all read this one place.
/// </summary>
internal sealed class FaceLayout
{
    public const float HeaderMiddle = 27, RowText = 14, TitleText = 12.5f;
    public const float AxisHeight = 24, StatsHeight = 38, ListTitle = 20;

    public readonly record struct RowPlace(int Index, WidgetRow Row, SKRect Area);

    public float Width { get; }
    public float Height { get; }
    public float Pad { get; }
    public float HeadlineSize { get; }
    public float HeadlineBaseline { get; }
    public SKRect HeadlineArea { get; }
    public SKRect? Chart { get; }
    /// <summary>The scale figure over the chart and the days under it are drawn</summary>
    public bool ChartLabels { get; }
    public SKRect? Under { get; }
    public SKRect? Stats { get; }
    public SKRect? Meter { get; }
    /// <summary>A quiet line over the lists</summary>
    public float? Rule { get; }
    public IReadOnlyList<RowPlace> Rows { get; }
    public IReadOnlyList<(string Text, SKRect Area)> Titles { get; }

    /// <summary>A line with a picture or a second line of words is taller.</summary>
    public static bool Tall(WidgetRow row) => row.Under is not null || row.Picture is not null;

    public FaceLayout(WidgetFace face)
    {
        (Width, Height) = WidgetPlacer.SizeOf(face.Size);
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        Pad = small ? 18 : 22;
        var words = face.Headline is { Words: true };
        HeadlineSize = words ? small ? 27 : 34 : large ? 56 : small ? 45 : 54;
        HeadlineBaseline = small ? 90 : 98;
        HeadlineArea = face.Headline is null ? SKRect.Empty : new SKRect(Pad, 50, Width - Pad, HeadlineBaseline + 6);
        var rows = new List<RowPlace>();
        var titles = new List<(string, SKRect)>();
        (Rows, Titles) = (rows, titles);
        if (!face.HasFigures) return;

        var (left, right) = (Pad, Width - Pad);
        if (small)
        {
            if (face.Meter is not null) Meter = new SKRect(left, 152, right, 164);
            else if (face.Lists.Count > 0) Fill(face.Lists[0], new SKRect(left, 134, right, Height - 14), face.Lists[0].Rows.Any(Tall) ? 44 : 24, 0);
            else if (face.Chart is not null) Chart = new SKRect(left, 140, right, Height - 20);
            return;
        }
        if (!large)
        {
            if (face.Headline is null) Fill(face.Lists[0], new SKRect(left, 50, right, Height - 14), 50, 0);
            else if (face.Chart is not null) (Chart, ChartLabels) = (new SKRect(left, 124, right, 184), true);
            else if (face.Lists.Count > 0) Fill(face.Lists[0], new SKRect(left, 118, right, Height - 14), 28, 0);
            return;
        }

        var top = face.Headline is null ? 52f : 122f;
        var foot = Height - 18;
        var chart = face.Chart is not null;
        if (face.Lists.Count > 0)
        {
            var step = Step(face, foot - top - (chart ? 72 + AxisHeight : 0) - (face.Stats.Count > 0 ? StatsHeight + 14 : 0) - (chart || face.Stats.Count > 0 ? 24 : 0));
            var heights = face.Lists.Select(l => Heading(l) + l.Rows.Count * step).ToList();
            var tall = face.SideBySide ? heights.Max() : heights.Sum() + 8 * (heights.Count - 1);
            // Without a chart the lists start right under what is over them, and the free space stays at the foot
            var y = chart ? foot - tall : top + (face.Stats.Count > 0 ? StatsHeight + 28 : 4);
            if (chart || face.Stats.Count > 0 || face.Headline is not null) Rule = y - 10;
            foot = y - 24;
            var index = 0;
            const float between = 28;
            for (var i = 0; i < face.Lists.Count; i++)
            {
                var list = face.Lists[i];
                var (from, to) = !face.SideBySide || face.Lists.Count < 2 ? (left, right)
                    : i == 0 ? (left, left + (right - left - between) * face.Split) : (left + (right - left - between) * face.Split + between, right);
                if (list.Title is not null) titles.Add((list.Title, new SKRect(from, y, to, y + ListTitle)));
                var at = y + Heading(list);
                foreach (var row in list.Rows)
                {
                    rows.Add(new RowPlace(index++, row, new SKRect(from, at, to, at + step)));
                    at += step;
                }
                if (!face.SideBySide) y += heights[i] + 8;
            }
        }
        if (face.Stats.Count > 0)
        {
            Stats = chart ? new SKRect(left, foot - StatsHeight, right, foot) : new SKRect(left, top, right, top + StatsHeight);
            foot -= StatsHeight + 14;
        }
        if (!chart) return;
        ChartLabels = true;
        var end = foot - AxisHeight;
        if (face.Under is not null || face.Chart is MonthChart { Daily.Count: > 0 })
        {
            Under = new SKRect(left, end - 34, right, end);
            end -= 34 + 12;
        }
        Chart = new SKRect(left, top + (face.Chart!.Top is null ? 6 : 14), right, end);

        void Fill(WidgetList list, SKRect area, float most, int first)
        {
            if (list.Rows.Count == 0) return;
            var step = Math.Min(most, area.Height / list.Rows.Count);
            if (!list.Rows.Any(Tall)) step = Math.Min(step, 28);
            // Few lines stand in the middle of their place, not under its top edge
            var y = small ? area.Top : area.Top + (area.Height - step * list.Rows.Count) / 2;
            for (var i = 0; i < list.Rows.Count; i++) rows.Add(new RowPlace(first + i, list.Rows[i], new SKRect(area.Left, y + i * step, area.Right, y + (i + 1) * step)));
        }
    }

    private static float Heading(WidgetList list) => list.Title is null ? 0 : ListTitle;

    /// <summary>The height of a line: comfortable, and less when there are many.</summary>
    private static float Step(WidgetFace face, float room)
    {
        var tall = face.Rows.Any(Tall);
        var (usual, least) = tall ? (42f, 34f) : face.Chart is null ? (26f, 19f) : (23f, 19f);
        float Count(bool titles) => face.SideBySide ? face.Lists.Max(l => titles ? Heading(l) : l.Rows.Count) : face.Lists.Sum(l => titles ? Heading(l) + 8 : l.Rows.Count);
        var lines = Count(false);
        return lines == 0 ? usual : Math.Clamp((room - Count(true)) / lines, least, usual);
    }

    /// <summary>From the pointer's place on the panel to the layout's own reading direction.</summary>
    private float Across(WidgetFace face, float x) => face.RightToLeft ? Width - x : x;

    public WidgetHover At(WidgetFace face, float x, float y)
    {
        x = Across(face, x);
        if (Chart is { } chart && face.Chart is { Tips.Count: > 0 } drawn)
        {
            var area = Under is { } under ? new SKRect(chart.Left, chart.Top - 6, chart.Right, under.Bottom + 4) : new SKRect(chart.Left, chart.Top - 6, chart.Right, chart.Bottom + 4);
            if (area.Contains(x, y)) return Nearest(drawn, chart, x) is { } index ? new WidgetHover(FacePart.Chart, index) : WidgetHover.None;
        }
        foreach (var place in Rows)
            if ((place.Row.Tip is not null || place.Row.Page is not null) && place.Area.Contains(x, y)) return new WidgetHover(FacePart.Row, place.Index);
        return face.HeadlineTip is not null && HeadlineArea.Contains(x, y) && x < Pad + 220 ? new WidgetHover(FacePart.Headline, 0) : WidgetHover.None;
    }

    private static int? Nearest(WidgetChart chart, SKRect area, float x)
    {
        var best = Enumerable.MinBy(Enumerable.Range(0, chart.Tips.Count), i => Math.Abs(PointX(chart, area, i) - x));
        // A month has no figures yet for the days to come
        return chart is MonthChart && x > PointX(chart, area, best) + 14 ? null : best;
    }

    /// <summary>The middle of a chart's point or bar, from the reading side.</summary>
    public static float PointX(WidgetChart chart, SKRect area, int index) => chart switch
    {
        LineChart line => area.Left + (area.Width - LineEnd) * index / Math.Max(1, line.Values.Count - 1),
        MonthChart month => DayX(month, area, month.Running[index].Day),
        BarChart bars => area.Left + area.Width * (index + 0.5f) / Math.Max(1, bars.Values.Count),
        StackChart stack => area.Left + area.Width * (index + 0.5f) / Math.Max(1, stack.Lower.Count),
        StripChart strip => area.Left + area.Width * (index + 0.5f) / Math.Max(1, strip.Days.Count),
        _ => area.Left,
    };

    public static float DayX(MonthChart month, SKRect area, int day) => area.Left + (area.Width - LineEnd) * (day - 1) / Math.Max(1, month.Days - 1);

    /// <summary>Room at the end of a line for the light around today</summary>
    public const float LineEnd = 6;
}
