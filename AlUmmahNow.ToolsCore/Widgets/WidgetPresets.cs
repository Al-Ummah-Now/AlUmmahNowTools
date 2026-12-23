namespace AlUmmahNow.ToolsCore.Widgets;

/// <summary>Which widgets are on the desktop. The names are in saved boards; the order is the menu's and the page's.</summary>
public enum WidgetPreset
{
    /// <summary>Every widget</summary>
    All,
    /// <summary>What may need somebody now: the queues, the site's health, the month's costs, jobs and what is live</summary>
    Critical,
    /// <summary>The people: accounts, subscribers and visits</summary>
    Users,
    /// <summary>What it costs, and what is used of the plan</summary>
    Costs,
    /// <summary>What is visited, played and most viewed, and what was added</summary>
    Analytics,
    /// <summary>Two small ones: is anything waiting, and does everything work</summary>
    Minimal,
    /// <summary>What the person arranged themselves ("My layout")</summary>
    Mine,
}

/// <summary>
/// What each preset puts where, as large as the screen has room for: made for 2560 × 1440 at 100%. They fill columns from the far
/// side, top to bottom, in this order, and leave the column of the desktop's icons on the main screen free.
/// </summary>
public static class WidgetPresets
{
    private const WidgetSize S = WidgetSize.Small, M = WidgetSize.Medium, L = WidgetSize.Large;

    /// <summary>What a computer starts with: it tells what needs somebody, and says little when nothing does</summary>
    public const WidgetPreset First = WidgetPreset.Critical;

    public static IReadOnlyList<WidgetPreset> Ready { get; } = Enum.GetValues<WidgetPreset>().Where(p => p != WidgetPreset.Mine).ToList();

    /// <summary>On a screen too small for all, the last of these get smaller first, and are the first left out.</summary>
    private static readonly WidgetKind[] Weight =
    [
        WidgetKind.Attention, WidgetKind.Health, WidgetKind.Costs, WidgetKind.Users, WidgetKind.Jobs, WidgetKind.Visits,
        WidgetKind.Live, WidgetKind.Playback, WidgetKind.Videos, WidgetKind.Cloud, WidgetKind.Newsletter, WidgetKind.Content,
    ];

    /// <summary>The widgets of a preset at their full sizes. Two large ones and a medium fill a column of the owner's screen.</summary>
    public static IReadOnlyList<(WidgetKind Kind, WidgetSize Size)> Of(WidgetPreset preset) => preset switch
    {
        WidgetPreset.All =>
        [
            (WidgetKind.Attention, L), (WidgetKind.Users, L), (WidgetKind.Live, M),
            (WidgetKind.Visits, L), (WidgetKind.Videos, L), (WidgetKind.Health, M),
            (WidgetKind.Playback, L), (WidgetKind.Jobs, L), (WidgetKind.Newsletter, M),
            (WidgetKind.Costs, L), (WidgetKind.Cloud, L), (WidgetKind.Content, M),
        ],
        // The large costs have today's beside the budget; failed jobs are in Jobs and in what needs attention
        WidgetPreset.Critical => [(WidgetKind.Attention, L), (WidgetKind.Health, M), (WidgetKind.Costs, L), (WidgetKind.Jobs, M), (WidgetKind.Live, M)],
        WidgetPreset.Users => [(WidgetKind.Users, L), (WidgetKind.Newsletter, L), (WidgetKind.Visits, M)],
        WidgetPreset.Costs => [(WidgetKind.Costs, L), (WidgetKind.Cloud, L)],
        WidgetPreset.Analytics => [(WidgetKind.Visits, L), (WidgetKind.Playback, L), (WidgetKind.Content, M), (WidgetKind.Videos, L)],
        WidgetPreset.Minimal => [(WidgetKind.Attention, S), (WidgetKind.Health, S)],
        _ => [],
    };

    /// <summary>
    /// The preset on this screen, each widget with its place. Where the full sizes do not fit, one widget after the other gets
    /// smaller; where even small ones do not, the least important are left out, and are back on a screen with room for them.
    /// </summary>
    /// <param name="followsMain">Their places are the main screen's, whichever that is later (<see cref="WidgetPlacer.SpotOf"/>)</param>
    public static List<WidgetEntry> On(WidgetPreset preset, ScreenArea screen, bool iconsAtRight = false, bool followsMain = false)
    {
        var free = screen with { Work = WidgetPlacer.BesideIcons(screen, iconsAtRight) };
        var wanted = Of(preset).ToList();
        while (true)
        {
            if (Fitted(wanted, free, iconsAtRight) is { } boxes)
                return wanted.Zip(boxes, (w, box) => new WidgetEntry { Kind = w.Kind, Size = w.Size, Spot = WidgetPlacer.SpotOf(box, [screen], followsMain) }).ToList();
            var light = wanted.OrderByDescending(w => w.Size).ThenByDescending(w => Array.IndexOf(Weight, w.Kind)).First();
            var at = wanted.IndexOf(light);
            if (light.Size > S) wanted[at] = (light.Kind, light.Size - 1);
            else if (wanted.Count > 1) wanted.RemoveAt(at);
            else return [new WidgetEntry { Kind = light.Kind, Size = light.Size }];
        }
    }

    /// <summary>Their places, or null when they do not all stand apart, with the usual gap, inside the area.</summary>
    private static IReadOnlyList<PixelBox>? Fitted(List<(WidgetKind Kind, WidgetSize Size)> widgets, ScreenArea area, bool iconsAtRight)
    {
        // As written, which puts together what belongs together; else the larger ones first, which leaves fewer holes
        foreach (var order in new[] { widgets.ToList(), widgets.OrderByDescending(w => w.Size).ToList() })
        {
            var gap = (int)Math.Round(WidgetPlacer.Gap * area.Scale) - 1;
            var boxes = new List<PixelBox>();
            foreach (var (_, size) in order)
                if (WidgetPlacer.InColumns(size, area, boxes, iconsAtRight) is { } box && !boxes.Any(other => other.Overlaps(box, gap))) boxes.Add(box);
                else break;
            if (boxes.Count < order.Count) continue;
            widgets.Clear();
            widgets.AddRange(order);
            return boxes;
        }
        return null;
    }
}
