using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using FluentAssertions;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>Where the parts of a widget stand, and what the pointer finds there.</summary>
[Collection("CultureSensitive")]
public sealed class WidgetLayoutTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly CultureInfo _before = CultureInfo.CurrentUICulture;

    public WidgetLayoutTests() => CultureInfo.CurrentUICulture = new CultureInfo("en-US");
    public void Dispose() => CultureInfo.CurrentUICulture = _before;

    private static IEnumerable<WidgetFace> Faces(params string[] states) =>
        from state in states
        let answer = new WidgetSnapshot(WidgetSummary.Parse(WidgetDemo.Summary(state, Now)), Now, WidgetProblem.None, false)
        from kind in Enum.GetValues<WidgetKind>()
        from size in Enum.GetValues<WidgetSize>()
        select WidgetFaces.Of(kind, size, answer, ToolsEnvironmentKind.Production, Now, WidgetDemo.Imports(state));

    private static WidgetFace Face(WidgetKind kind, WidgetSize size = WidgetSize.Large) => Faces("ok").Single(f => f.Kind == kind && f.Size == size);

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void No_part_meets_another_or_leaves_the_panel(string culture)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        foreach (var face in Faces("ok", "over", "quiet", "empty"))
        {
            var layout = new FaceLayout(face);
            var parts = new List<(string Name, SKRect Area)>();
            if (layout.Chart is { } chart) parts.Add(("chart", new SKRect(chart.Left, chart.Top, chart.Right, layout.Under is null && layout.ChartLabels ? chart.Bottom + FaceLayout.AxisHeight : chart.Bottom)));
            if (layout.Under is { } under) parts.Add(("second chart", new SKRect(under.Left, under.Top, under.Right, under.Bottom + FaceLayout.AxisHeight)));
            if (layout.Stats is { } stats) parts.Add(("stats", stats));
            if (layout.Meter is { } meter) parts.Add(("meter", meter));
            parts.AddRange(layout.Titles.Select(t => (t.Text, t.Area)));
            parts.AddRange(layout.Rows.Select(r => (r.Row.Name, r.Area)));
            var panel = new SKRect(layout.Pad - 0.5f, 46, layout.Width - layout.Pad + 0.5f, layout.Height - 8);
            for (var i = 0; i < parts.Count; i++)
            {
                var (name, area) = parts[i];
                (area.Width > 20 && area.Height > 10).Should().BeTrue("{0} {1} has room for {2}: {3}", face.Kind, face.Size, name, area);
                panel.Contains(area).Should().BeTrue("{0} {1} keeps {2} inside: {3}", face.Kind, face.Size, name, area);
                foreach (var (other, place) in parts.Skip(i + 1))
                    SKRect.Inflate(area, -0.1f, -0.1f).IntersectsWith(place).Should().BeFalse("{0} {1}: {2} is clear of {3}", face.Kind, face.Size, name, other);
            }
            layout.Rows.Should().HaveCount(face.Rows.Count(), "{0} {1} shows all its lines", face.Kind, face.Size);
        }
    }

    /// <summary>A chart in a large one is worth its place.</summary>
    [Fact]
    public void A_large_ones_chart_is_not_squeezed()
    {
        foreach (var face in Faces("ok", "over").Where(f => f.Size == WidgetSize.Large && f.Chart is not null))
            new FaceLayout(face).Chart!.Value.Height.Should().BeGreaterThanOrEqualTo(28, "{0}", face.Kind);
    }

    /// <summary>The app's own words are never cut on a large one; a video's title may be.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void Names_and_figures_fit_their_line(string culture)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        foreach (var face in Faces("ok", "over").Where(f => f.Size != WidgetSize.Small && f.Kind is not (WidgetKind.Videos or WidgetKind.Live)))
            foreach (var place in new FaceLayout(face).Rows.Where(r => !FaceLayout.Tall(r.Row)))
            {
                var row = place.Row;
                var needed = WidgetText.Width(row.Name, FaceLayout.RowText, TextWeight.Regular) + 10 + WidgetText.Width(row.Value, FaceLayout.RowText, TextWeight.SemiBold)
                    + (row.Note is null ? 0 : 12 + WidgetText.Width(row.Note, 12.5f, TextWeight.Regular)) + (row.Sign == WidgetSign.None ? 0 : 20);
                needed.Should().BeLessThanOrEqualTo(place.Area.Width, "{0} {1}: {2} {3} {4}", face.Kind, face.Size, row.Name, row.Note, row.Value);
            }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void The_pointer_finds_what_is_drawn_under_it(string culture)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        foreach (var face in Faces("ok"))
        {
            var layout = new FaceLayout(face);
            // Arabic is drawn from the right: the same point is on the other side
            float X(float x) => face.RightToLeft ? layout.Width - x : x;
            if (layout.Chart is { } area && face.Chart is { } chart)
                for (var i = 0; i < chart.Tips.Count; i++)
                    layout.At(face, X(FaceLayout.PointX(chart, area, i)), area.MidY).Should().Be(new WidgetHover(FacePart.Chart, i), "{0} {1}", face.Kind, face.Size);
            foreach (var place in layout.Rows)
                layout.At(face, X(place.Area.MidX), place.Area.MidY).Should().Be(place.Row.Tip is null && place.Row.Page is null ? WidgetHover.None : new WidgetHover(FacePart.Row, place.Index), "{0} {1} {2}", face.Kind, face.Size, place.Row.Name);
            layout.At(face, X(layout.Pad + 20), layout.HeadlineArea.MidY).Part.Should().Be(face.HeadlineTip is null ? FacePart.None : FacePart.Headline, "{0} {1}", face.Kind, face.Size);
            layout.At(face, 2, 2).Should().Be(WidgetHover.None);
        }
    }

    [Fact]
    public void Days_to_come_have_nothing_to_show()
    {
        var face = Face(WidgetKind.Costs);
        var layout = new FaceLayout(face);
        layout.At(face, layout.Chart!.Value.Right - 2, layout.Chart.Value.MidY).Should().Be(WidgetHover.None);
    }

    /// <summary>What the pointer brings up is drawn on the panel, whichever part it is over.</summary>
    [Theory]
    [InlineData("en-US", true)]
    [InlineData("ar", false)]
    public void Every_tip_can_be_drawn(string culture, bool dark)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        foreach (var face in Faces("ok").Where(f => f.Size != WidgetSize.Small))
        {
            using var plain = SKBitmap.FromImage(WidgetPainter.Render(face, new WidgetLook(dark, 1), 1));
            var hovers = new List<WidgetHover>();
            if (face.HeadlineTip is not null) hovers.Add(new WidgetHover(FacePart.Headline, 0));
            if (face.Chart is { Tips.Count: > 0 } chart) hovers.AddRange([new WidgetHover(FacePart.Chart, 0), new WidgetHover(FacePart.Chart, chart.Tips.Count - 1)]);
            hovers.AddRange(new FaceLayout(face).Rows.Where(r => r.Row.Tip is not null || r.Row.Page is not null).Select(r => new WidgetHover(FacePart.Row, r.Index)));
            foreach (var hover in hovers)
            {
                using var shown = SKBitmap.FromImage(WidgetPainter.Render(face, new WidgetLook(dark, 1, Hover: hover), 1));
                shown.Bytes.AsSpan().SequenceEqual(plain.Bytes).Should().BeFalse("{0} {1} answers {2}", face.Kind, face.Size, hover);
            }
        }
    }

    /// <summary>The address the desktop opens for a line is one of the admin's own.</summary>
    [Fact]
    public void Lines_open_pages_and_nothing_else() =>
        Faces("ok", "over").SelectMany(f => f.Rows).Select(r => r.Page).OfType<string>().Distinct().Should().NotBeEmpty().And.OnlyContain(p => p.StartsWith('/') && !p.StartsWith("//"));
}
