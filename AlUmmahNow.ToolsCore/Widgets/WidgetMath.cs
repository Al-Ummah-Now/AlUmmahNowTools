namespace AlUmmahNow.ToolsCore.Widgets;

/// <summary>
/// The last seven full days against the seven before them. Today is left out of both: it is not over, so counting it would
/// make every morning look like a fall. <see cref="Percent"/> is null when there is nothing to compare with.
/// </summary>
public sealed record WeekTrend(long Last, long Previous)
{
    public int? Percent => Previous <= 0 ? null : (int)Math.Round((Last - Previous) * 100d / Previous, MidpointRounding.AwayFromZero);

    public static WeekTrend? Of(IReadOnlyList<DayCount> daily)
    {
        // Seven, seven and today
        if (daily.Count < 15) return null;
        var full = daily.Take(daily.Count - 1).ToList();
        return new WeekTrend(full.TakeLast(7).Sum(d => d.Count), full.SkipLast(7).TakeLast(7).Sum(d => d.Count));
    }
}

/// <summary>Where the month's spending stands against its budget.</summary>
public enum BudgetPace
{
    /// <summary>No budget is set</summary>
    None,
    Within,
    /// <summary>The forecast passes the budget</summary>
    Heading,
    /// <summary>The month to date has passed it</summary>
    Over,
}

public static class WidgetMath
{
    public static BudgetPace Pace(CostsFigures costs) =>
        costs.Budget is not { } budget ? BudgetPace.None
        : costs.MonthToDate > budget ? BudgetPace.Over
        : costs.Projected > budget ? BudgetPace.Heading
        : BudgetPace.Within;

    /// <summary>The month's running total at the end of each day that has figures.</summary>
    public static IReadOnlyList<(DateOnly Day, double Usd)> Running(IReadOnlyList<DayCost> daily)
    {
        var sum = 0d;
        return daily.Select(d => (d.Day, sum += d.Usd)).ToList();
    }

    /// <summary>
    /// Visits by where they came from, largest first. The server's sources are "search:google", "social:x", "platform" and so on;
    /// the search engines and the social sites are each one group, as a small widget names a handful at most.
    /// </summary>
    public static IReadOnlyList<SourceCount> SourceGroups(IReadOnlyList<SourceCount> sources) =>
        sources.GroupBy(s => Group(s.Source), StringComparer.Ordinal)
            .Select(g => new SourceCount(g.Key, g.Sum(s => s.Count)))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Source, StringComparer.Ordinal).ToList();

    private static string Group(string source) => source.Split(':', 2)[0] switch
    {
        "search" => "search",
        "social" => "social",
        "direct" => "direct",
        "ai" => "ai",
        "platform" => "platform",
        _ => "site",
    };
}
