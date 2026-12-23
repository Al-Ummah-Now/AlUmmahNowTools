using System.Net;
using System.Net.Http.Headers;
using AlUmmahNow.ToolsCore.Widgets;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class WidgetFeedTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IDisposable
    {
        public readonly ManualTime Clock = new(Start);
        public readonly FakeAuth Auth = new() { Saved = new ToolsAccount("usr_1", "staff@example.org", "Staff Member") };
        public readonly List<string> Log = [];
        public readonly WidgetFeed Feed;
        public readonly ToolsSession Session;
        public Func<HttpRequestMessage, HttpResponseMessage> Summary = _ => FakeHandler.Json(HttpStatusCode.OK, WidgetJson.Of());
        public Func<HttpResponseMessage> Staff = () => FakeHandler.Me("imports:manage");
        public int Asked;
        /// <summary>The query of the last request: which parts it named</summary>
        public string Query = "";

        public Rig()
        {
            Feed = new WidgetFeed(Clock, () => 0, Log.Add);
            Feed.Want([new(WidgetKind.Users, 30), new(WidgetKind.Visits, 30), new(WidgetKind.Costs, 30)]);
            Session = NewSession(Auth);
        }

        public ToolsSession NewSession(FakeAuth auth, ToolsEnvironment? environment = null)
        {
            var at = environment ?? ToolsEnvironment.Qa;
            var handler = new FakeHandler();
            handler.Answer = request =>
            {
                if (request.RequestUri!.AbsolutePath != "/api/widgets/summary") return Staff();
                Asked++;
                Query = request.RequestUri.Query;
                Assert.Equal(at.AdminApi.Host, request.RequestUri.Host);
                return Summary(request);
            };
            return new ToolsSession(at, auth, new AdminApiClient(at.AdminApi, handler), new FakeBrowser(), ("Signed in", "تم"));
        }

        public async Task<Rig> SignedIn()
        {
            await Session.RestoreAsync();
            Feed.Use(Session);
            return this;
        }

        public Task Later(TimeSpan by)
        {
            Clock.Now += by;
            return Feed.TickAsync();
        }

        public void Dispose()
        {
            Feed.Dispose();
            Session.Dispose();
        }
    }

    private static HttpResponseMessage Status(HttpStatusCode status, string body = "{}") => FakeHandler.Json(status, body);

    [Fact]
    public async Task One_answer_serves_all_and_the_next_is_a_quarter_of_an_hour_away()
    {
        using var rig = await new Rig().SignedIn();
        Assert.True(rig.Feed.Current is { Summary: null, Problem: WidgetProblem.None });

        await rig.Feed.TickAsync();

        Assert.True(rig.Feed.Current is { Problem: WidgetProblem.None, Refreshing: false } && rig.Feed.Current.At == Start);
        Assert.Equal(1200, rig.Feed.Current.Summary!.Users().Total);
        Assert.Equal(Start + WidgetFeed.Usual, rig.Feed.Due);
        await rig.Later(TimeSpan.FromMinutes(14));
        Assert.Equal(1, rig.Asked);
        await rig.Later(TimeSpan.FromMinutes(1));
        Assert.Equal(2, rig.Asked);
    }

    [Fact]
    public async Task Sleeping_past_the_time_makes_it_due_at_once()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();

        rig.Clock.Now += TimeSpan.FromHours(9);
        await rig.Feed.WakeAsync();

        Assert.Equal(2, rig.Asked);
    }

    [Fact]
    public async Task Waking_soon_after_a_good_answer_asks_nothing()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();

        rig.Clock.Now += TimeSpan.FromMinutes(2);
        await rig.Feed.WakeAsync();

        Assert.Equal(1, rig.Asked);
    }

    [Fact]
    public async Task A_server_that_fails_is_asked_less_and_less_and_the_figures_stay()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        rig.Summary = _ => Status(HttpStatusCode.InternalServerError);
        rig.Clock.Now += WidgetFeed.Usual;

        var waits = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            await rig.Feed.TickAsync();
            waits.Add((rig.Feed.Due - rig.Clock.Now).TotalMinutes);
            rig.Clock.Now = rig.Feed.Due;
        }

        Assert.Equal([0.5, 1, 2, 4, 8, 15, 15], waits);
        Assert.True(rig.Feed.Current.Problem == WidgetProblem.Failed && rig.Feed.Current.Summary is not null && rig.Feed.Current.At == Start);
        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of());
        await rig.Feed.TickAsync();
        Assert.Equal(WidgetProblem.None, rig.Feed.Current.Problem);
        Assert.Equal(rig.Clock.Now + WidgetFeed.Usual, rig.Feed.Due);
    }

    [Fact]
    public async Task It_waits_as_long_as_the_server_asks_but_not_for_days()
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ =>
        {
            var busy = Status(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(rig.Asked == 1 ? 20 : 9999));
            return busy;
        };

        await rig.Feed.TickAsync();
        Assert.Equal(TimeSpan.FromMinutes(20), rig.Feed.Due - rig.Clock.Now);
        rig.Clock.Now = rig.Feed.Due;
        await rig.Feed.TickAsync();
        Assert.Equal(TimeSpan.FromHours(1), rig.Feed.Due - rig.Clock.Now);
    }

    [Fact]
    public async Task No_network_is_offline_and_waking_ends_the_wait()
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ => throw new HttpRequestException("no route");
        await rig.Feed.TickAsync();
        Assert.Equal(WidgetProblem.Offline, rig.Feed.Current.Problem);

        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of());
        await rig.Feed.WakeAsync();

        Assert.True(rig.Feed.Current is { Problem: WidgetProblem.None, Summary: not null });
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}", WidgetProblem.NotThere)]
    [InlineData(HttpStatusCode.Forbidden, "{}", WidgetProblem.NotStaff)]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"passkey_required\"}", WidgetProblem.NeedsPasskey)]
    [InlineData(HttpStatusCode.OK, "<html>", WidgetProblem.Failed)]
    public async Task Every_refusal_has_its_own_word(HttpStatusCode status, string body, WidgetProblem expected)
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ => Status(status, body);

        await rig.Feed.TickAsync();

        Assert.True(rig.Feed.Current is { Summary: null, Refreshing: false });
        Assert.Equal(expected, rig.Feed.Current.Problem);
    }

    [Fact]
    public async Task An_account_that_lost_its_role_keeps_no_figures()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        rig.Summary = _ => Status(HttpStatusCode.Forbidden);

        await rig.Later(WidgetFeed.Usual);

        Assert.True(rig.Feed.Current is { Summary: null, Problem: WidgetProblem.NotStaff });
    }

    [Fact]
    public async Task A_refused_token_is_renewed_once()
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ => rig.Asked == 1 ? Status(HttpStatusCode.Unauthorized) : Status(HttpStatusCode.OK, WidgetJson.Of());
        await rig.Feed.TickAsync();
        Assert.True(rig.Asked == 2 && rig.Feed.Current.Problem == WidgetProblem.None);

        rig.Summary = _ => Status(HttpStatusCode.Unauthorized);
        await rig.Later(WidgetFeed.Usual);
        Assert.Equal(4, rig.Asked);
        Assert.True(rig.Feed.Current is { Summary: null, Problem: WidgetProblem.SignedOut });
    }

    [Fact]
    public async Task Signing_out_clears_the_desktop_at_once_and_asks_nothing_more()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();

        await rig.Session.SignOutAsync();
        Assert.True(rig.Feed.Current is { Summary: null, At: null, Problem: WidgetProblem.SignedOut });

        await rig.Later(TimeSpan.FromHours(1));
        Assert.Equal(1, rig.Asked);
    }

    [Fact]
    public async Task Another_environment_starts_empty_and_the_old_one_is_not_heard()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        var auth = new FakeAuth { Saved = new ToolsAccount("usr_1", null, null) };
        using var stage = rig.NewSession(auth, ToolsEnvironment.Stage);
        await stage.RestoreAsync();

        rig.Feed.Use(stage);
        Assert.Null(rig.Feed.Current.Summary);
        await rig.Session.SignOutAsync();
        Assert.Equal(WidgetProblem.None, rig.Feed.Current.Problem);

        await rig.Feed.TickAsync();
        Assert.NotNull(rig.Feed.Current.Summary);
    }

    [Fact]
    public async Task An_answer_that_comes_after_a_switch_is_dropped()
    {
        using var rig = await new Rig().SignedIn();
        using var stage = rig.NewSession(new FakeAuth(), ToolsEnvironment.Stage);
        await stage.RestoreAsync();
        rig.Summary = _ =>
        {
            rig.Feed.Use(stage);
            return Status(HttpStatusCode.OK, WidgetJson.Of());
        };

        await rig.Feed.TickAsync();

        Assert.True(rig.Feed.Current is { Summary: null, Problem: WidgetProblem.SignedOut });
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task An_answer_that_comes_after_signing_out_is_dropped(HttpStatusCode status)
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ =>
        {
            rig.Session.SignOutAsync().GetAwaiter().GetResult();
            return Status(status, WidgetJson.Of());
        };

        await rig.Feed.TickAsync();

        Assert.True(rig.Feed.Current is { Summary: null, At: null, Problem: WidgetProblem.SignedOut, Refreshing: false });
    }

    [Fact]
    public async Task An_answer_for_the_account_before_is_not_shown_to_the_next_one()
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ =>
        {
            if (rig.Asked > 1) return Status(HttpStatusCode.OK, WidgetJson.Of(costs: WidgetJson.Forbidden));
            rig.Session.SignOutAsync().GetAwaiter().GetResult();
            rig.Auth.Saved = new ToolsAccount("usr_2", null, null);
            rig.Session.RestoreAsync().GetAwaiter().GetResult();
            return Status(HttpStatusCode.OK, WidgetJson.Of());
        };

        await rig.Feed.TickAsync();

        // The first answer was dropped, and the next account asked for its own at once
        Assert.Equal(2, rig.Asked);
        Assert.Equal(SectionState.Forbidden, rig.Feed.Current.Summary![WidgetKind.Costs]!.State);
    }

    [Fact]
    public async Task A_part_that_fails_keeps_its_last_figures_and_is_asked_for_again_soon()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of(users: WidgetJson.Users(1300), costs: WidgetJson.Unavailable("failed")));

        await rig.Later(WidgetFeed.Usual);

        var summary = rig.Feed.Current.Summary!;
        Assert.Equal(1300, summary.Users().Total);
        Assert.True(summary[WidgetKind.Costs] is { Held: true, State: SectionState.Ok, Figures: CostsFigures { MonthToDate: 30.5 } });
        Assert.False(summary[WidgetKind.Users]!.Held);
        Assert.Equal(rig.Clock.Now + TimeSpan.FromSeconds(30), rig.Feed.Due);
    }

    [Fact]
    public async Task A_part_the_account_may_not_see_any_more_is_not_held()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of(visits: WidgetJson.Unavailable("failed"), costs: WidgetJson.Forbidden));

        await rig.Later(WidgetFeed.Usual);

        Assert.True(rig.Feed.Current.Summary![WidgetKind.Costs] is { State: SectionState.Forbidden, Figures: null });
    }

    [Fact]
    public async Task Started_without_a_network_it_looks_at_the_sign_in_again()
    {
        using var rig = new Rig();
        rig.Staff = () => throw new HttpRequestException("no route");
        await rig.SignedIn();
        Assert.Equal((SessionState.Unreachable, WidgetProblem.Offline), (rig.Session.State, rig.Feed.Current.Problem));

        await rig.Later(TimeSpan.FromSeconds(30));
        Assert.Equal((WidgetProblem.Offline, 0), (rig.Feed.Current.Problem, rig.Asked));

        rig.Staff = () => FakeHandler.Me("imports:manage");
        await rig.Later(WidgetFeed.Usual);
        await rig.Feed.TickAsync();
        Assert.True(rig.Feed.Current is { Problem: WidgetProblem.None, Summary: not null });
    }

    [Fact]
    public async Task Refresh_asks_now_but_not_twice_in_a_breath()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();
        await rig.Feed.RefreshAsync();
        Assert.Equal(1, rig.Asked);

        rig.Clock.Now += TimeSpan.FromSeconds(20);
        await rig.Feed.RefreshAsync();
        Assert.Equal(2, rig.Asked);
    }

    [Fact]
    public async Task Tokens_and_figures_are_never_logged()
    {
        using var rig = await new Rig().SignedIn();
        rig.Auth.TokenError = new InvalidOperationException("token-1 1200");

        await rig.Feed.TickAsync();

        Assert.Equal(WidgetProblem.Failed, rig.Feed.Current.Problem);
        Assert.Equal(["The figures could not be read: InvalidOperationException"], rig.Log);
    }

    // ---- How often ----

    [Theory]
    [InlineData(WidgetPace.FiveMinutes, 5)]
    [InlineData(WidgetPace.FifteenMinutes, 15)]
    [InlineData(WidgetPace.ThirtyMinutes, 30)]
    [InlineData(WidgetPace.Hour, 60)]
    public async Task It_asks_at_the_chosen_pace(WidgetPace pace, int minutes)
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = pace;
        await rig.Feed.TickAsync();

        Assert.Equal(Start + TimeSpan.FromMinutes(minutes), rig.Feed.Due);
    }

    [Fact]
    public async Task Only_when_asked_means_the_first_figures_and_then_a_persons_refresh()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.Manual;
        await rig.Feed.TickAsync();
        Assert.Equal((1, DateTimeOffset.MaxValue), (rig.Asked, rig.Feed.Due));

        await rig.Later(TimeSpan.FromDays(2));
        await rig.Feed.WakeAsync();
        Assert.Equal(1, rig.Asked);

        await rig.Feed.RefreshAsync();
        Assert.Equal(2, rig.Asked);
    }

    [Fact]
    public async Task A_refresh_that_fails_is_tried_again_also_when_only_a_person_asks()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.Manual;
        await rig.Feed.TickAsync();
        rig.Clock.Now += TimeSpan.FromHours(1);
        rig.Summary = _ => Status(HttpStatusCode.InternalServerError);
        await rig.Feed.RefreshAsync();
        Assert.Equal(rig.Clock.Now + TimeSpan.FromSeconds(30), rig.Feed.Due);

        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of());
        await rig.Later(TimeSpan.FromSeconds(30));
        Assert.Equal((WidgetProblem.None, DateTimeOffset.MaxValue), (rig.Feed.Current.Problem, rig.Feed.Due));
    }

    /// <summary>What the report says of one admin: an hour of near real time is about sixty requests, and the hourly parts are in few of them.</summary>
    [Fact]
    public async Task Near_real_time_asks_every_minute_for_what_changes_and_leaves_the_rest_its_pace()
    {
        using var rig = await new Rig().SignedIn();
        var costs = 0;
        rig.Summary = request =>
        {
            if (request.RequestUri!.Query.Contains("costs")) costs++;
            return Status(HttpStatusCode.OK, WidgetJson.Of(users: WidgetJson.Users(keep: 50), visits: WidgetJson.Visits(keep: 50), costs: WidgetJson.Costs(keep: 600)));
        };
        rig.Feed.Pace = WidgetPace.NearRealTime;
        await rig.Feed.TickAsync();
        Assert.Equal("?users=30&visits=30&costs=1", rig.Query);

        await rig.Later(TimeSpan.FromMinutes(1));
        Assert.Equal("?users=30&visits=30", rig.Query);
        // The clock is looked at four times a minute
        for (var i = 0; i < 59 * 4; i++) await rig.Later(TimeSpan.FromSeconds(15));

        Assert.InRange(rig.Asked, 58, 62);
        Assert.InRange(costs, 6, 7);
        Assert.NotNull(rig.Feed.Current.Summary!.Figures<CostsFigures>(WidgetKind.Costs));
    }

    [Fact]
    public async Task Another_pace_applies_at_once()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.Hour;
        await rig.Feed.TickAsync();
        await rig.Later(TimeSpan.FromMinutes(20));
        Assert.Equal(1, rig.Asked);

        rig.Feed.Pace = WidgetPace.FiveMinutes;
        await rig.Feed.TickAsync();

        Assert.Equal(2, rig.Asked);
    }

    // ---- What it asks for ----

    [Fact]
    public async Task Without_widgets_nothing_is_asked()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Want([]);
        await rig.Feed.TickAsync();

        Assert.Equal((0, DateTimeOffset.MaxValue), (rig.Asked, rig.Feed.Due));
    }

    [Fact]
    public async Task Another_period_or_a_new_widget_asks_for_that_part_alone_and_the_others_stay()
    {
        using var rig = await new Rig().SignedIn();
        await rig.Feed.TickAsync();

        rig.Feed.Want([new(WidgetKind.Users, 90), new(WidgetKind.Visits, 30), new(WidgetKind.Costs, 30)]);
        await rig.Feed.TickAsync();
        Assert.Equal("?users=90", rig.Query);

        rig.Feed.Want([new(WidgetKind.Users, 90), new(WidgetKind.Visits, 30), new(WidgetKind.Health, 30)]);
        await rig.Feed.TickAsync();
        Assert.Equal((3, "?health=1"), (rig.Asked, rig.Query));
        Assert.Equal(SectionState.NotThere, rig.Feed.Current.Summary![WidgetKind.Health]!.State);
        Assert.Equal(1200, rig.Feed.Current.Summary.Users().Total);
    }

    [Fact]
    public async Task A_period_chosen_while_the_answer_is_on_its_way_is_asked_for_next()
    {
        using var rig = await new Rig().SignedIn();
        rig.Summary = _ =>
        {
            if (rig.Asked == 1) rig.Feed.Want([new(WidgetKind.Users, 7)]);
            return Status(HttpStatusCode.OK, WidgetJson.Of());
        };
        await rig.Feed.TickAsync();
        await rig.Feed.TickAsync();

        Assert.Equal((2, "?users=7"), (rig.Asked, rig.Query));
    }

    [Fact]
    public async Task A_preview_in_the_app_is_not_kept_fresher_than_usual()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.NearRealTime;
        rig.Feed.Want([new(WidgetKind.Users, 30) { Preview = true }]);
        await rig.Feed.TickAsync();
        Assert.Equal(Start + WidgetFeed.Usual, rig.Feed.Due);

        // Put on the desktop it keeps the figures it has, and their pace is now the chosen one
        rig.Feed.Want([new(WidgetKind.Users, 30)]);
        Assert.True(rig.Feed.Due < Start + TimeSpan.FromMinutes(2) && rig.Asked == 1);
    }

    [Fact]
    public async Task While_nobody_is_there_nothing_is_asked_and_after_it_what_fell_due()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.NearRealTime;
        rig.Feed.Run(true);
        await rig.Feed.TickAsync();
        rig.Feed.Run(false);
        Assert.False(rig.Feed.Running);

        rig.Clock.Now += TimeSpan.FromHours(3);
        Assert.Equal(1, rig.Asked);
        rig.Feed.Run(true);
        await rig.Feed.TickAsync();
        Assert.Equal((2, "?users=30&visits=30&costs=1"), (rig.Asked, rig.Query));
    }

    [Fact]
    public async Task One_part_that_keeps_failing_waits_longer_and_longer_and_holds_up_no_other()
    {
        using var rig = await new Rig().SignedIn();
        rig.Feed.Pace = WidgetPace.FiveMinutes;
        rig.Summary = _ => Status(HttpStatusCode.OK, WidgetJson.Of(costs: WidgetJson.Unavailable("failed")));
        await rig.Feed.TickAsync();
        Assert.Equal(rig.Clock.Now + TimeSpan.FromSeconds(30), rig.Feed.Due);

        await rig.Later(TimeSpan.FromSeconds(30));
        Assert.Equal((2, "?costs=1"), (rig.Asked, rig.Query));
        Assert.Equal(rig.Clock.Now + TimeSpan.FromMinutes(1), rig.Feed.Due);
        Assert.Equal((SectionState.Failed, WidgetProblem.None), (rig.Feed.Current.Summary![WidgetKind.Costs]!.State, rig.Feed.Current.Problem));
    }

    [Fact]
    public void The_admin_site_is_the_environments_own()
    {
        foreach (var environment in new[] { ToolsEnvironment.Production, ToolsEnvironment.Stage, ToolsEnvironment.Qa })
        {
            Assert.Equal("https", environment.AdminSite!.Scheme);
            Assert.NotEqual(environment.AdminApi.Host, environment.AdminSite.Host);
        }
        Assert.Equal(3, new[] { ToolsEnvironment.Production, ToolsEnvironment.Stage, ToolsEnvironment.Qa }.Select(e => e.AdminSite!.Host).Distinct().Count());
    }
}
