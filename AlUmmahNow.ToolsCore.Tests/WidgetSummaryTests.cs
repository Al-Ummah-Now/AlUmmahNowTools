using System.Globalization;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Widgets;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Made-up answers of GET /api/widgets/summary, in the shape AlUmmahNow's admin-api gives.</summary>
internal static class WidgetJson
{
    public const string Forbidden = "{\"state\":\"forbidden\"}";
    public static string Unavailable(string code) => $"{{\"state\":\"unavailable\",\"code\":\"{code}\"}}";

    public static string Days(int count, Func<int, long> value) => "[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
        $"{{\"day\":\"{new DateOnly(2026, 11, 24).AddDays(i):yyyy-MM-dd}\",\"count\":{value(i)}}}")) + "]";

    private static string Ok(int? keep) => "\"state\":\"ok\",\"asOf\":\"2026-12-23T12:00:00Z\"" + (keep is null ? "" : $",\"keepS\":{keep}");

    public static string Users(long total = 1200, int? keep = null) =>
        $"{{{Ok(keep)},\"total\":{total},\"daily\":{Days(30, i => i < 22 ? 10 : 20)}}}";

    public static string Visits(string sources = "[{\"source\":\"search:google\",\"count\":60},{\"source\":\"direct\",\"count\":40}]", int? keep = null) =>
        $"{{{Ok(keep)},\"total\":100,\"daily\":{Days(30, _ => 3)},\"sources\":{sources}}}";

    public static string Costs(string budget = "500", string provenance = "estimate", int? keep = null) =>
        "{" + Ok(keep) + ",\"month\":\"2026-12\",\"mtd\":30.5,\"projected\":61,\"budget\":" + budget + ",\"provenance\":\"" + provenance + "\"," +
        "\"daily\":[{\"day\":\"2026-12-02\",\"usd\":10.5,\"provenance\":\"estimate\",\"complete\":false},{\"day\":\"2026-12-01\",\"usd\":20,\"provenance\":\"final\",\"complete\":true}]," +
        "\"vendors\":[{\"vendor\":\"cloudflare\",\"mtd\":30,\"provenance\":\"measured\"},{\"vendor\":\"deepl\",\"mtd\":0,\"provenance\":\"no_access\"}]}";

    public static string Of(string? users = null, string? visits = null, string? costs = null) =>
        $"{{\"success\":true,\"result\":{{\"users\":{users ?? Users()},\"visits\":{visits ?? Visits()},\"costs\":{costs ?? Costs()}}}}}";
}

internal static class WidgetParts
{
    public static UsersFigures Users(this WidgetSummary summary) => summary.Figures<UsersFigures>(WidgetKind.Users)!;
    public static VisitsFigures Visits(this WidgetSummary summary) => summary.Figures<VisitsFigures>(WidgetKind.Visits)!;
    public static CostsFigures Costs(this WidgetSummary summary) => summary.Figures<CostsFigures>(WidgetKind.Costs)!;
}

public class WidgetSummaryTests
{
    [Fact]
    public void Reads_the_three_parts()
    {
        var summary = WidgetSummary.Parse(WidgetJson.Of());

        Assert.Equal(1200, summary.Users().Total);
        Assert.Equal(30, summary.Users().Daily.Count);
        Assert.Equal(new KeyCount("search:google", 60), summary.Visits().Sources[0]);
        var costs = summary.Costs();
        Assert.Equal((new DateOnly(2026, 12, 1), 30.5, 61, 500), (costs.Month, costs.MonthToDate, costs.Projected, costs.Budget!.Value));
        Assert.Equal(CostProvenance.Estimate, costs.Provenance);
        // Oldest first, whatever order they came in
        Assert.Equal([new DayCost(new DateOnly(2026, 12, 1), 20, CostProvenance.Final, true), new DayCost(new DateOnly(2026, 12, 2), 10.5, CostProvenance.Estimate, false)], costs.Daily);
        Assert.Equal(CostProvenance.NoAccess, costs.Vendors[1].Provenance);
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero), costs.AsOf);
    }

    [Theory]
    [InlineData("not_configured", SectionState.NotConfigured)]
    [InlineData("not_ready", SectionState.NotReady)]
    [InlineData("failed", SectionState.Failed)]
    [InlineData("something_new", SectionState.Failed)]
    public void A_part_without_figures_says_why_and_leaves_the_others(string code, SectionState expected)
    {
        var summary = WidgetSummary.Parse(WidgetJson.Of(visits: WidgetJson.Unavailable(code), costs: WidgetJson.Forbidden));

        Assert.Equal((expected, (WidgetFigures?)null), (summary[WidgetKind.Visits]!.State, summary[WidgetKind.Visits]!.Figures));
        Assert.Equal((SectionState.Forbidden, (WidgetFigures?)null), (summary[WidgetKind.Costs]!.State, summary[WidgetKind.Costs]!.Figures));
        Assert.Equal(SectionState.Ok, summary[WidgetKind.Users]!.State);
    }

    [Theory]
    [InlineData("{\"state\":\"ok\"}")]
    [InlineData("{\"state\":\"ok\",\"asOf\":\"yesterday\",\"total\":1,\"daily\":[]}")]
    [InlineData("{\"state\":\"ok\",\"asOf\":\"2026-12-23T12:00:00Z\",\"total\":\"many\",\"daily\":[]}")]
    [InlineData("{\"state\":\"ok\",\"asOf\":\"2026-12-23T12:00:00Z\",\"total\":1,\"daily\":7}")]
    [InlineData("{\"state\":\"ok\",\"asOf\":\"2026-12-23T12:00:00Z\",\"total\":1,\"daily\":[3]}")]
    [InlineData("null")]
    public void A_malformed_part_is_one_that_failed(string users)
    {
        var summary = WidgetSummary.Parse(WidgetJson.Of(users: users));

        Assert.Equal((SectionState.Failed, (WidgetFigures?)null), (summary[WidgetKind.Users]!.State, summary[WidgetKind.Users]!.Figures));
        Assert.Equal(SectionState.Ok, summary[WidgetKind.Costs]!.State);
    }

    /// <summary>The names and shapes are the server's own (admin-api test/widgets-board.test.ts).</summary>
    [Fact]
    public void Reads_the_parts_an_app_names()
    {
        var summary = WidgetSummary.Parse("""
            {"success":true,"result":{
            "users":{"state":"ok","asOf":"2026-12-23T12:00:00Z","keepS":50,"days":7,"total":10,"daily":[{"day":"2026-12-23","count":2}],"compared":{"count":8,"previous":5},"week":{"count":4,"previous":2},"month":{"count":9,"previous":0},"creators":{"total":3,"needsTier":1}},
            "visits":{"state":"ok","asOf":"2026-12-23T12:00:00Z","total":7,"compared":{"count":7,"previous":14},"daily":[],"sources":[{"key":"direct","count":7}],"landing":[{"key":"home","count":7}],"devices":[{"key":"phone","count":7},{"key":"tv","count":0}]},
            "costs":{"state":"ok","asOf":"2026-12-23T11:00:00Z","keepS":600,"month":"2026-12","mtd":3,"projected":4,"budget":null,"provenance":"measured","daily":[{"day":"2026-12-01","usd":3,"provenance":"final","complete":true}],"vendors":[],"vendorDays":[{"vendor":"bunny","days":[3]}],"products":[{"id":"d1","mtd":1.5}]},
            "cloud":{"state":"ok","asOf":"2026-12-23T11:00:00Z","month":"2026-12","meters":[{"key":"kv_reads","unit":"count","used":5,"included":10,"period":"month","provenance":"measured","account":"new"},{"key":"d1_rows_read","unit":"count","used":9,"included":10,"period":"month","provenance":"measured","account":"new"}]},
            "attention":{"state":"ok","asOf":"2026-12-23T12:00:00Z","rows":[{"kind":"reports","count":1000,"more":true,"oldest":"2026-12-20T12:00:00Z"},{"kind":"reviews","count":2,"oldest":null,"overdue":1}]},
            "health":{"state":"ok","asOf":"2026-12-23T12:00:00Z","components":[{"id":"api","en":"API","ar":"الواجهة","state":"operational","since":null,"latencyMs":120,"uptime":0.999},{"id":"x","en":"X","ar":"س","state":"on_fire","latencyMs":null,"uptime":null}],"incidents":[{"kind":"incident","en":"Slow","ar":"بطء","impact":"degraded","status":"monitoring","startsAt":"2026-12-23T10:00:00Z"}],"uptime":0.99,"daily":[{"day":"2026-12-22","uptime":null},{"day":"2026-12-23","uptime":1}]},
            "live":{"state":"ok","asOf":"2026-12-23T12:00:00Z","now":[{"title":null,"startedAt":1798027200000,"viewers":null,"peak":8}],"live":1,"next":[{"title":"Friday","at":1798113600000}],"last":[{"title":"Last","startedAt":1797940800000,"endedAt":1797944400000,"peak":30}]},
            "playback":{"state":"ok","asOf":"2026-12-23T12:00:00Z","now":{"plays":5,"watchMs":60000,"startMs":800,"buffering":0.01,"errors":1,"failures":0},"full":{"plays":3,"watchMs":9,"startMs":700,"buffering":0,"errors":0,"failures":0},"previous":{"plays":4,"watchMs":1,"startMs":null,"buffering":null,"errors":0,"failures":0},"daily":[{"day":"2026-12-23","plays":5,"watchMs":60000,"startMs":null,"errors":1,"failures":0}]},
            "videos":{"state":"ok","asOf":"2026-12-23T12:00:00Z","views":50,"compared":{"count":45,"previous":40},"daily":[],"videos":[{"id":"v1","title":"One","isShort":true,"views":30,"compared":{"count":20,"previous":10}}]},
            "content":{"state":"ok","asOf":"2026-12-23T12:00:00Z","videos":5,"shorts":6,"channels":7,"daily":[{"day":"2026-12-23","videos":1,"shorts":2}],"compared":{"count":4,"previous":3},"storage":{"bytes":9e12,"objects":4,"day":"2026-12-23","daily":[{"day":"2026-12-23","bytes":9e12}]}},
            "jobs":{"state":"ok","asOf":"2026-12-23T12:00:00Z","running":1,"queued":2,"waiting":3,"failed":4,"oldestQueuedAt":null,"succeeded":5,"failedRuns":6,"hours":[{"at":"2026-12-23T11:00:00Z","succeeded":1,"failed":0}],"pipelines":[{"id":"media","running":1,"queued":2,"waiting":3,"failed":4}],"active":[{"pipeline":"media","progress":140,"startedAt":null}]},
            "newsletter":{"state":"ok","asOf":"2026-12-23T12:00:00Z","keepS":3600,"total":9,"languages":{"en":4,"ar":5},"daily":[],"compared":{"count":2,"previous":1},"left":2,"lastSentAt":null}
            }}
            """);

        Assert.All(Enum.GetValues<WidgetKind>(), k => Assert.Equal(SectionState.Ok, summary[k]!.State));
        Assert.True(summary.Users() is { Compared: { Count: 8, Previous: 5 }, Week.Percent: 100, Month.Percent: null, Creators: { Total: 3, NeedsTier: 1 } });
        Assert.Equal([new KeyCount("phone", 7)], summary.Visits().Devices);
        Assert.Equal((TimeSpan.FromMinutes(10), 1.5, 3d), (summary.Costs().Keep, summary.Costs().Products[0].Usd, summary.Costs().VendorDays[0].Days[0]));
        // The fullest first, whatever order they came in
        Assert.Equal(["d1_rows_read", "kv_reads"], summary.Figures<CloudFigures>(WidgetKind.Cloud)!.Meters.Select(m => m.Key));
        Assert.True(summary.Figures<AttentionFigures>(WidgetKind.Attention)!.Rows is [{ More: true, Overdue: 0, Oldest: not null }, { More: false, Overdue: 1, Oldest: null }]);
        // A state it does not know is not shown as well
        Assert.True(summary.Figures<HealthFigures>(WidgetKind.Health) is { Components: [{ State: HealthState.Operational, LatencyMs: 120 }, { State: HealthState.Degraded, Uptime: null }], Daily: [{ Uptime: null }, { Uptime: 1d }] });
        Assert.True(summary.Figures<LiveFigures>(WidgetKind.Live) is { Now: [{ Title: null, Viewers: null, Peak: 8 }], Next: [{ Title: "Friday" }], Last: [{ Peak: 30 }] });
        Assert.Equal(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero), summary.Figures<LiveFigures>(WidgetKind.Live)!.Now[0].StartedAt);
        Assert.True(summary.Figures<PlaybackFigures>(WidgetKind.Playback) is { Now.StartMs: 800d, Full.Plays: 3, Previous.StartMs: null, Daily: [{ StartMs: null }] });
        Assert.True(summary.Figures<VideosFigures>(WidgetKind.Videos)!.Videos is [{ Id: "v1", IsShort: true }]);
        Assert.Equal(9e12, summary.Figures<ContentFigures>(WidgetKind.Content)!.Storage!.Bytes);
        Assert.Equal(100d, summary.Figures<JobsFigures>(WidgetKind.Jobs)!.Active[0].Progress);
        Assert.True(summary.Figures<NewsletterFigures>(WidgetKind.Newsletter) is { English: 4, Arabic: 5, Left: 2, LastSentAt: null });
    }

    [Fact]
    public void A_server_older_than_the_app_is_told_from_one_that_failed()
    {
        var summary = WidgetSummary.Parse(WidgetJson.Of(), [WidgetKind.Users, WidgetKind.Live]);

        Assert.Equal((SectionState.Ok, SectionState.NotThere), (summary[WidgetKind.Users]!.State, summary[WidgetKind.Live]!.State));
        Assert.Null(summary[WidgetKind.Costs]);
    }

    [Fact]
    public void Only_a_period_there_is_goes_into_the_address() =>
        Assert.Equal("users=90&visits=7&costs=1&attention=1&videos=7",
            WidgetAsk.Query([new(WidgetKind.Videos, 7), new(WidgetKind.Attention, 90), new(WidgetKind.Users, 90), new(WidgetKind.Costs, 30), new(WidgetKind.Visits, 7)]));

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"success\":true}")]
    [InlineData("<html>")]
    public void Anything_else_is_refused(string body) => Assert.ThrowsAny<JsonException>(() => WidgetSummary.Parse(body));

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    public void No_budget_is_not_a_budget_of_nothing(string budget) =>
        Assert.Null(WidgetSummary.Parse(WidgetJson.Of(costs: WidgetJson.Costs(budget))).Costs().Budget);

    [Fact]
    public void A_label_this_app_does_not_know_is_an_estimate() =>
        Assert.Equal(CostProvenance.Estimate, WidgetSummary.Parse(WidgetJson.Of(costs: WidgetJson.Costs(provenance: "certain"))).Costs().Provenance);
}

public class WidgetMathTests
{
    private static List<DayCount> Days(params long[] counts) => counts.Select((c, i) => new DayCount(new DateOnly(2026, 12, 1).AddDays(i), c)).ToList();

    [Fact]
    public void The_trend_is_two_full_weeks_without_today()
    {
        var days = Days(99, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 1000);

        Assert.Equal(new Compared(14, 7), WidgetMath.Week(days));
        Assert.Equal(100, WidgetMath.Week(days)!.Percent);
    }

    [Fact]
    public void Too_few_days_have_no_trend() => Assert.Null(WidgetMath.Week(Days(new long[14])));

    [Theory]
    [InlineData(5, 0, null)]
    [InlineData(0, 0, null)]
    [InlineData(0, 4, -100)]
    [InlineData(7, 7, 0)]
    [InlineData(9, 8, 13)]
    [InlineData(7, 8, -13)]
    public void Percent_needs_something_to_compare_with(long last, long previous, int? expected) =>
        Assert.Equal(expected, new Compared(last, previous).Percent);

    [Theory]
    [InlineData(10, 20, null, BudgetPace.None)]
    [InlineData(10, 50, 50d, BudgetPace.Within)]
    [InlineData(10, 51, 50d, BudgetPace.Heading)]
    [InlineData(50.01, 80, 50d, BudgetPace.Over)]
    public void Pace_is_the_month_against_its_budget(double mtd, double projected, double? budget, BudgetPace expected) =>
        Assert.Equal(expected, WidgetMath.Pace(new CostsFigures(default, new DateOnly(2026, 12, 1), mtd, projected, budget, CostProvenance.Estimate, [], [])));

    [Fact]
    public void The_busiest_day_is_the_latest_of_equals_and_the_average_leaves_today_out()
    {
        var days = Days(4, 9, 9, 2, 1);

        Assert.Equal(new DateOnly(2026, 12, 3), WidgetMath.Busiest(days)!.Day);
        Assert.Equal(6, WidgetMath.Average(days));
        Assert.Null(WidgetMath.Busiest(Days(0, 0)));
        Assert.Equal(0, WidgetMath.Average(Days(5)));
    }

    [Fact]
    public void Running_adds_each_day_to_the_ones_before()
    {
        var day = new DateOnly(2026, 12, 1);
        var running = WidgetMath.Running([new(day, 2, CostProvenance.Final, true), new(day.AddDays(1), 0, CostProvenance.Final, true), new(day.AddDays(2), 3.5, CostProvenance.Estimate, false)]);

        Assert.Equal([(day, 2), (day.AddDays(1), 2), (day.AddDays(2), 5.5)], running);
    }

    [Fact]
    public void Sources_are_grouped_and_sorted()
    {
        var groups = WidgetMath.SourceGroups([new("search:google", 5), new("search:bing", 2), new("social:x", 4), new("direct", 6), new("ai:chat", 1), new("example.org", 3), new("site", 1)]);

        Assert.Equal([new("search", 7), new("direct", 6), new("site", 4), new("social", 4), new("ai", 1)], groups);
    }
}

public class WidgetBoardTests
{
    [Fact]
    public void Is_kept_as_it_was_left()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        var board = new WidgetBoard { Locked = true, ClickThrough = true, OnTop = true, Opacity = 90 };
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Costs, Size = WidgetSize.Large, Spot = new WidgetSpot { Screen = @"\\.\DISPLAY2", FromRight = true, X = 24, Y = 264.5 } });
        board.Save(path);

        var read = WidgetBoard.Load(path);

        Assert.True(read is { Locked: true, ClickThrough: true, OnTop: true, Hidden: false, Opacity: 90, PassesClicks: true });
        var costs = Assert.Single(read.Widgets);
        Assert.Equal((WidgetKind.Costs, WidgetSize.Large), (costs.Kind, costs.Size));
        Assert.True(costs.Spot is { Screen: @"\\.\DISPLAY2", FromRight: true, FromBottom: false, X: 24, Y: 264.5 });
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ not json")]
    [InlineData("{\"Widgets\":null}")]
    [InlineData("{\"Widgets\":[{\"Kind\":\"Weather\"}]}")]
    public void A_file_it_cannot_read_is_an_empty_board(string text)
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, text);

        var board = WidgetBoard.Load(path);

        Assert.Empty(board.Widgets);
        Assert.Equal(WidgetBoard.DefaultOpacity, board.Opacity);
    }

    [Fact]
    public void No_file_is_an_empty_board() => Assert.Empty(WidgetBoard.Load(Path.Combine(Temp.Folder(), "none.json")).Widgets);

    [Fact]
    public void What_does_not_fit_is_put_right()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, "{\"Opacity\":5,\"Widgets\":[null,{\"Kind\":\"Users\",\"Size\":\"Large\",\"Days\":45},{\"Kind\":\"Users\"},{\"Kind\":\"Visits\",\"Size\":\"Small\",\"Days\":90},{\"Kind\":\"Costs\",\"Days\":7}]}");

        var board = WidgetBoard.Load(path);

        Assert.Equal(WidgetBoard.LeastOpacity, board.Opacity);
        // One of each at most, a period only where there is one, and only one the server knows
        Assert.Equal([(WidgetKind.Users, WidgetSize.Large, null), (WidgetKind.Visits, WidgetSize.Small, 90), (WidgetKind.Costs, WidgetSize.Medium, null)], board.Widgets.Select(w => (w.Kind, w.Size, w.Days)));
    }

    /// <summary>A file as the first version of the widgets wrote it, letter for letter.</summary>
    [Fact]
    public void A_board_of_the_first_version_still_loads()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, """
            {
              "Widgets": [
                { "Kind": "Costs", "Size": "Large", "Spot": { "Screen": "\\\\.\\DISPLAY1", "FromRight": true, "FromBottom": false, "X": 24, "Y": 24 } },
                { "Kind": "Users", "Size": "Small", "Spot": null }
              ],
              "Hidden": false, "Locked": true, "ClickThrough": false, "OnTop": true, "Opacity": 90
            }
            """);

        var board = WidgetBoard.Load(path);

        Assert.True(board is { Locked: true, OnTop: true, Opacity: 90, Pace: WidgetPace.FifteenMinutes });
        Assert.Equal([(WidgetKind.Costs, WidgetSize.Large), (WidgetKind.Users, WidgetSize.Small)], board.Widgets.Select(w => (w.Kind, w.Size)));
        Assert.True(board.Widgets[0].Spot is { Screen: @"\\.\DISPLAY1", FromRight: true, X: 24 });
        Assert.Equal(30, board.Widgets[1].Ask.Days);
    }

    [Fact]
    public void What_a_later_version_added_does_not_take_the_rest_with_it()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, "{\"Pace\":\"EverySecond\",\"Locked\":true,\"Widgets\":[{\"Kind\":\"Weather\"},{\"Kind\":\"Users\",\"Size\":\"Huge\"},{\"Kind\":\"Live\",\"Size\":\"Small\"}]}");

        var board = WidgetBoard.Load(path);

        Assert.True(board is { Locked: true, Pace: WidgetPace.FifteenMinutes });
        Assert.Equal([WidgetKind.Live], board.Widgets.Select(w => w.Kind));
    }

    [Fact]
    public void The_pace_and_each_period_are_kept()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        var board = new WidgetBoard { Pace = WidgetPace.NearRealTime };
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Playback, Days = 90 });
        board.Save(path);

        var read = WidgetBoard.Load(path);

        Assert.Equal((WidgetPace.NearRealTime, 90), (read.Pace, read.Widgets[0].Ask.Days));
    }

    [Fact]
    public void Clicks_pass_only_while_locked()
    {
        Assert.False(new WidgetBoard { ClickThrough = true }.PassesClicks);
        Assert.True(new WidgetBoard { ClickThrough = true, Locked = true }.PassesClicks);
    }
}

public class WidgetLayoutTests
{
    private static ScreenArea Screen(int width, int height, double scale) => new("main", new PixelBox(0, 0, width, height), scale, true);

    private static IReadOnlyList<PixelBox> Boxes(IReadOnlyList<WidgetEntry> entries, ScreenArea screen) =>
        WidgetPlacer.Lay(entries.Select(e => (e.Size, e.Spot, (PixelBox?)null)).ToList(), [screen]);

    /// <summary>The owner's screen: four full columns of five rows, and the left side free for the desktop's icons.</summary>
    [Fact]
    public void Everything_fills_the_owners_screen()
    {
        var screen = Screen(2560, 1392, 1);
        var all = WidgetLayouts.Of(WidgetLayout.Everything, screen);
        var boxes = Boxes(all, screen);

        Assert.Equal(Enum.GetValues<WidgetKind>(), all.Select(w => w.Kind).Order());
        Assert.Equal(8, all.Count(w => w.Size == WidgetSize.Large));
        Assert.Equal((2560 - 24 - 4 * 464 - 3 * 16, 24, 24 + 5 * 224 + 4 * 16), (boxes.Min(b => b.X), boxes.Min(b => b.Y), boxes.Max(b => b.Bottom)));
    }

    [Theory]
    [InlineData(2560, 1392, 1.0)]
    [InlineData(2560, 1380, 1.25)]
    [InlineData(2560, 1368, 1.5)]
    [InlineData(1920, 1032, 1.0)]
    [InlineData(3840, 2088, 1.5)]
    [InlineData(3840, 2064, 2.0)]
    [InlineData(1440, 3392, 1.0)]
    public void They_fit_the_screen_and_never_touch(int width, int height, double scale)
    {
        var screen = Screen(width, height, scale);
        foreach (var layout in Enum.GetValues<WidgetLayout>())
        {
            var boxes = Boxes(WidgetLayouts.Of(layout, screen), screen);
            Assert.All(boxes, b => Assert.Equal(b, WidgetPlacer.Inside(b, screen.Work)));
            for (var i = 0; i < boxes.Count; i++) Assert.DoesNotContain(boxes.Skip(i + 1), b => b.Overlaps(boxes[i]));
        }
    }

    [Fact]
    public void The_calm_one_is_one_column() =>
        Assert.Single(Boxes(WidgetLayouts.Of(WidgetLayout.Calm, Screen(2560, 1392, 1)), Screen(2560, 1392, 1)).Select(b => b.X).Distinct());
}

public class WidgetPlacerTests
{
    // The owner's: 2560 x 1440 at 100%, the taskbar 48 at the bottom
    private static readonly ScreenArea Main = new("main", new PixelBox(0, 0, 2560, 1392), 1, true);
    private static readonly ScreenArea Left = new("left", new PixelBox(-2880, -200, 2880, 1728), 1.5, false);
    private static readonly ScreenArea[] Both = [Left, Main];

    [Fact]
    public void Sizes_are_one_grid()
    {
        var (small, medium, large) = (WidgetPlacer.SizeOf(WidgetSize.Small), WidgetPlacer.SizeOf(WidgetSize.Medium), WidgetPlacer.SizeOf(WidgetSize.Large));

        Assert.Equal((2 * small.Width + WidgetPlacer.Gap, small.Height), medium);
        Assert.Equal((medium.Width, 2 * small.Height + WidgetPlacer.Gap), large);
        Assert.Equal((696, 336), WidgetPlacer.PixelsOf(WidgetSize.Medium, 1.5));
    }

    [Fact]
    public void The_first_ones_stand_in_a_column_at_the_right()
    {
        List<PixelBox> taken = [];
        foreach (var size in new[] { WidgetSize.Medium, WidgetSize.Medium, WidgetSize.Medium }) taken.Add(WidgetPlacer.NextFree(size, Main, taken));

        Assert.Equal([new(2072, 24, 464, 224), new(2072, 264, 464, 224), new(2072, 504, 464, 224)], taken);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void Free_places_never_touch_each_other_or_leave_the_screen(double scale)
    {
        var screen = Main with { Scale = scale };
        List<PixelBox> taken = [];
        foreach (var size in new[] { WidgetSize.Small, WidgetSize.Large, WidgetSize.Medium })
        {
            var box = WidgetPlacer.NextFree(size, screen, taken);
            Assert.DoesNotContain(taken, t => t.Overlaps(box));
            Assert.Equal(box, WidgetPlacer.Inside(box, screen.Work));
            taken.Add(box);
        }
    }

    [Fact]
    public void Icons_at_the_right_send_them_to_the_left() =>
        Assert.Equal(new PixelBox(24, 24, 224, 224), WidgetPlacer.NextFree(WidgetSize.Small, Main, [], iconsAtRight: true));

    [Fact]
    public void A_full_screen_still_gives_a_place_on_it()
    {
        var box = WidgetPlacer.NextFree(WidgetSize.Large, Main, [Main.Work]);

        Assert.Equal(box, WidgetPlacer.Inside(box, Main.Work));
    }

    [Fact]
    public void A_place_is_found_again_on_its_own_screen()
    {
        foreach (var box in new PixelBox[] { new(-600, 900, 336, 336), new(2072, 264, 464, 224), new(-2800, -100, 696, 336) })
        {
            var spot = WidgetPlacer.SpotOf(box, Both);
            var size = box.Width == box.Height ? WidgetSize.Small : WidgetSize.Medium;
            Assert.Equal(box, WidgetPlacer.Place(spot, size, Both));
        }
    }

    [Fact]
    public void It_keeps_to_its_corner_when_the_resolution_changes()
    {
        var spot = WidgetPlacer.SpotOf(new PixelBox(2072, 264, 464, 224), [Main]);

        Assert.Equal(new PixelBox(1920 - 24 - 464, 264, 464, 224), WidgetPlacer.Place(spot, WidgetSize.Medium, [Main with { Work = new PixelBox(0, 0, 1920, 1032) }]));
    }

    [Fact]
    public void A_screen_that_is_gone_gives_way_to_the_main_one()
    {
        var spot = WidgetPlacer.SpotOf(new PixelBox(-600, 900, 336, 336), Both);

        var box = WidgetPlacer.Place(spot, WidgetSize.Small, [Main]);

        Assert.Equal(box, WidgetPlacer.Inside(box, Main.Work));
        Assert.Equal(224, box.Width);
    }

    private static readonly ScreenArea FullHd = new("main", new PixelBox(0, 0, 1920, 1032), 1, true);

    /// <summary>As on the Windows runner: the third one of a column kept to the bottom corner, and grew into the second.</summary>
    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void A_column_does_not_run_into_itself_when_the_scaling_changes(double scale)
    {
        (WidgetSize, WidgetSpot?, PixelBox?) Medium(WidgetSpot? spot) => (WidgetSize.Medium, spot, null);
        var first = WidgetPlacer.Lay([Medium(null), Medium(null), Medium(null)], [FullHd]);
        var spots = first.Select(b => Medium(WidgetPlacer.SpotOf(b, [FullHd]))).ToList();

        var scaled = WidgetPlacer.Lay(spots, [FullHd with { Scale = scale }]);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(scaled[i], WidgetPlacer.Inside(scaled[i], FullHd.Work));
            Assert.DoesNotContain(scaled.Skip(i + 1), b => b.Overlaps(scaled[i]));
        }
        // Back at 100% each is where it was
        Assert.Equal(first, WidgetPlacer.Lay(spots, [FullHd]));
    }

    [Fact]
    public void Those_that_stand_already_stay_and_the_others_go_round_them()
    {
        var stands = new PixelBox(2072, 24, 464, 224);

        var boxes = WidgetPlacer.Lay([(WidgetSize.Medium, null, null), (WidgetSize.Medium, null, stands), (WidgetSize.Medium, new WidgetSpot { Screen = "main", FromRight = true, X = 24, Y = 100 }, null)], [Main]);

        Assert.Equal([new(2072, 504, 464, 224), stands, new(2072, 264, 464, 224)], boxes);
    }

    [Fact]
    public void Without_spots_all_go_back_to_the_corner() =>
        Assert.Equal([new(2072, 24, 464, 224), new(2312, 264, 224, 224)], WidgetPlacer.Lay([(WidgetSize.Medium, null, null), (WidgetSize.Small, null, null)], [Main]));

    [Theory]
    [InlineData(2080, 30, 2072, 24)] // the margin
    [InlineData(2090, 6, 2096, 0)] // the edge itself
    [InlineData(1500, 700, 1500, 700)] // far from everything
    public void Snaps_to_the_screen(int x, int y, int toX, int toY) =>
        Assert.Equal(new PixelBox(toX, toY, 464, 224), WidgetPlacer.Snap(new PixelBox(x, y, 464, 224), Main, []));

    [Fact]
    public void Snaps_beside_and_in_line_with_a_neighbour()
    {
        var neighbour = new PixelBox(1000, 500, 464, 224);

        Assert.Equal(new PixelBox(1480, 500, 224, 224), WidgetPlacer.Snap(new PixelBox(1470, 510, 224, 224), Main, [neighbour]));
        Assert.Equal(new PixelBox(1000, 740, 464, 224), WidgetPlacer.Snap(new PixelBox(1009, 733, 464, 224), Main, [neighbour]));
        // One at the other end of the screen has no say
        Assert.Equal(new PixelBox(1009, 1100, 464, 224), WidgetPlacer.Snap(new PixelBox(1009, 1100, 464, 224), Main, [neighbour]));
    }

    [Fact]
    public void The_screen_is_the_one_most_of_it_is_on()
    {
        Assert.Equal("left", WidgetPlacer.ScreenOf(new PixelBox(-300, 0, 464, 224), Both).Id);
        Assert.Equal("main", WidgetPlacer.ScreenOf(new PixelBox(-100, 0, 464, 224), Both).Id);
        Assert.Equal("main", WidgetPlacer.ScreenOf(new PixelBox(5000, 0, 464, 224), Both).Id);
    }
}
