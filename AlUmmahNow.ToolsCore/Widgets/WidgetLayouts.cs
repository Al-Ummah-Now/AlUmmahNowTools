namespace AlUmmahNow.ToolsCore.Widgets;

/// <summary>The ready arrangements the Widgets page offers.</summary>
public enum WidgetLayout
{
    /// <summary>Four in one column: what needs a person, users, visits and costs</summary>
    Calm,
    /// <summary>All of them</summary>
    Everything,
}

/// <summary>
/// The ready arrangements, as large as the screen has room for: made for 2560 × 1440 at 100%, where everything stands in four
/// full columns and the desktop's icons keep the other side. The order is the order the places are filled in, column by column.
/// </summary>
public static class WidgetLayouts
{
    private const WidgetSize S = WidgetSize.Small, M = WidgetSize.Medium, L = WidgetSize.Large;

    private static readonly (WidgetKind Kind, WidgetSize Size)[] Calm =
        [(WidgetKind.Attention, M), (WidgetKind.Users, M), (WidgetKind.Visits, M), (WidgetKind.Costs, M)];

    // Two large and a medium fill a column of five rows
    private static readonly (WidgetKind Kind, WidgetSize Size)[] Everything =
    [
        (WidgetKind.Attention, L), (WidgetKind.Users, L), (WidgetKind.Live, M),
        (WidgetKind.Visits, L), (WidgetKind.Videos, L), (WidgetKind.Health, M),
        (WidgetKind.Playback, L), (WidgetKind.Jobs, L), (WidgetKind.Newsletter, M),
        (WidgetKind.Costs, L), (WidgetKind.Cloud, L), (WidgetKind.Content, M),
    ];

    public static IReadOnlyList<WidgetEntry> Of(WidgetLayout layout, ScreenArea screen, bool iconsAtRight = false)
    {
        var wanted = layout == WidgetLayout.Calm ? Calm : Everything;
        foreach (var most in new[] { L, M, S })
        {
            var sized = wanted.Select(w => (w.Kind, Size: w.Size > most ? most : w.Size)).ToList();
            var boxes = WidgetPlacer.Lay(sized.Select(w => (w.Size, (WidgetSpot?)null, (PixelBox?)null)).ToList(), [screen], iconsAtRight);
            var apart = boxes.Select((box, i) => boxes.Skip(i + 1).All(other => !other.Overlaps(box))).All(ok => ok);
            if (apart || most == S) return sized.Select(w => new WidgetEntry { Kind = w.Kind, Size = w.Size }).ToList();
        }
        return [];
    }
}
