using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>What is being watched: live streams, playback and the most viewed videos.</summary>
internal static partial class WidgetFaces
{
    private static WidgetFace Live(WidgetFace face, LiveFigures live, DateTimeOffset now)
    {
        var small = face.Size == WidgetSize.Small;
        var large = face.Size == WidgetSize.Large;
        string Named(string? title) => title ?? Loc.Get("Widget_Live_Private");
        string For(DateTimeOffset since) => Span(now - since);
        WidgetRow Now(LiveNow s) => new(Named(s.Title), s.Viewers is { } watching ? Loc.Count(watching) : "–", Note: small || large ? null : Age(now - s.StartedAt))
        {
            Sign = WidgetSign.Dot, Tone = Tone.Bad,
            Under = large ? Loc.Format("Widget_Live_For", For(s.StartedAt), Loc.Count(s.Peak)) : small ? Age(now - s.StartedAt) : null,
            Tip = new WidgetTip(Named(s.Title), [(Loc.Get("Widget_Live_Watching"), s.Viewers is { } v ? Loc.Number(v) : "–"), (Loc.Get("Widget_Live_Peak"), Loc.Number(s.Peak)), (Loc.Get("Widget_Live_Since"), Loc.When(s.StartedAt.LocalDateTime))]),
        };
        WidgetRow Next(LiveNext s) => new(s.Title, small || large ? "" : Loc.When(s.At.LocalDateTime)) { Sign = WidgetSign.Clock, Under = small || large ? Loc.When(s.At.LocalDateTime) : null };
        WidgetRow Ended(LiveLast s) => new(Named(s.Title), small ? "" : large ? Loc.Count(s.Peak) : Loc.When(s.EndedAt.LocalDateTime))
        {
            Sign = WidgetSign.Check,
            Under = small ? Loc.When(s.EndedAt.LocalDateTime) : large ? Loc.Format("Widget_Live_Ended", Loc.When(s.EndedAt.LocalDateTime), Span(s.EndedAt - s.StartedAt)) : null,
            Tip = new WidgetTip(Named(s.Title), [(Loc.Get("Widget_Live_Peak"), Loc.Number(s.Peak)), (Loc.Get("Widget_Live_Lasted"), Span(s.EndedAt - s.StartedAt))]),
        };
        WidgetList List(string title, IEnumerable<WidgetRow> rows) => new(large ? Loc.Get("Widget_List_" + title) : null, rows.ToList());

        if (live.Live > 0)
        {
            var known = live.Now.Where(s => s.Viewers is not null).ToList();
            face = known.Count == 0
                ? face with { Headline = Count(live.Live), Context = Loc.Get("Widget_Live_OnAir") }
                : face with { Headline = Count(known.Sum(s => s.Viewers!.Value)), Context = Loc.Get("Widget_Live_WatchingNow"), Aside = new Aside(WidgetSign.Dot, small ? "" : Loc.Number(live.Live), Tone.Bad, Loc.Format(small ? "Widget_Live_Streams" : "Widget_Live_StreamsCaption", live.Live)) { Plain = true } };
            var lists = new List<WidgetList> { List("OnAir", live.Now.Take(small ? 2 : large ? 4 : 3).Select(Now)) };
            if (large && live.Next.Count > 0) lists.Add(List("Next", live.Next.Take(2).Select(Next)));
            if (large && live.Last.Count > 0) lists.Add(List("Finished", live.Last.Take(Math.Max(1, 6 - live.Now.Count - Math.Min(2, live.Next.Count))).Select(Ended)));
            return face with { Lists = lists };
        }
        if (live.Next.Count == 0 && live.Last.Count == 0) return face with { Message = Notice(WidgetSign.Broadcast, "Live_Nothing") };
        face = face with { Headline = Say(Loc.Get("Widget_Live_None")), Context = "" };
        if (small) return face with { Lists = [List("Next", live.Next.Count > 0 ? [Next(live.Next[0])] : [Ended(live.Last[0])])] };
        if (!large) return face with { Lists = [List("Next", live.Next.Take(2).Select(Next).Concat(live.Last.Select(Ended)).Take(3))] };
        List<WidgetList> ahead = [];
        if (live.Next.Count > 0) ahead.Add(List("Next", live.Next.Take(3).Select(Next)));
        if (live.Last.Count > 0) ahead.Add(List("Finished", live.Last.Take(6 - Math.Min(3, live.Next.Count)).Select(Ended)));
        return face with { Lists = ahead };
    }

    /// <summary>"1.2 s", "0.9 s"</summary>
    private static string Seconds(double? ms) => ms is { } value ? Loc.Format("Widget_Seconds", Loc.Decimal(value / 1000, 2)) : "–";

    private static string Hours(double ms) => Loc.Format("Widget_HoursShort", ms < 3_600_000 * 10 ? Loc.Decimal(ms / 3_600_000) : Loc.Count((long)Math.Round(ms / 3_600_000)));

    /// <summary>A small share, with the decimals that make it one: "0.42%"</summary>
    private static string Fine(double? share) => share is { } value ? Loc.Decimal(value * 100, 2) + (Loc.IsArabic ? "٪" : "%") : "–";

    private static WidgetFace Playback(WidgetFace face, PlaybackFigures playback)
    {
        var daily = playback.Daily.Select(d => new DayCount(d.Day, d.Plays)).ToList();
        face = face with { Context = Last(daily.Count) };
        var (now, full, before) = (playback.Now, playback.Full, playback.Previous);
        if (now.Plays == 0 && full.Plays == 0 && before.Plays == 0) return face with { Message = Notice(WidgetSign.Play, "NoPlays") };
        var (plays, watch, start, errors) = (Loc.Get("Widget_Plays"), Loc.Get("Widget_WatchTime"), Loc.Get("Widget_Start"), Loc.Get("Widget_PlayErrors"));
        face = face with
        {
            Headline = Count(now.Plays),
            HeadlineTip = ExactTip(face.Context, now.Plays),
            Aside = Against(new Compared(full.Plays, before.Plays), daily),
            Context = Exact(face.Context, now.Plays),
            Chart = Line(daily, plays) with { Tips = playback.Daily.Select(d => new WidgetTip(FullDay(d.Day), [(plays, Loc.Number(d.Plays)), (watch, Hours(d.WatchMs)), (start, Seconds(d.StartMs)), (errors, Loc.Number(d.Errors + d.Failures))])).ToList() },
        };
        if (face.Size != WidgetSize.Large) return face;
        WidgetRow Row(string name, string value, string earlier, double? current, double? previous, bool lessIsBetter)
        {
            var percent = current is { } c && previous is > 0 and var p ? (int?)Math.Round((c - p) * 100 / p) : null;
            var (sign, change, tone) = Change(percent, lessIsBetter);
            return new WidgetRow(name, value, Note: Loc.Format("Widget_Was", earlier)) { Sign = sign == WidgetSign.None ? WidgetSign.Level : sign, Tone = tone, Tip = change is null ? null : new WidgetTip(name, [(Loc.Get("Widget_Stat_Change"), change)]) };
        }
        return face with
        {
            Chart = face.Chart! with { To = DayName(daily[^1].Day, daily[^1].Day), Latest = face.Chart.To },
            Under = new BarChart(playback.Daily.Select(d => (double)(d.Errors + d.Failures)).ToList(), "", "", null) { Quiet = true, Tone = Tone.Bad, Label = Loc.Get("Widget_ErrorsEachDay") },
            Lists = [new WidgetList(Loc.Get("Widget_List_Before_" + Period(daily.Count)),
            [
                Row(watch, Hours(full.WatchMs), Hours(before.WatchMs), full.WatchMs, before.WatchMs, false),
                Row(start, Seconds(full.StartMs), Seconds(before.StartMs), full.StartMs, before.StartMs, true),
                Row(Loc.Get("Widget_Buffering"), Fine(full.Buffering), Fine(before.Buffering), full.Buffering, before.Buffering, true),
                Row(errors, Loc.Count(full.Errors), Loc.Count(before.Errors), full.Errors, before.Errors, true),
                Row(Loc.Get("Widget_PlayFailures"), Loc.Count(full.Failures), Loc.Count(before.Failures), full.Failures, before.Failures, true),
            ])],
        };
    }

    private static WidgetFace Videos(WidgetFace face, VideosFigures videos)
    {
        face = face with { Context = Last(videos.Daily.Count) };
        if (videos.Views == 0) return face with { Message = Notice(WidgetSign.Ranking, "NoViews") };
        var views = Loc.Get("Widget_Views");
        WidgetRow Row(TopVideo video)
        {
            var (sign, change, tone) = Change(video.Compared.Percent);
            return new WidgetRow(video.Title, change ?? Loc.Get("Widget_NewWord"))
            {
                Sign = sign, Tone = tone, ValueToned = true, Picture = video.Id, Under = Loc.Format("Widget_ViewsCount", Loc.Count(video.Views)),
                Tip = new WidgetTip(video.Title, [(views, Loc.Number(video.Views)), (Loc.Get("Widget_Earlier_" + Period(videos.Daily.Count)), Loc.Number(video.Compared.Previous))]),
            };
        }
        var total = face with { Headline = Count(videos.Views), HeadlineTip = ExactTip(face.Context, videos.Views), Aside = Against(videos.Compared, videos.Daily), Chart = Line(videos.Daily, views) };
        if (face.Size == WidgetSize.Small || videos.Videos.Count == 0) return total;
        // A medium one is the list itself; the total is in its top line
        if (face.Size == WidgetSize.Medium) return face with { Context = Loc.Format("Widget_ViewsIn_" + Period(videos.Daily.Count), Loc.Count(videos.Views)), Lists = [new WidgetList(null, videos.Videos.Take(3).Select(Row).ToList())] };
        return total with { Context = Exact(face.Context, videos.Views), Lists = [new WidgetList(null, videos.Videos.Take(5).Select(Row).ToList())] };
    }
}
