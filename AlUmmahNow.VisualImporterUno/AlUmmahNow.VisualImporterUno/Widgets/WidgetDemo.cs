using System.Globalization;
using System.Text.Json;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// Made-up answers of <c>GET /api/widgets/summary</c> for review frames and the demo mode (<c>TOOLS_DEMO=1</c>); nothing here
/// comes from a server. <c>TOOLS_DEMO_WIDGETS</c> picks the state: <c>ok</c> (the default), <c>over</c> (past the budget),
/// <c>empty</c>, <c>forbidden</c> (no costs), <c>failed</c>, <c>missing</c> (an older server), <c>offline</c>, <c>loading</c>.
/// </summary>
internal static class WidgetDemo
{
    public static string State => Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGETS") is { Length: > 0 } state ? state : "ok";

    public static string Summary(string state, DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var today = DateOnly.FromDateTime(utc.UtcDateTime);
        string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var asOf = utc.AddMinutes(-6).ToString("O", CultureInfo.InvariantCulture);
        // The same days every time: a weekly wave, a slow rise, and unevenness
        double Wave(int i, double noise)
        {
            var chance = Math.Sin(i * 127.1 + 311.7) * 43758.5453;
            return 1 + 0.16 * Math.Sin((i + 1) * 2 * Math.PI / 7) + noise * 2 * (chance - Math.Floor(chance) - 0.5) + 0.03 * i;
        }
        var part = 0.62;
        var users = Enumerable.Range(0, 30).Select(i => new { day = Day(today.AddDays(i - 29)), count = state == "empty" ? 0 : (int)Math.Round(38 * Wave(i, 0.24) * (i == 29 ? part : 1)) }).ToArray();
        var visits = Enumerable.Range(0, 30).Select(i => new { day = Day(today.AddDays(i - 29)), count = state == "empty" ? 0 : (int)Math.Round(2350 * Wave(i, 0.13) * (i == 29 ? part : 1)) }).ToArray();
        var total = visits.Sum(v => v.count);
        var dear = state == "over" ? 3.1 : 1;
        var costs = Enumerable.Range(1, today.Day).Select(d => new { day = Day(new DateOnly(today.Year, today.Month, d)), usd = Math.Round((d == 1 ? 21.4 : 7.9 * Wave(d, 0.3)) * dear * (d == today.Day ? part : 1), 2), provenance = d < today.Day - 2 ? "measured" : "estimate", complete = d < today.Day }).ToArray();
        var mtd = Math.Round(costs.Sum(c => c.usd), 2);
        var projected = Math.Round(mtd + (DateTime.DaysInMonth(today.Year, today.Month) - today.Day + 0.4) * 9.6 * dear, 2);
        object usersPart = new { state = "ok", asOf, total = state == "empty" ? 0 : 12486, daily = users };
        object visitsPart = new
        {
            state = "ok", asOf, total, daily = visits,
            sources = new[] { ("search:google", 0.37), ("search:bing", 0.05), ("social:x", 0.09), ("social:telegram", 0.12), ("direct", 0.22), ("platform", 0.10), ("site", 0.05) }
                .Select(s => new { source = s.Item1, count = (int)(total * s.Item2) }).ToArray(),
        };
        object costsPart = new
        {
            state = "ok", asOf, month = Day(today)[..7], mtd, projected, budget = 500, provenance = "estimate", daily = costs,
            vendors = new[] { ("cloudflare", 0.52, "measured"), ("bunny", 0.27, "measured"), ("fixed", 0.13, "final"), ("deepl", 0.06, "estimate"), ("resend", 0.02, "estimate") }
                .Select(v => new { vendor = v.Item1, mtd = Math.Round(mtd * v.Item2, 2), provenance = v.Item3 }).ToArray(),
        };
        if (state == "forbidden") costsPart = new { state = "forbidden" };
        if (state == "failed") usersPart = visitsPart = costsPart = new { state = "unavailable", code = "failed" };
        return JsonSerializer.Serialize(new { success = true, result = new { users = usersPart, visits = visitsPart, costs = costsPart } });
    }
}
