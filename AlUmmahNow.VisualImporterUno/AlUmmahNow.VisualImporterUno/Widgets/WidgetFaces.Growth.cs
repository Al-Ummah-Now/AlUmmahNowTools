using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>Users, visits, the newsletter and what the site holds: figures that grow by the day.</summary>
internal static partial class WidgetFaces
{
    private static WidgetFace Users(WidgetFace face, UsersFigures users)
    {
        var week = users.Week ?? WidgetMath.Week(users.Daily);
        var small = face.Size == WidgetSize.Small;
        var all = Loc.Get("Widget_Context_Users");
        face = face with
        {
            Context = Exact(all, users.Total),
            Headline = Count(users.Total),
            HeadlineTip = ExactTip(all, users.Total),
            Aside = week is null ? null : Trend(week, week.Count == 0 ? Loc.Get("Widget_New7_None") : Loc.Format(small ? "Widget_New7Short" : "Widget_New7", Loc.Count(week.Count))),
            Chart = Bars(users.Daily, small ? 14 : 90, Loc.Get("Widget_NewAccounts")),
        };
        if (face.Size != WidgetSize.Large || users.Daily.Count == 0) return face;
        var days = Period(users.Daily.Count);
        var inPeriod = users.Compared ?? new Compared(users.Daily.Sum(d => d.Count), 0);
        List<WidgetStat> stats = [Stat("Today", Loc.Count(users.Daily[^1].Count))];
        if (week is not null) stats.Add(Stat("7", week));
        if (users.Month is { } month) stats.Add(Stat("30", month));
        if (days == 90 || users.Month is null) stats.Add(Stat(days.ToString(System.Globalization.CultureInfo.InvariantCulture), inPeriod));
        else stats.Add(Stat("Average", Average(users.Daily)));
        List<WidgetRow> glance = [];
        if (WidgetMath.Busiest(users.Daily) is { } busiest) glance.Add(new WidgetRow(Loc.Format("Widget_Busiest", ShortDay(busiest.Day)), Loc.Number(busiest.Count)));
        if (days == 90) glance.Add(new WidgetRow(Loc.Get("Widget_Stat_Average"), Average(users.Daily)));
        if (week is not null) glance.Add(new WidgetRow(Loc.Get("Widget_Earlier_7"), Loc.Number(week.Previous)));
        if (users.Month is { } m) glance.Add(new WidgetRow(Loc.Get("Widget_Earlier_30"), Loc.Number(m.Previous)));
        if (users.Creators is { } creators)
        {
            glance.Add(new WidgetRow(Loc.Get("Widget_Creators"), Loc.Number(creators.Total)));
            if (creators.NeedsTier > 0) glance.Add(new WidgetRow(Loc.Get("Widget_NeedsTier"), Loc.Number(creators.NeedsTier)) { Tone = Tone.Warn, ValueToned = true, Page = "/tier-requests" });
        }
        return face with { Stats = stats, SideBySide = true, Lists = [EachDay(users.Daily, 5), new WidgetList(Loc.Get("Widget_List_Glance"), glance.Take(5).ToList())] };
    }

    private static string Average(IReadOnlyList<DayCount> daily) => WidgetMath.Average(daily) is var average && average < 100 ? Loc.Decimal(average) : Loc.Count((long)Math.Round(average));

    private static WidgetFace Visits(WidgetFace face, VisitsFigures visits)
    {
        face = face with { Context = Last(visits.Daily.Count) };
        if (visits.Total == 0)
            return face with { Message = new WidgetMessage(WidgetSign.Eye, Loc.Get("Widget_NoVisits_Title"), Loc.Get("Widget_NoVisits_Body"), null, WidgetAction.None) };
        face = face with
        {
            Headline = Count(visits.Total),
            HeadlineTip = ExactTip(face.Context, visits.Total),
            Aside = Against(visits.Compared, visits.Daily),
            Chart = Line(visits.Daily, face.Label),
            Context = Exact(face.Context, visits.Total),
        };
        if (face.Size != WidgetSize.Large) return face;
        List<WidgetStat> stats = [Stat("Today", Loc.Count(visits.Daily[^1].Count))];
        if (WidgetMath.Week(visits.Daily) is { } week) stats.Add(Stat("7", week));
        stats.Add(Stat("Average", Average(visits.Daily)));
        if (visits.Devices.Sum(d => d.Count) is > 0 and var devices) stats.Add(Stat("Phones", Loc.Percent(100d * visits.Devices.Where(d => d.Key is "phone").Sum(d => d.Count) / devices)));
        var sources = Parts("Sources", "Widget_Source_", WidgetMath.SourceGroups(visits.Sources), 5);
        return visits.Landing.Count == 0 ? face with { Stats = stats, Lists = [sources] }
            : face with { Stats = stats, SideBySide = true, Lists = [sources, Parts("Landing", "Widget_Landing_", visits.Landing, 5)] };
    }

    private static WidgetFace Newsletter(WidgetFace face, NewsletterFigures newsletter, DateTimeOffset now)
    {
        var small = face.Size == WidgetSize.Small;
        var days = Period(newsletter.Daily.Count);
        var joined = newsletter.Compared;
        var all = Loc.Get("Widget_Context_Newsletter");
        face = face with
        {
            Context = Exact(all, newsletter.Total),
            Headline = Count(newsletter.Total),
            HeadlineTip = ExactTip(all, newsletter.Total),
            Aside = Trend(joined, small ? Loc.Format("Widget_New7Short", Loc.Count(joined.Count)) : Loc.Format("Widget_NewIn_" + days, Loc.Count(joined.Count))),
            Chart = Bars(newsletter.Daily, small ? 14 : 90, Loc.Get("Widget_NewSubscribers")),
        };
        if (face.Size != WidgetSize.Large || newsletter.Daily.Count == 0) return face;
        var languages = Parts("Languages", "Widget_Language_", [new KeyCount("ar", newsletter.Arabic), new KeyCount("en", newsletter.English)], 2);
        List<WidgetRow> more = [.. languages.Rows, new WidgetRow(Loc.Get("Widget_Earlier_" + days), Loc.Number(joined.Previous))];
        if (WidgetMath.Busiest(newsletter.Daily) is { } busiest) more.Add(new WidgetRow(Loc.Format("Widget_Busiest", ShortDay(busiest.Day)), Loc.Number(busiest.Count)));
        return face with
        {
            Stats =
            [
                Stat("Today", Loc.Count(newsletter.Daily[^1].Count)), Stat(days.ToString(System.Globalization.CultureInfo.InvariantCulture), joined), Stat("Left", Loc.Count(newsletter.Left)),
                Stat("LastSent", newsletter.LastSentAt is { } sent ? now - sent < TimeSpan.FromDays(1) ? Loc.Get("Widget_TodayWord") : ShortDay(DateOnly.FromDateTime(sent.LocalDateTime)) : Loc.Get("Widget_Never")),
            ],
            SideBySide = true,
            Lists = [EachDay(newsletter.Daily, 5), new WidgetList(Loc.Get("Widget_List_Glance"), more)],
        };
    }

    private static WidgetFace Content(WidgetFace face, ContentFigures content)
    {
        var small = face.Size == WidgetSize.Small;
        var daily = content.Daily.Select(d => new DayCount(d.Day, d.Videos + d.Shorts)).ToList();
        var days = Period(daily.Count);
        var added = content.Compared;
        var shown = content.Daily.TakeLast(small ? 14 : 90).ToList();
        var (videos, shorts) = (Loc.Get("Widget_Videos"), Loc.Get("Widget_Shorts"));
        WidgetTip Tip(UploadDay d) => new(FullDay(d.Day), [(videos, Loc.Number(d.Videos)), (shorts, Loc.Number(d.Shorts))]);
        face = face with
        {
            Context = Exact(videos, content.Videos),
            Headline = Count(content.Videos),
            HeadlineTip = ExactTip(videos, content.Videos),
            Aside = Trend(added, added.Count == 0 ? Loc.Get("Widget_NothingAdded") : Loc.Format(small ? "Widget_Added" : "Widget_AddedIn_" + days, Loc.Count(added.Count))),
            Chart = new StackChart(shown.Select(d => (double)d.Videos).ToList(), shown.Select(d => (double)d.Shorts).ToList(), false,
                shown.Count == 0 ? "" : ShortDay(shown[0].Day), Today(daily), Top(shown.Select(d => d.Videos + d.Shorts))) { Tips = shown.Select(Tip).ToList(), Legend = (videos, shorts) },
        };
        if (face.Size != WidgetSize.Large || daily.Count == 0) return face;
        List<WidgetRow> glance = [new WidgetRow(Loc.Get("Widget_Stat_Average"), Average(daily)), new WidgetRow(Loc.Get("Widget_Earlier_" + days), Loc.Number(added.Previous))];
        if (WidgetMath.Busiest(daily) is { } busiest) glance.Add(new WidgetRow(Loc.Format("Widget_Busiest", ShortDay(busiest.Day)), Loc.Number(busiest.Count)));
        if (content.Storage is { } storage)
        {
            glance.Add(new WidgetRow(Loc.Get("Widget_Files"), Loc.Count(storage.Objects)));
            if (storage.Daily.Count > 7) glance.Add(new WidgetRow(Loc.Get("Widget_StorageWeek"), Loc.Bytes((long)Math.Max(0, storage.Bytes - storage.Daily[^8].Bytes))));
        }
        var each = EachDay(daily, 5);
        return face with
        {
            Stats = [Stat("Shorts", Loc.Count(content.Shorts)), Stat("Channels", Loc.Count(content.Channels)), Stat("Today", Loc.Count(daily[^1].Count)), .. content.Storage is { } s ? new[] { Stat("Storage", Loc.Bytes((long)s.Bytes)) } : []],
            SideBySide = true,
            Lists = [each with { Rows = each.Rows.Select((r, i) => r with { Tip = Tip(content.Daily[^(i + 1)]) }).ToList() }, new WidgetList(Loc.Get("Widget_List_Glance"), glance)],
        };
    }
}
