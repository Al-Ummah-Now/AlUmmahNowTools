using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>Words the figures for one widget at one size, in the app's language. No drawing and no window here.</summary>
internal static class WidgetFaces
{
    /// <summary>The server collects at least hourly: figures older than this are shown with their time.</summary>
    internal static readonly TimeSpan Old = TimeSpan.FromHours(3);

    public static WidgetFace Of(WidgetKind kind, WidgetSize size, WidgetSnapshot snapshot, ToolsEnvironmentKind environment, DateTimeOffset now)
    {
        var face = new WidgetFace(kind, size, Loc.IsArabic, Loc.Get("Widget_Label_" + kind), Context(kind, snapshot, now))
        {
            Environment = environment switch
            {
                ToolsEnvironmentKind.Qa => Loc.Get("Shell_BadgeQa"),
                ToolsEnvironmentKind.Stage => Loc.Get("Shell_BadgeStage"),
                _ => null,
            },
        };
        face = snapshot.Summary is { } summary
            ? kind switch
            {
                WidgetKind.Users => summary.Users.Figures is { } users ? Users(face, users) : Absent(face, summary.Users.State),
                WidgetKind.Visits => summary.Visits.Figures is { } visits ? Visits(face, visits) : Absent(face, summary.Visits.State),
                _ => summary.Costs.Figures is { } costs ? Costs(face, costs) : Absent(face, summary.Costs.State),
            }
            : snapshot.Problem == WidgetProblem.None ? face with { Loading = true } : Stopped(face, snapshot.Problem);
        if (face.Headline is not null && StampOf(kind, snapshot, now) is { } stamp) face = face with { Stamp = stamp };
        return face with { Spoken = Spoken(face) };
    }

    private static string Context(WidgetKind kind, WidgetSnapshot snapshot, DateTimeOffset now) => kind switch
    {
        WidgetKind.Users => Loc.Get("Widget_Context_Users"),
        WidgetKind.Visits => Loc.Get("Widget_Context_Visits"),
        // The month the figures are for, which in the first hours of a month can be the one before
        _ => (snapshot.Summary?.Costs.Figures?.Month ?? DateOnly.FromDateTime(now.UtcDateTime)).ToString("MMMM", CultureInfo.CurrentUICulture),
    };

    private static WidgetFace Users(WidgetFace face, UsersFigures users)
    {
        var week = WeekTrend.Of(users.Daily);
        var small = face.Size == WidgetSize.Small;
        return face with
        {
            Headline = Count(users.Total),
            Aside = week is null ? null : Trend(week, week.Last == 0 ? Loc.Get("Widget_New7_None") : Loc.Format(small ? "Widget_New7Short" : "Widget_New7", Loc.Count(week.Last))),
            Chart = Bars(users.Daily, small ? 14 : 30),
        };
    }

    private static WidgetFace Visits(WidgetFace face, VisitsFigures visits)
    {
        if (visits.Total == 0)
            return face with { Message = new WidgetMessage(WidgetSign.Eye, Loc.Get("Widget_NoVisits_Title"), Loc.Get("Widget_NoVisits_Body"), null, WidgetAction.None) };
        var week = WeekTrend.Of(visits.Daily);
        var sources = WidgetMath.SourceGroups(visits.Sources);
        var most = sources.Count == 0 ? 1 : Math.Max(1, sources[0].Count);
        return face with
        {
            Headline = Count(visits.Total),
            Aside = week is null ? null : Trend(week, Loc.Format("Widget_Visits7", Loc.Count(week.Last))),
            Chart = new LineChart(visits.Daily.Select(d => (double)d.Count).ToList(), DayLabel(visits.Daily), Today(visits.Daily), Loc.Count(visits.Daily.Max(d => d.Count))),
            Rows = face.Size != WidgetSize.Large ? [] : sources.Take(5)
                .Select(s => new WidgetRow(Loc.Get("Widget_Source_" + s.Source), Loc.Count(s.Count), (double)s.Count / most)).ToList(),
        };
    }

    private static WidgetFace Costs(WidgetFace face, CostsFigures costs)
    {
        var (before, number, cents, after) = Loc.DollarParts(costs.MonthToDate, cents: true);
        var pace = WidgetMath.Pace(costs);
        var days = DateTime.DaysInMonth(costs.Month.Year, costs.Month.Month);
        var forecast = Loc.Dollars(costs.Projected, cents: false);
        var budget = costs.Budget is { } b ? Loc.Dollars(b, cents: false) : null;
        var bad = pace is BudgetPace.Heading or BudgetPace.Over;
        var most = costs.Vendors.Count == 0 ? 1 : Math.Max(0.01, costs.Vendors.Max(v => v.Usd));
        var aside = new Aside(
            pace switch { BudgetPace.None => WidgetSign.None, BudgetPace.Within => WidgetSign.Check, _ => WidgetSign.Warning },
            forecast, bad ? Tone.Bad : pace == BudgetPace.Within ? Tone.Good : Tone.Quiet,
            Loc.Get("Widget_ForecastCaption"));
        return face with
        {
            Headline = new Headline(before, number, cents, after),
            Pill = Provenance(costs.Provenance),
            Aside = aside,
            Meter = face.Size == WidgetSize.Small && costs.Budget is { } limit
                ? new Meter(costs.MonthToDate / limit, costs.Projected / limit, bad, pace == BudgetPace.Over ? Loc.Format("Widget_OverBudget", budget) : Loc.Format("Widget_OfBudget", budget))
                : null,
            Chart = costs.Daily.Count == 0 ? null : new MonthChart(
                WidgetMath.Running(costs.Daily).Select(d => (d.Day.Day, d.Usd)).ToList(), days, costs.Projected, costs.Budget,
                budget is null ? null : Loc.Format("Widget_Budget", budget), bad,
                costs.Daily.Select(d => (d.Day.Day, d.Usd)).ToList(), Loc.Get("Widget_EachDay"), ShortDay(costs.Month), ShortDay(costs.Month.AddDays(days - 1))),
            Rows = face.Size != WidgetSize.Large ? [] : costs.Vendors.Take(5)
                .Select(v => new WidgetRow(Loc.Get("Widget_Vendor_" + v.Vendor), Loc.Dollars(v.Usd, cents: true), v.Usd / most, Provenance(v.Provenance))).ToList(),
        };
    }

    internal static string Provenance(CostProvenance provenance) => Loc.Get("Widget_" + provenance);

    private static Aside Trend(WeekTrend week, string caption) => week.Percent switch
    {
        null => new Aside(WidgetSign.None, "", Tone.Quiet, caption),
        > 0 and var up => new Aside(WidgetSign.Up, Loc.Percent(up), Tone.Good, caption),
        < 0 and var down => new Aside(WidgetSign.Down, Loc.Percent(-down), Tone.Bad, caption),
        _ => new Aside(WidgetSign.Level, Loc.Percent(0), Tone.Quiet, caption),
    };

    /// <summary>A compact count with its scale word apart: "12.4" and "K", «١٢٫٤» and «ألف».</summary>
    private static Headline Count(long value)
    {
        var text = Loc.Count(value);
        var end = text.Length;
        while (end > 0 && !char.IsDigit(text[end - 1])) end--;
        // «ألفان» is a word with no number at all
        return end == 0 ? new Headline("", text, "", "") : new Headline("", text[..end], "", text[end..]);
    }

    private static BarChart Bars(IReadOnlyList<DayCount> daily, int days)
    {
        var shown = daily.TakeLast(days).ToList();
        return new BarChart(shown.Select(d => (double)d.Count).ToList(), DayLabel(shown), Today(shown), shown.Count == 0 ? null : Loc.Count(shown.Max(d => d.Count)));
    }

    private static string DayLabel(IReadOnlyList<DayCount> daily) => daily.Count == 0 ? "" : ShortDay(daily[0].Day);
    private static string Today(IReadOnlyList<DayCount> daily) => daily.Count == 0 ? "" : Loc.Format("Widget_Today", Loc.Count(daily[^1].Count));

    private static string ShortDay(DateOnly day)
    {
        var text = day.ToString("d MMM", CultureInfo.CurrentUICulture);
        return Loc.IsArabic ? Loc.ToArabicDigits(text) : text;
    }

    private static WidgetFace Absent(WidgetFace face, SectionState state) => face with
    {
        Message = state switch
        {
            SectionState.Forbidden => Say(WidgetSign.Lock, "Forbidden", "Forbidden_" + face.Kind),
            SectionState.NotConfigured => Say(WidgetSign.Level, "NotConfigured"),
            SectionState.NotReady => Say(WidgetSign.Clock, "NotReady"),
            _ => Say(WidgetSign.Warning, "Failed", button: "TryAgain", action: WidgetAction.Refresh),
        },
    };

    private static WidgetFace Stopped(WidgetFace face, WidgetProblem problem) => face with
    {
        Message = problem switch
        {
            WidgetProblem.SignedOut => Say(WidgetSign.Key, "SignedOut", button: "SignIn", action: WidgetAction.SignIn),
            WidgetProblem.NeedsPasskey => Say(WidgetSign.Key, "Passkey", button: "OpenAdmin", action: WidgetAction.OpenInAdmin),
            WidgetProblem.NotStaff => Say(WidgetSign.Lock, "NotStaff"),
            WidgetProblem.NotThere => Say(WidgetSign.Clock, "NotThere"),
            WidgetProblem.Offline => Say(WidgetSign.Offline, "Offline", button: "TryAgain", action: WidgetAction.Refresh),
            _ => Say(WidgetSign.Warning, "Failed", button: "TryAgain", action: WidgetAction.Refresh),
        },
    };

    private static WidgetMessage Say(WidgetSign sign, string key, string? body = null, string? button = null, WidgetAction action = WidgetAction.None) =>
        new(sign, Loc.Get($"Widget_{key}_Title"), Loc.Get("Widget_" + (body ?? key + "_Body")), button is null ? null : Loc.Get("Widget_" + button), action);

    private static (WidgetSign, string)? StampOf(WidgetKind kind, WidgetSnapshot snapshot, DateTimeOffset now)
    {
        var held = kind switch { WidgetKind.Users => snapshot.Summary!.Users.Held, WidgetKind.Visits => snapshot.Summary!.Visits.Held, _ => snapshot.Summary!.Costs.Held };
        var asOf = kind switch { WidgetKind.Users => snapshot.Summary.Users.Figures!.AsOf, WidgetKind.Visits => snapshot.Summary.Visits.Figures!.AsOf, _ => snapshot.Summary.Costs.Figures!.AsOf };
        if (snapshot.Problem == WidgetProblem.None && !held && now - asOf < Old) return null;
        var local = asOf.LocalDateTime;
        return (snapshot.Problem == WidgetProblem.Offline ? WidgetSign.Offline : WidgetSign.Clock, local.Date == now.LocalDateTime.Date ? Loc.Time(local) : ShortDay(DateOnly.FromDateTime(local)));
    }

    private static string Spoken(WidgetFace face)
    {
        var parts = new List<string> { face.Label, face.Context };
        if (face.Environment is { } environment) parts.Add(environment);
        if (face.Loading) parts.Add(Loc.Get("Widget_Loading"));
        if (face.Message is { } message) parts.AddRange([message.Title, message.Body]);
        if (face.Headline is { } headline) parts.Add(headline.Before + headline.Number + headline.Cents + headline.After);
        if (face.Pill is { } pill) parts.Add(pill);
        if (face.Aside is { } aside)
        {
            parts.Add((aside.Figure + " " + aside.Caption).Trim());
            if (face.Kind != WidgetKind.Costs)
            {
                if (aside.Sign is WidgetSign.Up or WidgetSign.Down) parts[^1] = aside.Caption + Comma + Loc.Format(aside.Sign == WidgetSign.Up ? "Widget_Spoken_Up" : "Widget_Spoken_Down", aside.Figure);
                else if (aside.Sign == WidgetSign.Level) parts[^1] = aside.Caption + Comma + Loc.Get("Widget_Spoken_Same");
            }
        }
        if (face.Chart is MonthChart { BudgetLabel: { } budget }) parts.Add(budget);
        else if (face.Chart is { To.Length: > 0 } chart and not MonthChart) parts.Add(chart.To);
        parts.AddRange(face.Rows.Select(r => r.Name + " " + r.Value));
        if (face.Stamp is { } stamp) parts.Add(Loc.Format("Widget_Updated", stamp.Text));
        return string.Join(Comma, parts.Where(p => p.Length > 0));
    }

    private static string Comma => Loc.IsArabic ? "، " : ", ";
}
