namespace AlUmmahNow.ToolsCore.Widgets;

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
    /// <summary>
    /// The last seven full days against the seven before them. Today is left out of both: it is not over, so counting it would
    /// make every morning look like a fall. Null without fifteen days.
    /// </summary>
    public static Compared? Week(IReadOnlyList<DayCount> daily)
    {
        if (daily.Count < 15) return null;
        var full = daily.SkipLast(1).ToList();
        return new Compared(full.TakeLast(7).Sum(d => d.Count), full.SkipLast(7).TakeLast(7).Sum(d => d.Count));
    }

    /// <summary>The busiest day, the latest of equals. Null while nothing was counted.</summary>
    public static DayCount? Busiest(IReadOnlyList<DayCount> daily) => daily.Where(d => d.Count > 0).Reverse().MaxBy(d => d.Count);

    /// <summary>The average of the full days: today, which is not over, would pull it down.</summary>
    public static double Average(IReadOnlyList<DayCount> daily) => daily.Count < 2 ? 0 : daily.SkipLast(1).Average(d => d.Count);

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
    public static IReadOnlyList<KeyCount> SourceGroups(IReadOnlyList<KeyCount> sources) =>
        sources.GroupBy(s => Group(s.Key), StringComparer.Ordinal)
            .Select(g => new KeyCount(g.Key, g.Sum(s => s.Count)))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();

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
