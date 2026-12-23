using System.Globalization;
using System.Text.Json;

namespace AlUmmahNow.ToolsCore.Widgets;

/// <summary>The desktop widgets: one of each at most.</summary>
public enum WidgetKind
{
    Users,
    Visits,
    Costs,
}

/// <summary>Why a widget's part of the answer has no figures.</summary>
public enum SectionState
{
    Ok,
    /// <summary>The account's roles do not open it</summary>
    Forbidden,
    /// <summary>This server has no source for it</summary>
    NotConfigured,
    /// <summary>The source is there and has collected nothing yet</summary>
    NotReady,
    /// <summary>The server could not read it now</summary>
    Failed,
}

/// <summary>How sure an amount is, as the Costs page labels it.</summary>
public enum CostProvenance
{
    Final,
    Measured,
    Estimate,
    NoAccess,
}

public sealed record DayCount(DateOnly Day, long Count);

public sealed record DayCost(DateOnly Day, double Usd, CostProvenance Provenance, bool Complete);

public sealed record VendorCost(string Vendor, double Usd, CostProvenance Provenance);

public sealed record SourceCount(string Source, long Count);

/// <summary>Accounts and the new ones per UTC day, oldest first, today last.</summary>
public sealed record UsersFigures(DateTimeOffset AsOf, long Total, IReadOnlyList<DayCount> Daily);

/// <summary>Site visits of the last 30 UTC days, oldest first, today last.</summary>
public sealed record VisitsFigures(DateTimeOffset AsOf, long Total, IReadOnlyList<DayCount> Daily, IReadOnlyList<SourceCount> Sources);

/// <summary>The month's costs as the Costs page has them. <see cref="Month"/> is its first day; <see cref="Budget"/> is null when none is set.</summary>
public sealed record CostsFigures(DateTimeOffset AsOf, DateOnly Month, double MonthToDate, double Projected, double? Budget, CostProvenance Provenance, IReadOnlyList<DayCost> Daily, IReadOnlyList<VendorCost> Vendors);

/// <summary>One part of the answer: its figures, or why there are none.</summary>
public sealed record WidgetSection<T>(SectionState State, T? Figures) where T : class
{
    /// <summary>The figures are an earlier answer's: the server could not read this part the last time</summary>
    public bool Held { get; init; }

    public static WidgetSection<T> Of(T figures) => new(SectionState.Ok, figures);
    public static WidgetSection<T> Without(SectionState state) => new(state, null);
}

/// <summary>
/// What the desktop widgets show (<c>GET /api/widgets/summary</c>, AlUmmahNow admin-api): counts and amounts only, never a
/// name, an email or an ID. Each part stands on its own, so an account that may not see the costs still has its users.
/// </summary>
public sealed record WidgetSummary(WidgetSection<UsersFigures> Users, WidgetSection<VisitsFigures> Visits, WidgetSection<CostsFigures> Costs)
{
    /// <exception cref="JsonException">The body is not a widget summary</exception>
    public static WidgetSummary Parse(string json)
    {
        using var file = JsonDocument.Parse(json);
        if (file.RootElement.ValueKind != JsonValueKind.Object || !file.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new JsonException("The answer has no result");
        return new WidgetSummary(
            Section(result, "users", u => new UsersFigures(At(u), Count(u, "total"), Days(u))),
            Section(result, "visits", v => new VisitsFigures(At(v), Count(v, "total"), Days(v), List(v, "sources").Select(s => new SourceCount(Text(s, "source"), Count(s, "count"))).Where(s => s.Count > 0).ToList())),
            Section(result, "costs", c => new CostsFigures(At(c), Month(Text(c, "month")), Amount(c, "mtd"), Amount(c, "projected"), Budget(c), Provenance(c),
                List(c, "daily").Select(d => new DayCost(Day(d), Amount(d, "usd"), Provenance(d), d.TryGetProperty("complete", out var done) && done.ValueKind == JsonValueKind.True)).OrderBy(d => d.Day).ToList(),
                List(c, "vendors").Select(v => new VendorCost(Text(v, "vendor"), Amount(v, "mtd"), Provenance(v))).ToList())));
    }

    /// <summary>A part that is missing or malformed is one that failed; it never takes the others with it.</summary>
    private static WidgetSection<T> Section<T>(JsonElement result, string name, Func<JsonElement, T> read) where T : class
    {
        if (!result.TryGetProperty(name, out var part) || part.ValueKind != JsonValueKind.Object) return WidgetSection<T>.Without(SectionState.Failed);
        switch (Optional(part, "state"))
        {
            case "ok":
                try { return WidgetSection<T>.Of(read(part)); }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException) { return WidgetSection<T>.Without(SectionState.Failed); }
            case "forbidden":
                return WidgetSection<T>.Without(SectionState.Forbidden);
            default:
                return WidgetSection<T>.Without(Optional(part, "code") switch
                {
                    "not_configured" => SectionState.NotConfigured,
                    "not_ready" => SectionState.NotReady,
                    _ => SectionState.Failed,
                });
        }
    }

    private static string? Optional(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string Text(JsonElement e, string name) => Optional(e, name) is { Length: > 0 } text ? text : throw new JsonException(name);
    private static long Count(JsonElement e, string name) => (long)Math.Max(0, Math.Round(Amount(e, name)));
    private static double Amount(JsonElement e, string name) => e.GetProperty(name).GetDouble() is var n && double.IsFinite(n) ? n : throw new JsonException(name);
    private static double? Budget(JsonElement e) => e.TryGetProperty("budget", out var b) && b.ValueKind == JsonValueKind.Number && b.GetDouble() is > 0 and var n ? n : null;
    private static DateTimeOffset At(JsonElement e) => DateTimeOffset.Parse(Text(e, "asOf"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    private static DateOnly Day(JsonElement e) => DateOnly.ParseExact(Text(e, "day"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly Month(string text) => DateOnly.ParseExact(text + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static IEnumerable<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray();
    private static List<DayCount> Days(JsonElement e) => List(e, "daily").Select(d => new DayCount(Day(d), Count(d, "count"))).OrderBy(d => d.Day).ToList();

    private static CostProvenance Provenance(JsonElement e) => Optional(e, "provenance") switch
    {
        "final" => CostProvenance.Final,
        "measured" => CostProvenance.Measured,
        "no_access" => CostProvenance.NoAccess,
        // A label this app does not know is never shown as surer than it is
        _ => CostProvenance.Estimate,
    };
}
