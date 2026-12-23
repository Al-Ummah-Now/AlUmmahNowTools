using System.Globalization;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>Running the site: what waits for a person, whether all is up, the jobs, the costs and Cloudflare.</summary>
internal static partial class WidgetFaces
{
    /// <summary>Waiting longer than this is worth a look</summary>
    private static readonly TimeSpan Long = TimeSpan.FromDays(3);

    /// <summary>The admin page of each queue</summary>
    private static string? PageOf(string kind) => kind switch
    {
        "errors" => "/errors",
        "jobs" => "/operations/jobs",
        "reports" => "/moderation",
        "reviews" => "/moderation/review",
        "signals" => "/moderation/ai",
        "contact" => "/contact",
        "tiers" => "/tier-requests",
        "approvals" => "/approvals",
        _ => null,
    };

    private static WidgetFace Attention(WidgetFace face, AttentionFigures attention, DateTimeOffset now)
    {
        // A queue this app has no name for is on the admin's own page, and nothing to be guessed at here
        var waiting = attention.Rows.Where(r => r.Count > 0 && PageOf(r.Kind) is not null)
            .OrderByDescending(r => r.Overdue > 0).ThenBy(r => r.Oldest ?? DateTimeOffset.MaxValue).ThenByDescending(r => r.Count).ToList();
        if (waiting.Count == 0) return face with { Message = Notice(WidgetSign.Check, "AllClear") };
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        var total = waiting.Sum(r => r.Count);
        var oldest = waiting.Where(r => r.Oldest is not null).Select(r => r.Oldest!.Value).DefaultIfEmpty(now).Min();
        var overdue = waiting.Sum(r => r.Overdue);
        WidgetRow Row(AttentionRow r)
        {
            var age = r.Oldest is { } since ? Age(now - since) : null;
            var tone = r.Overdue > 0 ? Tone.Bad : r.Oldest is { } o && now - o > Long || r.Kind is "errors" or "jobs" ? Tone.Warn : Tone.Quiet;
            var late = r.Overdue > 0 ? Loc.Format("Widget_Overdue", r.Overdue) : null;
            var said = string.Join(Loc.IsArabic ? "، " : ", ", new[] { late, age is null ? null : Loc.Format("Widget_OldestIs", age) }.OfType<string>());
            var name = Loc.Get("Widget_Attention_" + r.Kind);
            return new WidgetRow(name, Loc.Count(r.Count) + (r.More ? "+" : ""), Note: large || small ? null : late ?? age)
            {
                Sign = tone == Tone.Bad ? WidgetSign.Warning : WidgetSign.Dot, Tone = tone, Page = PageOf(r.Kind),
                Under = !large ? null : said.Length > 0 ? said : Loc.Get("Widget_Attention_Under_" + r.Kind),
            };
        }
        var rows = waiting.Select(Row).ToList();
        if (!small && !large)
        {
            // Six lines are what a medium one holds
            face = face with { Context = Loc.Format("Widget_Waiting", total) };
            return face with { Lists = [new WidgetList(null, rows.Take(6).ToList())] };
        }
        return face with
        {
            Headline = Count(total),
            Context = Loc.Get("Widget_Context_Attention"),
            Aside = overdue > 0 ? new Aside(WidgetSign.Warning, small ? "" : Loc.Number(overdue), Tone.Bad, small ? Loc.Format("Widget_Overdue", overdue) : Loc.Get("Widget_OverdueCaption"))
                : oldest < now ? new Aside(WidgetSign.Clock, small ? "" : Age(now - oldest), now - oldest > Long ? Tone.Warn : Tone.Quiet, small ? Loc.Format("Widget_OldestIs", Age(now - oldest)) : Loc.Get("Widget_OldestCaption")) { Plain = true } : null,
            Lists = [new WidgetList(null, rows.Take(small ? 3 : 8).ToList())],
        };
    }

    private static (WidgetSign Sign, Tone Tone) Of(HealthState state) => state switch
    {
        HealthState.Operational => (WidgetSign.Check, Tone.Good),
        HealthState.Maintenance => (WidgetSign.Clock, Tone.Warn),
        HealthState.Degraded => (WidgetSign.Warning, Tone.Warn),
        _ => (WidgetSign.Cross, Tone.Bad),
    };

    /// <summary>An uptime as the status page writes it, cut and not rounded up: 99.99% is never shown as 100%.</summary>
    private static string Uptime(double? share) => share is { } value ? Loc.Decimal(Math.Floor(value * 10_000 + 1e-6) / 100, 2) + (Loc.IsArabic ? "٪" : "%") : "–";

    private static WidgetFace Health(WidgetFace face, HealthFigures health)
    {
        if (health.Components.Count == 0) return face with { Message = Notice(WidgetSign.Clock, "NotReady") };
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        var worst = health.Components.Max(c => c.State);
        var (sign, tone) = Of(worst);
        var well = health.Components.Count(c => c.State == HealthState.Operational);
        var days = health.Daily.TakeLast(small ? 30 : 90).ToList();
        var incident = health.Incidents.FirstOrDefault(i => i.Status is not ("resolved" or "completed"));
        face = face with
        {
            Context = incident is null ? Loc.Format("Widget_Health_Working", Loc.Number(well), Loc.Number(health.Components.Count)) : Loc.IsArabic ? incident.Ar : incident.En,
            // One part down is not the site down
            Headline = Say(Loc.Get(worst == HealthState.Operational ? "Widget_Health_All" : "Widget_Health_" + (worst == HealthState.Major && health.Components.Any(c => c.State != HealthState.Major) ? HealthState.Partial : worst))),
            Aside = new Aside(sign, Uptime(health.Uptime), tone, Loc.Get(small ? "Widget_Uptime" : "Widget_Uptime90")) { Plain = true },
            Chart = new StripChart(days.Select(d => d.Uptime switch { null => (Tone?)null, >= 0.999 => Tone.Good, >= 0.98 => Tone.Warn, _ => Tone.Bad }).ToList(), days.Count == 0 ? "" : ShortDay(days[0].Day), Loc.Get("Widget_TodayWord"))
            {
                Tips = days.Select(d => new WidgetTip(FullDay(d.Day), [(Loc.Get("Widget_Uptime"), d.Uptime is null ? Loc.Get("Widget_NotMeasured") : Uptime(d.Uptime))])).ToList(),
            },
        };
        if (!large) return face;
        WidgetRow Row(HealthComponent c)
        {
            var (mark, colour) = Of(c.State);
            var name = Loc.IsArabic ? c.Ar : c.En;
            var state = Loc.Get("Widget_Health_State_" + c.State);
            var answer = c.LatencyMs is { } ms ? Loc.Format("Widget_Milliseconds", Loc.Number(ms)) : "–";
            return new WidgetRow(name, c.State == HealthState.Operational ? Uptime(c.Uptime) : state)
            {
                Sign = mark, Tone = colour, ValueToned = c.State != HealthState.Operational,
                Tip = new WidgetTip(name, [(Loc.Get("Widget_Health_Now"), state), (Loc.Get("Widget_Uptime90"), Uptime(c.Uptime)), (Loc.Get("Widget_Health_Answers"), answer)]),
            };
        }
        // Those that are not well come first
        var rows = health.Components.OrderByDescending(c => c.State).Select(Row).ToList();
        var half = (rows.Count + 1) / 2;
        return face with { SideBySide = true, Lists = rows.Count < 2 ? [new WidgetList(null, rows)] : [new WidgetList(null, rows.Take(half).ToList()), new WidgetList(null, rows.Skip(half).ToList())] };
    }

    private static WidgetFace Jobs(WidgetFace face, JobsFigures jobs, LocalImports local)
    {
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        var open = jobs.Running + jobs.Queued + jobs.Waiting;
        var (done, failed) = (Loc.Get("Widget_Jobs_Done"), Loc.Get("Widget_Jobs_Failed"));
        string Hour(DateTimeOffset at) => Loc.Time(at.LocalDateTime);
        face = face with
        {
            Context = local.Active > 0 ? Loc.Format("Widget_Jobs_Local", local.Active) : jobs.Queued > 0 ? Loc.Format("Widget_Jobs_Queue", jobs.Queued) : open > 0 ? Loc.Get("Widget_Jobs_AtWorkNow") : "",
            Headline = open == 0 ? Say(Loc.Get("Widget_Jobs_Idle")) : Count(jobs.Running),
            Aside = jobs.Failed > 0
                ? new Aside(WidgetSign.Warning, Loc.Count(jobs.Failed), Tone.Bad, Loc.Get("Widget_Jobs_FailedCaption"))
                : new Aside(WidgetSign.Check, Loc.Count(jobs.Succeeded), Tone.Good, Loc.Get(small ? "Widget_Jobs_Done" : "Widget_Jobs_Done24")),
            Chart = new StackChart(jobs.Hours.Select(h => (double)h.Succeeded).ToList(), jobs.Hours.Select(h => (double)h.Failed).ToList(), true,
                jobs.Hours.Count == 0 ? "" : Hour(jobs.Hours[0].At), Loc.Get("Widget_NowWord"), Top(jobs.Hours.Select(h => h.Succeeded + h.Failed)))
            {
                Tips = jobs.Hours.Select(h => new WidgetTip(Hour(h.At), [(done, Loc.Number(h.Succeeded)), (failed, Loc.Number(h.Failed))])).ToList(),
                Legend = (done, failed),
            },
        };
        if (open > 0 && !small) face = face with { HeadlineTip = new WidgetTip(Loc.Get("Widget_Jobs_Running"), [(Loc.Get("Widget_Stat_Queued"), Loc.Number(jobs.Queued)), (Loc.Get("Widget_Stat_Retrying"), Loc.Number(jobs.Waiting))]) };
        if (!large) return face;
        string Pipeline(string id) => Known("Widget_Pipeline_" + id, id);
        var working = new List<WidgetRow>();
        if (local.Active > 0 || local.Failed > 0) working.Add(new WidgetRow(Loc.Get("Widget_Jobs_ThisComputer"), Loc.Number(local.Active)) { Sign = local.Failed > 0 ? WidgetSign.Warning : WidgetSign.Dot, Tone = local.Failed > 0 ? Tone.Bad : Tone.Good, Tip = new WidgetTip(Loc.Get("Widget_Jobs_ThisComputer"), [(Loc.Get("Widget_Jobs_Importing"), Loc.Number(local.Active)), (failed, Loc.Number(local.Failed))]) });
        working.AddRange(jobs.Active.Select(a => new WidgetRow(Pipeline(a.Pipeline), a.Progress is { } part ? Loc.Percent(part) : Loc.Get("Widget_Jobs_AtWork"), a.Progress / 100)));
        var queues = jobs.Pipelines.Where(p => p.Running + p.Queued + p.Waiting + p.Failed > 0).OrderByDescending(p => p.Failed > 0).ThenByDescending(p => p.Running + p.Queued + p.Waiting)
            .Select(p => new WidgetRow(Pipeline(p.Id), Loc.Count(p.Running + p.Queued + p.Waiting)) { Sign = p.Failed > 0 ? WidgetSign.Warning : WidgetSign.Dot, Tone = p.Failed > 0 ? Tone.Bad : p.Running > 0 ? Tone.Good : Tone.Quiet, Page = "/operations/jobs", Tip = new WidgetTip(Pipeline(p.Id), [(Loc.Get("Widget_Jobs_Running"), Loc.Number(p.Running)), (Loc.Get("Widget_Stat_Queued"), Loc.Number(p.Queued)), (Loc.Get("Widget_Stat_Retrying"), Loc.Number(p.Waiting)), (failed, Loc.Number(p.Failed))]) }).ToList();
        List<WidgetList> lists = [];
        if (working.Count > 0) lists.Add(new WidgetList(Loc.Get("Widget_List_AtWork"), working.Take(5).ToList()));
        if (queues.Count > 0) lists.Add(new WidgetList(Loc.Get("Widget_List_Queues"), queues.Take(5).ToList()));
        return face with
        {
            Stats = [Stat("Queued", Loc.Count(jobs.Queued)), Stat("Retrying", Loc.Count(jobs.Waiting)), Stat("Done24", Loc.Count(jobs.Succeeded)), Stat("Failed24", Loc.Count(jobs.FailedRuns))],
            SideBySide = true, Lists = lists,
        };
    }

    private static WidgetFace Costs(WidgetFace face, CostsFigures costs)
    {
        var (before, number, cents, after) = Loc.DollarParts(costs.MonthToDate, cents: true);
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        var pace = WidgetMath.Pace(costs);
        var days = DateTime.DaysInMonth(costs.Month.Year, costs.Month.Month);
        var budget = costs.Budget is { } b ? Loc.Dollars(b, cents: false) : null;
        var bad = pace is BudgetPace.Heading or BudgetPace.Over;
        var running = WidgetMath.Running(costs.Daily);
        string Vendor(string id) => Known("Widget_Vendor_" + id, id);
        // Who a day's money went to; the smallest amounts would only be a row of zeros
        IEnumerable<(string, string)> Split(int day) => costs.VendorDays.Where(v => day < v.Days.Count && v.Days[day] >= 0.005).OrderByDescending(v => v.Days[day]).Take(5).Select(v => (Vendor(v.Vendor), Loc.Dollars(v.Days[day], cents: true)));
        face = face with
        {
            // The month the figures are for, which in the first hours of a month can be the one before
            Context = costs.Month.ToString("MMMM", CultureInfo.CurrentUICulture),
            Headline = new Headline(before, number, cents, after),
            Pill = Provenance(costs.Provenance),
            Aside = new Aside(
                pace switch { BudgetPace.None => WidgetSign.None, BudgetPace.Within => WidgetSign.Check, _ => WidgetSign.Warning },
                Loc.Dollars(costs.Projected, cents: false), bad ? Tone.Bad : pace == BudgetPace.Within ? Tone.Good : Tone.Quiet,
                Loc.Get("Widget_ForecastCaption")) { Plain = !bad },
            Meter = small && costs.Budget is { } limit
                ? new Meter(costs.MonthToDate / limit, costs.Projected / limit, bad, pace == BudgetPace.Over ? Loc.Format("Widget_OverBudget", budget) : Loc.Format("Widget_OfBudget", budget))
                : null,
            Chart = costs.Daily.Count == 0 ? null : new MonthChart(
                running.Select(d => (d.Day.Day, d.Usd)).ToList(), days, costs.Projected, costs.Budget,
                budget is null ? null : Loc.Format("Widget_Budget", budget), bad, ShortDay(costs.Month), ShortDay(costs.Month.AddDays(days - 1)))
            {
                Daily = large ? costs.Daily.Select(d => (d.Day.Day, d.Usd)).ToList() : [],
                Label = large ? Loc.Get("Widget_EachDay") : null,
                Tips = costs.Daily.Select((d, i) => new WidgetTip(FullDay(d.Day),
                    [(Loc.Get("Widget_ThatDay"), Loc.Dollars(d.Usd, cents: true)), .. Split(i), (Loc.Get("Widget_SoFar"), Loc.Dollars(running[i].Usd, cents: true))])).ToList(),
            },
        };
        if (!large) return face;
        var all = Math.Max(0.01, costs.Vendors.Sum(v => v.Usd));
        var most = costs.Vendors.Count == 0 ? 1 : Math.Max(0.01, costs.Vendors.Max(v => v.Usd));
        var vendors = new WidgetList(Loc.Get("Widget_List_Vendors"), costs.Vendors.Take(5).Select(v => new WidgetRow(Vendor(v.Vendor), InList(v.Usd), v.Usd / most, Provenance(v.Provenance))
        {
            Tip = new WidgetTip(Vendor(v.Vendor), [(Loc.Get("Widget_OfAll"), Loc.Percent(100 * v.Usd / all)), (Loc.Get("Widget_HowSure"), Provenance(v.Provenance))]),
        }).ToList());
        List<WidgetStat> stats = [];
        if (costs.Daily.Count > 0) stats.Add(Stat("Today", Loc.Dollars(costs.Daily[^1].Usd, cents: true)));
        if (costs.Daily.Count > 1) stats.Add(Stat("Average", Loc.Dollars(costs.Daily.SkipLast(1).Average(d => d.Usd), cents: true)));
        if (costs.Budget is { } cap) stats.Add(cap >= costs.MonthToDate ? Stat("Left_Budget", Loc.Dollars(cap - costs.MonthToDate, cents: false)) : new WidgetStat(Loc.Get("Widget_Stat_Over_Budget"), Loc.Dollars(costs.MonthToDate - cap, cents: false), WidgetSign.None, Tone.Bad));
        if (costs.Products.Count == 0) return face with { Stats = stats, Lists = [vendors] };
        var dearest = Math.Max(0.01, costs.Products.Max(p => p.Usd));
        return face with
        {
            Stats = stats, SideBySide = true, Split = 0.58f,
            Lists = [vendors, new WidgetList(Loc.Get("Widget_List_Products"), costs.Products.OrderByDescending(p => p.Usd).Take(5).Select(p => new WidgetRow(Known("Widget_Product_" + p.Id, p.Id), InList(p.Usd), p.Usd / dearest)).ToList())],
        };
    }

    /// <summary>An amount in the lists: Arabic has the word «دولار» in the list's title once, and not on every line.</summary>
    private static string InList(double usd)
    {
        if (!Loc.IsArabic) return Loc.Dollars(usd, cents: true);
        var (_, number, cents, _) = Loc.DollarParts(usd, cents: true);
        return number + cents;
    }

    internal static string Provenance(CostProvenance provenance) => Loc.Get("Widget_" + provenance);

    private static WidgetFace Cloud(WidgetFace face, CloudFigures cloud)
    {
        var (small, large) = (face.Size == WidgetSize.Small, face.Size == WidgetSize.Large);
        face = face with { Context = Loc.Get("Widget_Context_Cloud") };
        // What was not used at all has nothing to say
        var used = cloud.Meters.Where(m => m.Used > 0).ToList();
        if (used.Count == 0) return face with { Message = Notice(WidgetSign.Cloud, "NotReady") };
        string Name(CloudMeter m) => Known("Widget_Meter_" + m.Key, m.Key);
        static Tone Fullness(CloudMeter m) => m.Share >= 1 ? Tone.Bad : m.Share >= 0.8 ? Tone.Warn : Tone.Quiet;
        string Share(CloudMeter m) => m.Share < 0.01 ? Loc.Format("Widget_Under", Loc.Percent(1)) : Loc.Percent(Math.Floor(m.Share * 100));
        string Amount(CloudMeter m, double value, bool exact, bool unit = true)
        {
            var figure = value < 1000 && m.Unit is not ("count" or "chars" or "emails" or "neurons") ? Loc.Decimal(value) : exact ? Loc.Number((long)Math.Round(value)) : Loc.Count((long)Math.Round(value));
            return unit && Known("Widget_Unit_" + m.Unit, "") is { Length: > 0 } name ? figure + "\u00A0" + name : figure;
        }
        WidgetRow Row(CloudMeter m) => new(Name(m), Share(m), Math.Min(1, m.Share), large ? Loc.Format("Widget_UsedOf", Amount(m, m.Used, false, unit: false), Amount(m, m.Included, false)) : null)
        {
            Tone = Fullness(m), ValueToned = m.Share >= 0.8, Sign = m.Share >= 0.8 ? WidgetSign.Warning : WidgetSign.None,
            Tip = new WidgetTip(Name(m), [(Loc.Get("Widget_Used"), Amount(m, m.Used, true)), (Loc.Get("Widget_Included_" + (m.Period is "day" or "total" ? m.Period : "month")), Amount(m, m.Included, true)), (Loc.Get("Widget_HowSure"), Provenance(m.Provenance))]),
        };
        if (!small) return face with { Lists = [new WidgetList(null, used.Take(large ? 15 : 5).Select(Row).ToList())] };
        var fullest = used[0];
        var over = used.Count(m => m.Share >= 1);
        return face with
        {
            Headline = Scaled(Loc.Percent(Math.Floor(fullest.Share * 100))),
            Aside = new Aside(over > 0 ? WidgetSign.Warning : WidgetSign.None, "", Fullness(fullest), Name(fullest)),
            Lists = [new WidgetList(null, used.Skip(1).Take(3).Select(Row).ToList())],
        };
    }
}
