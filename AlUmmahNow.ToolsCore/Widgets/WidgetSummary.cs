using System.Globalization;
using System.Text.Json;

namespace AlUmmahNow.ToolsCore.Widgets;

/// <summary>The desktop widgets: one of each at most. The names are in saved boards, so none is ever renamed.</summary>
public enum WidgetKind
{
    Users,
    Visits,
    Costs,
    Attention,
    Health,
    Live,
    Playback,
    Videos,
    Content,
    Jobs,
    Cloud,
    Newsletter,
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
    /// <summary>The server answered and does not know of this part: it is older than the app</summary>
    NotThere,
}

/// <summary>How sure an amount is, as the Costs page labels it.</summary>
public enum CostProvenance
{
    Final,
    Measured,
    Estimate,
    NoAccess,
}

/// <summary>One of the status page's states, from well to worst.</summary>
public enum HealthState
{
    Operational,
    Maintenance,
    Degraded,
    Partial,
    Major,
}

public sealed record DayCount(DateOnly Day, long Count);

public sealed record DayCost(DateOnly Day, double Usd, CostProvenance Provenance, bool Complete);

public sealed record VendorCost(string Vendor, double Usd, CostProvenance Provenance);

/// <summary>One vendor's amounts on the days of <see cref="CostsFigures.Daily"/>, in the same order.</summary>
public sealed record VendorDays(string Vendor, IReadOnlyList<double> Days);

public sealed record KeyCount(string Key, long Count);

/// <summary>The last full days and as many full days before them. Today, which is not over, is in neither: counting it would make every morning look like a fall.</summary>
public sealed record Compared(long Count, long Previous)
{
    /// <summary>The change in percent; null when there was nothing before to compare with.</summary>
    public int? Percent => Previous <= 0 ? null : (int)Math.Round((Count - Previous) * 100d / Previous, MidpointRounding.AwayFromZero);
}

/// <summary>What every part of the answer carries: when its figures are from, and how long the server keeps them before it reads again.</summary>
public abstract record WidgetFigures(DateTimeOffset AsOf)
{
    public static readonly TimeSpan UsualKeep = TimeSpan.FromMinutes(1);

    public TimeSpan Keep { get; init; } = UsualKeep;
}

/// <summary>Accounts and the new ones per UTC day, oldest first, today last.</summary>
public sealed record UsersFigures(DateTimeOffset AsOf, long Total, IReadOnlyList<DayCount> Daily) : WidgetFigures(AsOf)
{
    public Compared? Compared { get; init; }
    public Compared? Week { get; init; }
    public Compared? Month { get; init; }
    public CreatorCount? Creators { get; init; }
}

/// <summary>Creators, and those who have no tier yet and so cannot upload.</summary>
public sealed record CreatorCount(long Total, long NeedsTier);

/// <summary>Site visits per UTC day, oldest first, today last.</summary>
public sealed record VisitsFigures(DateTimeOffset AsOf, long Total, IReadOnlyList<DayCount> Daily, IReadOnlyList<KeyCount> Sources) : WidgetFigures(AsOf)
{
    public Compared? Compared { get; init; }
    public IReadOnlyList<KeyCount> Landing { get; init; } = [];
    public IReadOnlyList<KeyCount> Devices { get; init; } = [];
}

/// <summary>The month's costs as the Costs page has them. <see cref="Month"/> is its first day; <see cref="Budget"/> is null when none is set.</summary>
public sealed record CostsFigures(DateTimeOffset AsOf, DateOnly Month, double MonthToDate, double Projected, double? Budget, CostProvenance Provenance, IReadOnlyList<DayCost> Daily, IReadOnlyList<VendorCost> Vendors) : WidgetFigures(AsOf)
{
    public IReadOnlyList<VendorDays> VendorDays { get; init; } = [];
    /// <summary>Cloudflare's products, the dearest first</summary>
    public IReadOnlyList<(string Id, double Usd)> Products { get; init; } = [];
}

/// <summary>One Cloudflare meter against what the plan includes. <see cref="Period"/> is "day", "month" or "total".</summary>
public sealed record CloudMeter(string Key, string Unit, double Used, double Included, string Period, CostProvenance Provenance)
{
    public double Share => Included <= 0 ? 0 : Used / Included;
}

/// <summary>This month's use of what the Cloudflare plan includes, the fullest first.</summary>
public sealed record CloudFigures(DateTimeOffset AsOf, DateOnly Month, IReadOnlyList<CloudMeter> Meters) : WidgetFigures(AsOf);

/// <summary>Things of one kind that wait for a person. <see cref="More"/>: the server stopped counting at this number.</summary>
public sealed record AttentionRow(string Kind, long Count, bool More, DateTimeOffset? Oldest, long Overdue);

public sealed record AttentionFigures(DateTimeOffset AsOf, IReadOnlyList<AttentionRow> Rows) : WidgetFigures(AsOf);

public sealed record HealthComponent(string Id, string En, string Ar, HealthState State, int? LatencyMs, double? Uptime);

public sealed record HealthIncident(string En, string Ar, string Status, DateTimeOffset StartsAt);

/// <summary>The status page's own figures; <see cref="Daily"/> has a null where nothing was measured.</summary>
public sealed record HealthFigures(DateTimeOffset AsOf, IReadOnlyList<HealthComponent> Components, IReadOnlyList<HealthIncident> Incidents, double? Uptime, IReadOnlyList<(DateOnly Day, double? Uptime)> Daily) : WidgetFigures(AsOf);

/// <summary>A stream on air. The title is null when the stream is not public.</summary>
public sealed record LiveNow(string? Title, DateTimeOffset StartedAt, long? Viewers, long Peak);

public sealed record LiveNext(string Title, DateTimeOffset At);

public sealed record LiveLast(string? Title, DateTimeOffset StartedAt, DateTimeOffset EndedAt, long Peak);

public sealed record LiveFigures(DateTimeOffset AsOf, IReadOnlyList<LiveNow> Now, long Live, IReadOnlyList<LiveNext> Next, IReadOnlyList<LiveLast> Last) : WidgetFigures(AsOf);

/// <summary>Playback over a stretch of days. <see cref="StartMs"/> is the average time to the first picture; <see cref="Buffering"/> is 0 to 1 of the watch time.</summary>
public sealed record PlaybackSum(long Plays, double WatchMs, double? StartMs, double? Buffering, long Errors, long Failures);

public sealed record PlaybackDay(DateOnly Day, long Plays, double WatchMs, double? StartMs, long Errors, long Failures);

/// <summary>The period up to now, its last full days, and as many full days before them.</summary>
public sealed record PlaybackFigures(DateTimeOffset AsOf, PlaybackSum Now, PlaybackSum Full, PlaybackSum Previous, IReadOnlyList<PlaybackDay> Daily) : WidgetFigures(AsOf);

public sealed record TopVideo(string Id, string Title, bool IsShort, long Views, Compared Compared);

/// <summary>All views of the period, and the most viewed public videos.</summary>
public sealed record VideosFigures(DateTimeOffset AsOf, long Views, Compared Compared, IReadOnlyList<DayCount> Daily, IReadOnlyList<TopVideo> Videos) : WidgetFigures(AsOf);

public sealed record UploadDay(DateOnly Day, long Videos, long Shorts);

public sealed record StorageFigures(double Bytes, long Objects, IReadOnlyList<(DateOnly Day, double Bytes)> Daily);

/// <summary>What the site holds and what was added per UTC day. <see cref="Storage"/> is null for an account that may not see operations.</summary>
public sealed record ContentFigures(DateTimeOffset AsOf, long Videos, long Shorts, long Channels, IReadOnlyList<UploadDay> Daily, Compared Compared, StorageFigures? Storage) : WidgetFigures(AsOf);

public sealed record JobHour(DateTimeOffset At, long Succeeded, long Failed);

public sealed record JobPipeline(string Id, long Running, long Queued, long Waiting, long Failed);

/// <summary>A job at work. <see cref="Progress"/> is 0 to 100, null when it does not say.</summary>
public sealed record JobActive(string Pipeline, double? Progress, DateTimeOffset? StartedAt);

/// <summary>The server's background work now, and what came of it in the last 24 hours.</summary>
public sealed record JobsFigures(DateTimeOffset AsOf, long Running, long Queued, long Waiting, long Failed, DateTimeOffset? OldestQueued, long Succeeded, long FailedRuns,
    IReadOnlyList<JobHour> Hours, IReadOnlyList<JobPipeline> Pipelines, IReadOnlyList<JobActive> Active) : WidgetFigures(AsOf);

public sealed record NewsletterFigures(DateTimeOffset AsOf, long Total, long English, long Arabic, IReadOnlyList<DayCount> Daily, Compared Compared, long Left, DateTimeOffset? LastSentAt) : WidgetFigures(AsOf);

/// <summary>One part of the answer: its figures, or why there are none.</summary>
public sealed record WidgetSection(SectionState State, WidgetFigures? Figures)
{
    /// <summary>The figures are an earlier answer's: the server could not read this part the last time</summary>
    public bool Held { get; init; }

    public static WidgetSection Of(WidgetFigures figures) => new(SectionState.Ok, figures);
    public static WidgetSection Without(SectionState state) => new(state, null);
}

/// <summary>A part to ask the server for. <see cref="Days"/> only for the kinds that have a period (<see cref="HasPeriod"/>).</summary>
public sealed record WidgetAsk(WidgetKind Kind, int Days)
{
    /// <summary>Only looked at in the app, not on the desktop: it need not be fresher than usual</summary>
    public bool Preview { get; init; }

    public static readonly IReadOnlyList<int> Periods = [7, 30, 90];

    public static bool HasPeriod(WidgetKind kind) =>
        kind is WidgetKind.Users or WidgetKind.Visits or WidgetKind.Playback or WidgetKind.Videos or WidgetKind.Content or WidgetKind.Newsletter;

    /// <summary>"What is watched" is about now, "how it grows" about a month.</summary>
    public static int UsualDays(WidgetKind kind) => kind is WidgetKind.Playback or WidgetKind.Videos ? 7 : 30;

    /// <summary>The part's name in the address and in the answer</summary>
    public string Name => NameOf(Kind);

    internal static string NameOf(WidgetKind kind) => kind.ToString().ToLowerInvariant();

    public static string Query(IEnumerable<WidgetAsk> asks) =>
        string.Join("&", asks.OrderBy(a => a.Kind).Select(a => $"{a.Name}={(HasPeriod(a.Kind) ? a.Days : 1)}"));
}

/// <summary>
/// What the desktop widgets show (<c>GET /api/widgets/summary</c>, AlUmmahNow admin-api): counts, amounts and public titles only,
/// never a person's name, an email or an ID of one. Each part stands on its own, so an account that may not see the costs still
/// has its users. It never changes: an answer that brings only some parts makes a new one (<see cref="With"/>).
/// </summary>
public sealed class WidgetSummary
{
    private readonly IReadOnlyDictionary<WidgetKind, WidgetSection> _parts;

    private WidgetSummary(IReadOnlyDictionary<WidgetKind, WidgetSection> parts) => _parts = parts;

    /// <summary>Null when it was not asked for, or its answer is on its way.</summary>
    public WidgetSection? this[WidgetKind kind] => _parts.GetValueOrDefault(kind);

    public T? Figures<T>(WidgetKind kind) where T : WidgetFigures => this[kind]?.Figures as T;

    public IEnumerable<WidgetKind> Kinds => _parts.Keys;

    public WidgetSummary With(WidgetKind kind, WidgetSection section) => new(new Dictionary<WidgetKind, WidgetSection>(_parts) { [kind] = section });

    /// <summary>The newer answer's parts over these. A part it could not read keeps its last figures; their own time tells how old they are.</summary>
    public WidgetSummary With(WidgetSummary newer)
    {
        var parts = new Dictionary<WidgetKind, WidgetSection>(_parts);
        foreach (var (kind, section) in newer._parts)
            parts[kind] = section.State == SectionState.Failed && parts.TryGetValue(kind, out var before) && before.Figures is not null ? before with { Held = true } : section;
        return new WidgetSummary(parts);
    }

    /// <param name="asked">The parts that were asked for: one that is missing from the answer is one the server does not know</param>
    /// <exception cref="JsonException">The body is not a widget summary</exception>
    public static WidgetSummary Parse(string json, IEnumerable<WidgetKind>? asked = null)
    {
        using var file = JsonDocument.Parse(json);
        if (file.RootElement.ValueKind != JsonValueKind.Object || !file.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new JsonException("The answer has no result");
        return new WidgetSummary((asked ?? Enum.GetValues<WidgetKind>()).Distinct().ToDictionary(k => k, k => Section(result, k)));
    }

    /// <summary>A part that is malformed is one that failed; it never takes the others with it.</summary>
    private static WidgetSection Section(JsonElement result, WidgetKind kind)
    {
        if (!result.TryGetProperty(WidgetAsk.NameOf(kind), out var part)) return WidgetSection.Without(SectionState.NotThere);
        if (part.ValueKind != JsonValueKind.Object) return WidgetSection.Without(SectionState.Failed);
        switch (Optional(part, "state"))
        {
            case "ok":
                try
                {
                    var figures = Read(kind, part);
                    // Nothing is asked for more than once a minute, nor forgotten for a day
                    return WidgetSection.Of(Number(part, "keepS") is { } keep ? figures with { Keep = TimeSpan.FromSeconds(Math.Clamp(keep, 1, 21_600)) } : figures);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentOutOfRangeException) { return WidgetSection.Without(SectionState.Failed); }
            case "forbidden":
                return WidgetSection.Without(SectionState.Forbidden);
            default:
                return WidgetSection.Without(Optional(part, "code") switch
                {
                    "not_configured" => SectionState.NotConfigured,
                    "not_ready" => SectionState.NotReady,
                    _ => SectionState.Failed,
                });
        }
    }

    private static WidgetFigures Read(WidgetKind kind, JsonElement p) => kind switch
    {
        WidgetKind.Users => new UsersFigures(At(p), Count(p, "total"), Days(p))
        {
            Compared = Part(p, "compared", Against), Week = Part(p, "week", Against), Month = Part(p, "month", Against),
            Creators = Part(p, "creators", c => new CreatorCount(Count(c, "total"), Count(c, "needsTier"))),
        },
        WidgetKind.Visits => new VisitsFigures(At(p), Count(p, "total"), Days(p), Keys(p, "sources"))
        {
            Compared = Part(p, "compared", Against), Landing = Keys(p, "landing"), Devices = Keys(p, "devices"),
        },
        WidgetKind.Costs => new CostsFigures(At(p), Month(p), Amount(p, "mtd"), Amount(p, "projected"), Number(p, "budget") is > 0 and var budget ? budget : null, Provenance(p),
            List(p, "daily").Select(d => new DayCost(Day(d), Amount(d, "usd"), Provenance(d), d.TryGetProperty("complete", out var done) && done.ValueKind == JsonValueKind.True)).OrderBy(d => d.Day).ToList(),
            List(p, "vendors").Select(v => new VendorCost(Text(v, "vendor"), Amount(v, "mtd"), Provenance(v))).ToList())
        {
            VendorDays = Maybe(p, "vendorDays").Select(v => new VendorDays(Text(v, "vendor"), v.GetProperty("days").EnumerateArray().Select(d => d.GetDouble()).ToList())).ToList(),
            Products = Maybe(p, "products").Select(v => (Text(v, "id"), Amount(v, "mtd"))).ToList(),
        },
        WidgetKind.Attention => new AttentionFigures(At(p), List(p, "rows").Select(r => new AttentionRow(Text(r, "kind"), Count(r, "count"), r.TryGetProperty("more", out var more) && more.ValueKind == JsonValueKind.True, Time(r, "oldest"), OptionalCount(r, "overdue") ?? 0)).ToList()),
        WidgetKind.Health => new HealthFigures(At(p),
            List(p, "components").Select(c => new HealthComponent(Text(c, "id"), Text(c, "en"), Text(c, "ar"), Health(c), (int?)Number(c, "latencyMs"), Number(c, "uptime"))).ToList(),
            List(p, "incidents").Select(i => new HealthIncident(Text(i, "en"), Text(i, "ar"), Text(i, "status"), Time(i, "startsAt") ?? At(p))).ToList(),
            Number(p, "uptime"), List(p, "daily").Select(d => (Day(d), Number(d, "uptime"))).OrderBy(d => d.Item1).ToList()),
        WidgetKind.Live => new LiveFigures(At(p),
            List(p, "now").Select(s => new LiveNow(Optional(s, "title"), Time(s, "startedAt") ?? At(p), OptionalCount(s, "viewers"), Count(s, "peak"))).ToList(), Count(p, "live"),
            List(p, "next").Select(s => new LiveNext(Text(s, "title"), Time(s, "at") ?? throw new JsonException("at"))).ToList(),
            List(p, "last").Select(s => new LiveLast(Optional(s, "title"), Time(s, "startedAt") ?? At(p), Time(s, "endedAt") ?? At(p), Count(s, "peak"))).ToList()),
        WidgetKind.Playback => new PlaybackFigures(At(p), Playback(p.GetProperty("now")), Playback(p.GetProperty("full")), Playback(p.GetProperty("previous")),
            List(p, "daily").Select(d => new PlaybackDay(Day(d), Count(d, "plays"), Amount(d, "watchMs"), Number(d, "startMs"), Count(d, "errors"), Count(d, "failures"))).OrderBy(d => d.Day).ToList()),
        WidgetKind.Videos => new VideosFigures(At(p), Count(p, "views"), Against(p.GetProperty("compared")), Days(p),
            List(p, "videos").Select(v => new TopVideo(Text(v, "id"), Text(v, "title"), v.TryGetProperty("isShort", out var s) && s.ValueKind == JsonValueKind.True, Count(v, "views"), Against(v.GetProperty("compared")))).ToList()),
        WidgetKind.Content => new ContentFigures(At(p), Count(p, "videos"), Count(p, "shorts"), Count(p, "channels"),
            List(p, "daily").Select(d => new UploadDay(Day(d), Count(d, "videos"), Count(d, "shorts"))).OrderBy(d => d.Day).ToList(), Against(p.GetProperty("compared")),
            Part(p, "storage", s => new StorageFigures(Amount(s, "bytes"), Count(s, "objects"), List(s, "daily").Select(d => (Day(d), Amount(d, "bytes"))).OrderBy(d => d.Item1).ToList()))),
        WidgetKind.Jobs => new JobsFigures(At(p), Count(p, "running"), Count(p, "queued"), Count(p, "waiting"), Count(p, "failed"), Time(p, "oldestQueuedAt"), Count(p, "succeeded"), Count(p, "failedRuns"),
            List(p, "hours").Select(h => new JobHour(Time(h, "at") ?? throw new JsonException("at"), Count(h, "succeeded"), Count(h, "failed"))).OrderBy(h => h.At).ToList(),
            List(p, "pipelines").Select(l => new JobPipeline(Text(l, "id"), Count(l, "running"), Count(l, "queued"), Count(l, "waiting"), Count(l, "failed"))).ToList(),
            List(p, "active").Select(a => new JobActive(Text(a, "pipeline"), Number(a, "progress") is { } n ? Math.Clamp(n, 0, 100) : null, Time(a, "startedAt"))).ToList()),
        WidgetKind.Cloud => new CloudFigures(At(p), Month(p),
            List(p, "meters").Select(m => new CloudMeter(Text(m, "key"), Text(m, "unit"), Amount(m, "used"), Amount(m, "included"), Text(m, "period"), Provenance(m))).Where(m => m.Included > 0).OrderByDescending(m => m.Share).ToList()),
        WidgetKind.Newsletter => new NewsletterFigures(At(p), Count(p, "total"), Count(p.GetProperty("languages"), "en"), Count(p.GetProperty("languages"), "ar"), Days(p), Against(p.GetProperty("compared")), Count(p, "left"), Time(p, "lastSentAt")),
        _ => throw new JsonException(kind.ToString()),
    };

    private static Compared Against(JsonElement e) => new(Count(e, "count"), Count(e, "previous"));
    private static PlaybackSum Playback(JsonElement e) => new(Count(e, "plays"), Amount(e, "watchMs"), Number(e, "startMs"), Number(e, "buffering"), Count(e, "errors"), Count(e, "failures"));

    private static T? Part<T>(JsonElement e, string name, Func<JsonElement, T> read) where T : class =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? read(v) : null;

    private static string? Optional(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string Text(JsonElement e, string name) => Optional(e, name) is { Length: > 0 } text ? text : throw new JsonException(name);
    private static long Count(JsonElement e, string name) => Whole(Amount(e, name));
    private static long? OptionalCount(JsonElement e, string name) => Number(e, name) is { } n ? Whole(n) : null;
    private static long Whole(double n) => (long)Math.Max(0, Math.Round(n));
    private static double Amount(JsonElement e, string name) => e.GetProperty(name).GetDouble() is var n && double.IsFinite(n) ? n : throw new JsonException(name);
    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.GetDouble() is var n && double.IsFinite(n) ? n : null;
    private static DateTimeOffset At(JsonElement e) => Time(e, "asOf") ?? throw new JsonException("asOf");
    private static DateOnly Day(JsonElement e) => DateOnly.ParseExact(Text(e, "day"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly Month(JsonElement e) => DateOnly.ParseExact(Text(e, "month") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static IEnumerable<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray();
    private static IEnumerable<JsonElement> Maybe(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
    private static List<DayCount> Days(JsonElement e) => List(e, "daily").Select(d => new DayCount(Day(d), Count(d, "count"))).OrderBy(d => d.Day).ToList();

    /// <summary>"source" is what the first version of the answer called the key of its sources.</summary>
    private static List<KeyCount> Keys(JsonElement e, string name) =>
        Maybe(e, name).Select(s => new KeyCount(Optional(s, "key") ?? Text(s, "source"), Count(s, "count"))).Where(s => s.Count > 0).ToList();

    /// <summary>An ISO time, or milliseconds since 1970: the server has both.</summary>
    private static DateTimeOffset? Time(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeMilliseconds((long)v.GetDouble())
        : v.ValueKind == JsonValueKind.String ? DateTimeOffset.Parse(v.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        : null;

    /// <summary>A state this app does not know is never shown as well.</summary>
    private static HealthState Health(JsonElement e) => Optional(e, "state") switch
    {
        "operational" => HealthState.Operational,
        "maintenance" => HealthState.Maintenance,
        "partial" => HealthState.Partial,
        "major" => HealthState.Major,
        _ => HealthState.Degraded,
    };

    private static CostProvenance Provenance(JsonElement e) => Optional(e, "provenance") switch
    {
        "final" => CostProvenance.Final,
        "measured" => CostProvenance.Measured,
        "no_access" => CostProvenance.NoAccess,
        // A label this app does not know is never shown as surer than it is
        _ => CostProvenance.Estimate,
    };
}
