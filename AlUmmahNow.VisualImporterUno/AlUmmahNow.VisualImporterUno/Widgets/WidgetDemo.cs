using System.Globalization;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// Made-up answers of <c>GET /api/widgets/summary</c> for review frames and the demo mode (<c>TOOLS_DEMO=1</c>); nothing here
/// comes from a server. <c>TOOLS_DEMO_WIDGETS</c> picks the state: <c>ok</c> (the default), <c>over</c> (past the budget, a part
/// of the site down, jobs failed), <c>quiet</c> (nothing on air, nothing waiting), <c>empty</c>, <c>forbidden</c> (no costs and no
/// usage), <c>failed</c>, <c>missing</c> (an older server), <c>offline</c>, <c>loading</c>.
/// </summary>
internal static class WidgetDemo
{
    public static string State => Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGETS") is { Length: > 0 } state ? state : "ok";

    /// <summary>What this computer imports in the demo.</summary>
    public static LocalImports Imports(string state) => state switch { "ok" => new LocalImports(3, 0), "over" => new LocalImports(2, 1), _ => LocalImports.None };

    private static readonly (string Id, string En, string Ar)[] Titles =
    [
        ("demo-1", "The night journey, told for families", "رحلة الإسراء كما تُروى للعائلة"),
        ("demo-2", "Surah Ar-Rahman, Makkah", "سورة الرحمن من مكة المكرمة"),
        ("demo-3", "Inside the old city of Fez", "في أزقة فاس القديمة"),
        ("demo-4", "Friday from Istanbul", "الجمعة من إسطنبول"),
        ("demo-5", "Baking bread for a village", "خبز لقرية كاملة"),
        ("demo-6", "After Fajr: a quiet hour", "بعد الفجر: ساعة هادئة"),
        ("demo-7", "Building the well, week three", "حفر البئر، الأسبوع الثالث"),
    ];

    private static string Title(int i) => Loc.IsArabic ? Titles[i].Ar : Titles[i].En;

    /// <param name="query">The address's own, for the periods asked for</param>
    public static string Summary(string state, DateTimeOffset now, string? query = null)
    {
        var utc = now.ToUniversalTime();
        var today = DateOnly.FromDateTime(utc.UtcDateTime);
        string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string At(double minutesAgo) => utc.AddMinutes(-minutesAgo).ToString("O", CultureInfo.InvariantCulture);
        int Asked(WidgetKind kind)
        {
            var name = kind.ToString().ToLowerInvariant() + "=";
            var part = (query ?? "").TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith(name, StringComparison.Ordinal));
            return part is not null && int.TryParse(part[name.Length..], out var days) && WidgetAsk.Periods.Contains(days) ? days : WidgetAsk.UsualDays(kind);
        }
        var (empty, over, quiet) = (state == "empty", state == "over", state is "quiet" or "empty");
        // The same days every time, counted from the last one so a longer period only adds days: a weekly wave, a slow rise, and unevenness
        const double part = 0.62;
        double Wave(int ago, double noise, int seed)
        {
            var i = 200 - ago;
            var chance = Math.Sin(i * 127.1 + seed * 311.7) * 43758.5453;
            return Math.Max(0.05, 1 + 0.16 * Math.Sin((i + seed) * 2 * Math.PI / 7) + noise * 2 * (chance - Math.Floor(chance) - 0.5) - 0.006 * ago) * (ago == 0 ? part : 1);
        }
        long Count(double usual, double noise, int seed, int ago) => empty ? 0 : (long)Math.Round(usual * Wave(ago, noise, seed));
        (string Day, long Count)[] Days(int days, double usual, double noise, int seed) =>
            Enumerable.Range(0, days).Select(i => days - 1 - i).Select(ago => (Day(today.AddDays(-ago)), Count(usual, noise, seed, ago))).ToArray();
        long Sum(int from, int days, double usual, double noise, int seed) => Enumerable.Range(from, days).Sum(ago => Count(usual, noise, seed, ago));
        object Pair(int days, double usual, double noise, int seed) => new { count = Sum(1, days, usual, noise, seed), previous = Sum(1 + days, days, usual, noise, seed) };
        object Daily((string Day, long Count)[] days) => days.Select(d => new { day = d.Day, count = d.Count }).ToArray();
        object Keys(long of, params (string Key, double Part)[] parts) => parts.Select(p => new { key = p.Key, count = (long)(of * p.Part) }).ToArray();

        var (fresh, slow) = (new { at = At(0.4), keep = 50 }, new { at = At(18), keep = 600 });
        var result = new Dictionary<string, object>();

        var days = Asked(WidgetKind.Users);
        result["users"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, total = empty ? 0 : 12486, daily = Daily(Days(days, 46, 0.24, 1)), compared = Pair(days, 46, 0.24, 1),
            week = Pair(7, 46, 0.24, 1), month = Pair(30, 46, 0.24, 1), creators = new { total = empty ? 0 : 214, needsTier = empty ? 0 : 6 },
        };

        days = Asked(WidgetKind.Visits);
        var visits = Days(days, 2850, 0.13, 2);
        var total = visits.Sum(v => v.Count);
        result["visits"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, total, daily = Daily(visits), compared = Pair(days, 2850, 0.13, 2),
            sources = Keys(total, ("search:google", 0.37), ("search:bing", 0.05), ("social:x", 0.09), ("social:telegram", 0.12), ("direct", 0.22), ("platform", 0.10), ("site", 0.05)),
            landing = Keys(total, ("watch", 0.46), ("home", 0.21), ("shorts", 0.14), ("channel", 0.09), ("search", 0.05), ("other", 0.05)),
            devices = Keys(total, ("phone", 0.64), ("desktop", 0.29), ("tablet", 0.07)),
        };

        var dear = over ? 3.1 : 1;
        var costs = Enumerable.Range(1, today.Day).Select(d => new { day = Day(new DateOnly(today.Year, today.Month, d)), usd = Math.Round((d == 1 ? 21.4 : 8.6 * Wave(today.Day - d, 0.3, 3)) * dear, 2), provenance = d < today.Day - 2 ? "measured" : "estimate", complete = d < today.Day }).ToArray();
        var mtd = Math.Round(costs.Sum(c => c.usd), 2);
        (string Id, double Part, string Sure)[] vendors = [("cloudflare", 0.52, "measured"), ("bunny", 0.27, "measured"), ("fixed", 0.13, "final"), ("deepl", 0.06, "estimate"), ("resend", 0.02, "estimate")];
        result["costs"] = new
        {
            state = "ok", asOf = slow.at, keepS = slow.keep, month = Day(today)[..7], mtd,
            projected = Math.Round(mtd + (DateTime.DaysInMonth(today.Year, today.Month) - today.Day + 0.4) * 9.6 * dear, 2), budget = 500, provenance = "estimate", daily = costs,
            vendors = vendors.Select(v => new { vendor = v.Id, mtd = Math.Round(mtd * v.Part, 2), provenance = v.Sure }).ToArray(),
            vendorDays = vendors.Select(v => new { vendor = v.Id, days = costs.Select(c => Math.Round(c.usd * v.Part, 2)).ToArray() }).ToArray(),
            products = new[] { ("workers", 0.17), ("durable_objects", 0.12), ("r2", 0.09), ("containers", 0.07), ("d1", 0.04), ("workers_ai", 0.03) }.Select(p => new { id = p.Item1, mtd = Math.Round(mtd * p.Item2, 2) }).ToArray(),
        };

        object Waits(string kind, long count, double hours, long overdue = 0) => new { kind, count, more = false, oldest = At(hours * 60), overdue };
        result["attention"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep,
            rows = quiet ? [] : new[] { Waits("reviews", 4, 53, 2), Waits("errors", over ? 41 : 7, 30), Waits("contact", 12, 21), Waits("reports", 3, 16), Waits("tiers", 6, 90), Waits("jobs", over ? 5 : 2, 4.5), Waits("signals", 9, 9), Waits("approvals", 1, 2) },
        };

        (string Id, string En, string Ar, int Ms)[] components =
        [
            ("web", "Website", "الموقع", 142), ("api", "Videos API", "واجهة المرئيات", 58), ("auth", "Sign-in", "تسجيل الدخول", 74), ("admin", "Admin", "الإدارة", 131), ("studio", "Studio", "الاستوديو", 120),
            ("playback", "Playback", "التشغيل", 36), ("uploads", "Uploads", "الرفع", 88), ("live", "Live streams", "البث المباشر", 95), ("search", "Search", "البحث", 41), ("captions", "Captions", "الترجمات", 63),
            ("email", "Email", "البريد", 210), ("notifications", "Notifications", "الإشعارات", 49), ("jobs", "Background jobs", "المهام", 0), ("images", "Pictures", "الصور", 29), ("status", "Status page", "صفحة الحالة", 52),
        ];
        double? Uptime(int ago) => ago > 81 ? null : ago is 12 ? 0.9931 : ago is 37 ? 0.962 : ago is 0 && over ? 0.971 : 1;
        result["health"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, uptime = over ? 0.9991 : 0.99946,
            components = components.Select((c, i) => new { id = c.Id, en = c.En, ar = c.Ar, state = over && c.Id == "live" ? "major" : over && c.Id == "captions" ? "degraded" : "operational", latencyMs = c.Ms == 0 ? (int?)null : c.Ms, uptime = 1 - i % 5 * 0.00031 }).ToArray(),
            incidents = over ? new[] { new { en = "Live streams do not start", ar = "البث المباشر لا يبدأ", status = "investigating", startsAt = At(34) } } : [],
            daily = Enumerable.Range(0, 90).Select(i => 89 - i).Select(ago => new { day = Day(today.AddDays(-ago)), uptime = Uptime(ago) }).ToArray(),
        };

        result["live"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, live = quiet ? 0 : 3,
            now = quiet ? [] : new[]
            {
                new { title = (string?)Title(3), startedAt = At(134), viewers = (int?)1284, peak = 1613 },
                new { title = (string?)Title(5), startedAt = At(47), viewers = (int?)312, peak = 340 },
                new { title = (string?)null, startedAt = At(9), viewers = (int?)4, peak = 5 },
            },
            next = empty ? [] : new[] { new { title = Title(1), at = At(-300) }, new { title = Title(6), at = At(-60 * 27) } },
            last = empty ? [] : new[]
            {
                new { title = (string?)Title(2), startedAt = At(60 * 26), endedAt = At(60 * 24.4), peak = 906 },
                new { title = (string?)Title(4), startedAt = At(60 * 51), endedAt = At(60 * 50), peak = 233 },
            },
        };

        days = Asked(WidgetKind.Playback);
        object Played(int from, double better) => new
        {
            plays = Sum(from, days, 9400, 0.15, 5), watchMs = Sum(from, days, 9400, 0.15, 5) * 262_000d, startMs = empty ? (double?)null : 1180 * better,
            buffering = empty ? (double?)null : 0.0042 * better, errors = Sum(from, days, 21 * better, 0.5, 6), failures = Sum(from, days, 9 * better, 0.5, 7),
        };
        result["playback"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, now = Played(0, 1), full = Played(1, 1), previous = Played(1 + days, 1.17),
            daily = Enumerable.Range(0, days).Select(i => days - 1 - i).Select(ago => new
            {
                day = Day(today.AddDays(-ago)), plays = Count(9400, 0.15, 5, ago), watchMs = Count(9400, 0.15, 5, ago) * 262_000d, startMs = empty ? (double?)null : 1180 * (1 + 0.1 * Math.Sin(ago)),
                errors = Count(21, 0.5, 6, ago), failures = Count(9, 0.5, 7, ago),
            }).ToArray(),
        };

        days = Asked(WidgetKind.Videos);
        var views = Days(days, 14200, 0.12, 8);
        (int Title, double Part, double Before)[] top = [(1, 0.118, 0.094), (3, 0.081, 0.089), (0, 0.064, 0), (2, 0.047, 0.031), (4, 0.033, 0.035)];
        result["videos"] = new
        {
            state = "ok", asOf = slow.at, keepS = 3600, views = views.Sum(v => v.Count), compared = Pair(days, 14200, 0.12, 8), daily = Daily(views),
            videos = empty ? [] : top.Select(t => new { id = Titles[t.Title].Id, title = Title(t.Title), isShort = false, views = (long)(views.Sum(v => v.Count) * t.Part), compared = new { count = (long)(views.Sum(v => v.Count) * t.Part * 0.95), previous = (long)(views.Sum(v => v.Count) * t.Before) } }).ToArray(),
        };

        days = Asked(WidgetKind.Content);
        result["content"] = new
        {
            state = "ok", asOf = slow.at, keepS = 3600, videos = empty ? 0 : 8412, shorts = empty ? 0 : 3170, channels = empty ? 0 : 268, compared = new { count = Sum(1, days, 21, 0.5, 9) + Sum(1, days, 9, 0.6, 10), previous = Sum(1 + days, days, 21, 0.5, 9) + Sum(1 + days, days, 9, 0.6, 10) },
            daily = Enumerable.Range(0, days).Select(i => days - 1 - i).Select(ago => new { day = Day(today.AddDays(-ago)), videos = Count(21, 0.5, 9, ago), shorts = Count(9, 0.6, 10, ago) }).ToArray(),
            storage = empty ? null : new { bytes = 41.7e12, objects = 1_904_220, daily = Enumerable.Range(0, 30).Select(i => 29 - i).Select(ago => new { day = Day(today.AddDays(-ago)), bytes = 41.7e12 - ago * 0.09e12 }).ToArray() },
        };

        var hours = Enumerable.Range(0, 24).Select(i => 23 - i).Select(ago => new { at = utc.AddMinutes(-utc.Minute).AddHours(-ago).ToString("yyyy-MM-ddTHH:00:00Z", CultureInfo.InvariantCulture), succeeded = Count(58, 0.45, 11, ago), failed = empty ? 0 : ago is 5 or 6 ? 4 : over && ago < 3 ? 11 : 0 }).ToArray();
        result["jobs"] = new
        {
            state = "ok", asOf = fresh.at, keepS = fresh.keep, running = quiet ? 0 : 4, queued = quiet ? 0 : 27, waiting = quiet ? 0 : 3, failed = quiet ? 0 : over ? 5 : 2, oldestQueuedAt = At(11), hours,
            succeeded = hours.Sum(h => h.succeeded), failedRuns = hours.Sum(h => h.failed),
            pipelines = quiet ? [] : new[] { ("media", 2, 14, 1, 1), ("captions", 1, 9, 2, 0), ("imports", 1, 3, 0, 1), ("mail", 0, 1, 0, 0) }.Select(p => new { id = p.Item1, running = p.Item2, queued = p.Item3, waiting = p.Item4, failed = p.Item5 }).ToArray(),
            active = quiet ? [] : new[] { ("media", (double?)72), ("media", 18), ("captions", 41), ("imports", null) }.Select(a => new { pipeline = a.Item1, progress = a.Item2, startedAt = At(6) }).ToArray(),
        };

        object Uses(string key, string unit, double used, double included, string period = "month") => new { key, unit, used, included, period, provenance = "measured" };
        result["cloud"] = new
        {
            state = "ok", asOf = slow.at, keepS = slow.keep, month = Day(today)[..7],
            meters = empty ? [] : new[]
            {
                Uses("workers_requests", "count", 8.31e6, 1e7), Uses("queues_operations", "count", 6.4e5, 1e6), Uses("do_requests", "count", over ? 1.31e6 : 5.9e5, 1e6), Uses("workers_cpu_ms", "ms", 1.24e7, 3e7),
                Uses("kv_writes", "count", 3.7e5, 1e6), Uses("workers_ai_neurons", "neurons", 3300, 10000, "day"), Uses("kv_reads", "count", 2.9e6, 1e7), Uses("logs_events", "count", 5.2e6, 2e7), Uses("d1_storage_gb", "gb", 1.1, 5),
                Uses("containers_vcpu_s", "vcpu_s", 4100, 22500), Uses("r2_class_a", "count", 1.4e5, 1e6), Uses("d1_rows_written", "count", 6.1e6, 5e7), Uses("r2_class_b", "count", 9.2e5, 1e7), Uses("do_gb_seconds", "gb_s", 27000, 400000), Uses("d1_rows_read", "count", 1.2e9, 2.5e10),
                Uses("kv_deletes", "count", 4100, 1e6),
            },
        };

        days = Asked(WidgetKind.Newsletter);
        result["newsletter"] = new
        {
            state = "ok", asOf = slow.at, keepS = 3600, total = empty ? 0 : 3264, languages = new { en = empty ? 0 : 1910, ar = empty ? 0 : 1354 }, daily = Daily(Days(days, 14, 0.5, 12)),
            compared = Pair(days, 14, 0.5, 12), left = empty ? 0 : 11, lastSentAt = empty ? null : At(60 * 24 * 4),
        };

        if (state == "forbidden") result["costs"] = result["cloud"] = new { state = "forbidden" };
        if (state == "failed") foreach (var key in result.Keys.ToList()) result[key] = new { state = "unavailable", code = "failed" };
        return JsonSerializer.Serialize(new { success = true, result });
    }

    private static readonly Dictionary<string, SKImage> Drawn = [];

    /// <summary>Pictures for the made-up videos: drawn here, so they are ours to publish.</summary>
    public static SKImage? Picture(string id)
    {
        lock (Drawn)
        {
            if (Drawn.TryGetValue(id, out var known)) return known;
            var index = Array.FindIndex(Titles, t => t.Id == id);
            return index < 0 ? null : Drawn[id] = Scene(index);
        }
    }

    private static SKImage Scene(int index)
    {
        const int width = 320, height = 180;
        (uint Sky, uint Low, uint Ground)[] lights =
            [(0xFF101A3A, 0xFF5B4A78, 0xFF0B1020), (0xFF123B46, 0xFFE0B36A, 0xFF0A2028), (0xFF8FC1D8, 0xFFF4DDB6, 0xFFB5713F), (0xFF2A4B7C, 0xFFF0A56B, 0xFF1B2A44), (0xFF6B3D22, 0xFFF2C27C, 0xFF3A1F12), (0xFF1C2C4C, 0xFFE7A58B, 0xFF131C30), (0xFF79B0C4, 0xFFEBD9A8, 0xFF6D7F45)];
        var (sky, low, ground) = lights[index % lights.Length];
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        using (var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, height * 0.8f), [new SKColor(sky), new SKColor(low)], SKShaderTileMode.Clamp) }) canvas.DrawRect(0, 0, width, height, paint);
        using (var sun = new SKPaint { IsAntialias = true, Color = new SKColor(0xFF, 0xF3, 0xD6, 220) }) canvas.DrawCircle(60 + index * 37 % 200, 46 + index * 13 % 40, 14, sun);
        using var stone = new SKPaint { IsAntialias = true, Color = new SKColor(ground) };
        // A dome and its minarets, or hills
        if (index % 2 == 1)
        {
            canvas.DrawCircle(170, 128, 44, stone);
            canvas.DrawRect(110, 124, 120, 60, stone);
            foreach (var x in new[] { 84f, 246f })
            {
                canvas.DrawRect(x, 58, 12, 130, stone);
                canvas.DrawCircle(x + 6, 56, 8, stone);
            }
            canvas.DrawRect(0, 156, width, 30, stone);
        }
        else
        {
            using var hills = new SKPath();
            hills.MoveTo(0, height);
            for (var x = 0; x <= width; x += 4) hills.LineTo(x, 128 - 22 * MathF.Sin(x / 46f + index) - 9 * MathF.Sin(x / 19f + index * 2));
            hills.LineTo(width, height);
            hills.Close();
            canvas.DrawPath(hills, stone);
        }
        return surface.Snapshot();
    }
}
