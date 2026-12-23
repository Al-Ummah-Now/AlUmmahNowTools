using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>This computer's own import queue, for the widget of the server's jobs.</summary>
internal sealed record LocalImports(int Active, int Failed)
{
    public static readonly LocalImports None = new(0, 0);
}

/// <summary>Words the figures for one widget at one size, in the app's language. No drawing and no window here.</summary>
internal static partial class WidgetFaces
{
    /// <summary>The server collects at least hourly: the time of figures older than this gets a sign.</summary>
    internal static readonly TimeSpan Old = TimeSpan.FromHours(3);

    public static WidgetFace Of(WidgetKind kind, WidgetSize size, WidgetSnapshot snapshot, ToolsEnvironmentKind environment, DateTimeOffset now, LocalImports? local = null)
    {
        var section = snapshot.Summary?[kind];
        var face = new WidgetFace(kind, size, Loc.IsArabic, Loc.Get("Widget_Label_" + kind), "")
        {
            Environment = environment switch
            {
                ToolsEnvironmentKind.Qa => Loc.Get("Shell_BadgeQa"),
                ToolsEnvironmentKind.Stage => Loc.Get("Shell_BadgeStage"),
                _ => null,
            },
        };
        face = section switch
        {
            { Figures: { } figures } => Figures(face, figures, now, local ?? LocalImports.None),
            { State: var state } => Absent(face, state),
            // Not asked for yet, or its first answer is on the way; or there is none to come
            _ => snapshot.Problem == WidgetProblem.None ? face with { Loading = true } : Stopped(face, snapshot.Problem),
        };
        if (section is { Figures: { } shown }) face = face with { Stamp = StampOf(shown, section.Held, snapshot.Problem, now) };
        return face with { Spoken = Spoken(face) };
    }

    private static WidgetFace Figures(WidgetFace face, WidgetFigures figures, DateTimeOffset now, LocalImports local) => figures switch
    {
        UsersFigures users => Users(face, users),
        VisitsFigures visits => Visits(face, visits),
        CostsFigures costs => Costs(face, costs),
        AttentionFigures attention => Attention(face, attention, now),
        HealthFigures health => Health(face, health),
        LiveFigures live => Live(face, live, now),
        PlaybackFigures playback => Playback(face, playback),
        VideosFigures videos => Videos(face, videos),
        ContentFigures content => Content(face, content),
        JobsFigures jobs => Jobs(face, jobs, local),
        CloudFigures cloud => Cloud(face, cloud),
        NewsletterFigures newsletter => Newsletter(face, newsletter, now),
        _ => throw new ArgumentOutOfRangeException(nameof(figures)),
    };

    // ---- Numbers ----

    /// <summary>A compact count with its scale word apart: "12.4" and "K", «١٢٫٤» and «ألف».</summary>
    private static Headline Count(long value) => Scaled(Loc.Count(value));

    private static Headline Scaled(string text)
    {
        var end = text.Length;
        while (end > 0 && !char.IsDigit(text[end - 1])) end--;
        // «ألفان» is a word with no number at all
        return end == 0 ? new Headline("", text, "", "") : new Headline("", text[..end], "", text[end..]);
    }

    private static Headline Say(string words) => new("", words, "", "") { Words = true };

    /// <summary>"All accounts", or "All accounts: 12,486" where the large number is a rounded one.</summary>
    private static string Exact(string what, long value) => value < 1000 ? what : Loc.Format("Widget_Exact", what, Loc.Number(value));

    private static WidgetTip? ExactTip(string what, long value) => value < 1000 ? null : new WidgetTip(what, [(Loc.Get("Widget_Exactly"), Loc.Number(value))]);

    private static (WidgetSign Sign, string? Text, Tone Tone) Change(int? percent, bool lessIsBetter = false) => percent switch
    {
        null => (WidgetSign.None, null, Tone.Quiet),
        0 => (WidgetSign.Level, Loc.Percent(0), Tone.Quiet),
        > 0 and var up => (WidgetSign.Up, Loc.Percent(up), lessIsBetter ? Tone.Bad : Tone.Good),
        var down => (WidgetSign.Down, Loc.Percent(-down.Value), lessIsBetter ? Tone.Good : Tone.Bad),
    };

    private static Aside Trend(Compared compared, string caption)
    {
        var (sign, text, tone) = Change(compared.Percent);
        return new Aside(sign, text ?? "", tone, caption);
    }

    /// <summary>A period against the one before it; with nothing before it, what came today.</summary>
    private static Aside Against(Compared? compared, IReadOnlyList<DayCount> daily)
    {
        if (compared is { Percent: not null }) return Trend(compared, Loc.Get("Widget_Before_" + Period(daily.Count)));
        return new Aside(WidgetSign.None, daily.Count == 0 ? "" : Loc.Count(daily[^1].Count), Tone.Quiet, Loc.Get("Widget_TodayWord")) { Plain = true };
    }

    private static WidgetStat Stat(string key, string value) => new(Loc.Get("Widget_Stat_" + key), value);

    private static WidgetStat Stat(string key, Compared compared)
    {
        var (sign, change, tone) = Change(compared.Percent);
        return new WidgetStat(Loc.Get("Widget_Stat_" + key), Loc.Count(compared.Count), sign, tone, change);
    }

    // ---- Days and times ----

    /// <summary>The nearest of the three periods: an older server answers with thirty days whatever was asked.</summary>
    private static int Period(int days) => days <= 7 ? 7 : days <= 30 ? 30 : 90;

    private static string Last(int days) => Loc.Get("Widget_Last_" + Period(days));

    private static string Digits(string text) => Loc.IsArabic ? Loc.ToArabicDigits(text) : text;

    private static string ShortDay(DateOnly day) => Digits(day.ToString("d MMM", CultureInfo.CurrentUICulture));

    /// <summary>"Tue 22 Dec": the day a point stands for</summary>
    private static string FullDay(DateOnly day) => Digits(day.ToString(Loc.IsArabic ? "dddd d MMMM" : "ddd d MMM", CultureInfo.CurrentUICulture));

    /// <summary>In a list of the last days: "Today", "Yesterday", then the weekday and the date.</summary>
    private static string DayName(DateOnly day, DateOnly today) =>
        day == today ? Loc.Get("Widget_TodayWord") : day == today.AddDays(-1) ? Loc.Get("Widget_YesterdayWord") : Digits(day.ToString(Loc.IsArabic ? "dddd d MMM" : "ddd d MMM", CultureInfo.CurrentUICulture));

    /// <summary>How long, in its largest unit: "3 days", "5 hours", "12 minutes".</summary>
    internal static string Span(TimeSpan span) =>
        span.TotalHours >= 48 ? Loc.Format("Widget_Days", (long)span.TotalDays)
        : span.TotalMinutes >= 60 ? Loc.Format("Widget_Hours", (long)span.TotalHours)
        : Loc.Format("Widget_Minutes", (long)Math.Max(1, span.TotalMinutes));

    /// <summary>How long ago something began: "3 days", «منذ ٣ أيام».</summary>
    private static string Age(TimeSpan span) => Loc.Format("Widget_Age", Span(span));

    // ---- Charts ----

    private static BarChart Bars(IReadOnlyList<DayCount> daily, int days, string what)
    {
        var shown = daily.TakeLast(days).ToList();
        return new BarChart(shown.Select(d => (double)d.Count).ToList(), DayLabel(shown), Today(shown), Top(shown.Select(d => d.Count))) { Tips = Tips(shown, what) };
    }

    private static LineChart Line(IReadOnlyList<DayCount> daily, string what) =>
        new(daily.Select(d => (double)d.Count).ToList(), DayLabel(daily), Today(daily), Top(daily.Select(d => d.Count))) { Tips = Tips(daily, what) };

    private static List<WidgetTip> Tips(IReadOnlyList<DayCount> daily, string what) => daily.Select(d => new WidgetTip(FullDay(d.Day), [(what, Loc.Number(d.Count))])).ToList();

    private static string? Top(IEnumerable<long> values) => values.DefaultIfEmpty().Max() is > 0 and var most ? Loc.Count(most) : null;

    private static string DayLabel(IReadOnlyList<DayCount> daily) => daily.Count == 0 ? "" : ShortDay(daily[0].Day);
    private static string Today(IReadOnlyList<DayCount> daily) => daily.Count == 0 ? "" : Loc.Format("Widget_Today", Loc.Count(daily[^1].Count));

    // ---- Lists ----

    /// <summary>The last days one by one, the latest first, each with its bar.</summary>
    private static WidgetList EachDay(IReadOnlyList<DayCount> daily, int most)
    {
        var shown = daily.TakeLast(most).Reverse().ToList();
        var longest = shown.Select(d => d.Count).DefaultIfEmpty().Max();
        return new WidgetList(Loc.Get("Widget_List_EachDay"), shown.Select(d => new WidgetRow(DayName(d.Day, daily[^1].Day), Loc.Number(d.Count), Part(d.Count, longest))).ToList());
    }

    /// <summary>What was counted by kind, the largest first, each with its part of the whole.</summary>
    private static WidgetList Parts(string title, string words, IReadOnlyList<KeyCount> parts, int most)
    {
        var all = parts.Sum(p => p.Count);
        var longest = parts.Select(p => p.Count).DefaultIfEmpty().Max();
        return new WidgetList(Loc.Get("Widget_List_" + title), parts.OrderByDescending(p => p.Count).Take(most).Select(p =>
        {
            var name = Loc.Get(words + p.Key);
            return new WidgetRow(name, Loc.Count(p.Count), Part(p.Count, longest)) { Tip = new WidgetTip(name, [(Loc.Get("Widget_Exactly"), Loc.Number(p.Count)), (Loc.Get("Widget_OfAll"), Loc.Percent(Part(p.Count, all) * 100))]) };
        }).ToList());
    }

    private static double Part(double of, double whole) => whole <= 0 ? 0 : of / whole;

    /// <summary>The first of these words the translations have, else the last: a newer server may name something this app does not know.</summary>
    private static string Known(string key, string otherwise) => Loc.Get(key) is var text && text != key ? text : otherwise;

    // ---- Without figures ----

    private static WidgetFace Absent(WidgetFace face, SectionState state) => face with
    {
        Message = state switch
        {
            SectionState.Forbidden => Notice(WidgetSign.Lock, "Forbidden", "Forbidden_" + face.Kind),
            SectionState.NotConfigured => Notice(WidgetSign.Level, "NotConfigured"),
            SectionState.NotReady => Notice(WidgetSign.Clock, "NotReady"),
            SectionState.NotThere => Notice(WidgetSign.Clock, "NotThere"),
            _ => Notice(WidgetSign.Warning, "Failed", button: "TryAgain", action: WidgetAction.Refresh),
        },
    };

    private static WidgetFace Stopped(WidgetFace face, WidgetProblem problem) => face with
    {
        Message = problem switch
        {
            WidgetProblem.SignedOut => Notice(WidgetSign.Key, "SignedOut", button: "SignIn", action: WidgetAction.SignIn),
            WidgetProblem.NeedsPasskey => Notice(WidgetSign.Key, "Passkey", button: "OpenAdmin", action: WidgetAction.OpenInAdmin),
            WidgetProblem.NotStaff => Notice(WidgetSign.Lock, "NotStaff"),
            WidgetProblem.NotThere => Notice(WidgetSign.Clock, "NotThere"),
            WidgetProblem.Offline => Notice(WidgetSign.Offline, "Offline", button: "TryAgain", action: WidgetAction.Refresh),
            _ => Notice(WidgetSign.Warning, "Failed", button: "TryAgain", action: WidgetAction.Refresh),
        },
    };

    private static WidgetMessage Notice(WidgetSign sign, string key, string? body = null, string? button = null, WidgetAction action = WidgetAction.None) =>
        new(sign, Loc.Get($"Widget_{key}_Title"), Loc.Get("Widget_" + (body ?? key + "_Body")), button is null ? null : Loc.Get("Widget_" + button), action);

    /// <summary>When the figures are from. Always said; with a sign when they are old, held or the connection is gone.</summary>
    private static (WidgetSign, string) StampOf(WidgetFigures figures, bool held, WidgetProblem problem, DateTimeOffset now)
    {
        var local = figures.AsOf.LocalDateTime;
        var sign = problem == WidgetProblem.Offline ? WidgetSign.Offline : problem != WidgetProblem.None || held || now - figures.AsOf >= Old ? WidgetSign.Clock : WidgetSign.None;
        return (sign, local.Date == now.LocalDateTime.Date ? Loc.Time(local) : ShortDay(DateOnly.FromDateTime(local)));
    }

    // ---- In words ----

    private static string Spoken(WidgetFace face)
    {
        var parts = new List<string> { face.Label, face.Context };
        if (face.Environment is { } environment) parts.Add(environment);
        if (face.Loading) parts.Add(Loc.Get("Widget_Loading"));
        if (face.Message is { } message) parts.AddRange([message.Title, message.Body]);
        if (face.Headline is { } headline) parts.Add(headline.ToString());
        if (face.Pill is { } pill) parts.Add(pill);
        if (face.Aside is { } aside) parts.Add(Changed(aside.Sign, aside.Figure) is { } change ? aside.Caption + Comma + change : (aside.Figure + " " + aside.Caption).Trim());
        if (face.Meter is { } meter) parts.Add(meter.Caption);
        if (face.Chart is MonthChart { BudgetLabel: { } budget }) parts.Add(budget);
        else if (face.Chart is LineChart or BarChart) parts.Add(face.Chart.To);
        parts.AddRange(face.Stats.Select(s => s.Label + " " + s.Value + (s.Change is { } by && Changed(s.Sign, by) is { } change ? Comma + change : "")));
        foreach (var list in face.Lists)
        {
            if (list.Title is not null) parts.Add(list.Title);
            parts.AddRange(list.Rows.Select(r => string.Join(" ", new[] { r.Name, r.Under, r.Note, r.ValueToned ? Changed(r.Sign, r.Value) ?? r.Value : r.Value }.Where(t => !string.IsNullOrEmpty(t)))));
        }
        if (face.Stamp is { } stamp) parts.Add(Loc.Format("Widget_Updated", stamp.Text));
        return string.Join(Comma, parts.Where(p => p.Length > 0));
    }

    /// <summary>An arrow in words; null when the sign is no arrow.</summary>
    private static string? Changed(WidgetSign sign, string figure) => sign switch
    {
        WidgetSign.Up => Loc.Format("Widget_Spoken_Up", figure),
        WidgetSign.Down => Loc.Format("Widget_Spoken_Down", figure),
        WidgetSign.Level => Loc.Get("Widget_Spoken_Same"),
        _ => null,
    };

    internal static string Comma => Loc.IsArabic ? "، " : ", ";
}
