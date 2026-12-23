using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>How a widget is drawn, apart from what it says.</summary>
/// <param name="Opacity">Of the panel only, 0 to 1. Text and charts are always solid.</param>
/// <param name="Tools">The pointer is over it: its three buttons show</param>
/// <param name="Hot">The button under the pointer</param>
/// <param name="Hover">The point or the line under the pointer, whose exact figures show</param>
/// <param name="Pictures">A video's picture by its ID; null while there is none</param>
internal readonly record struct WidgetLook(bool Dark, float Opacity, bool Tools = false, WidgetAction Hot = WidgetAction.None, bool Busy = false, WidgetHover Hover = default, Func<string, SKImage?>? Pictures = null);

/// <summary>A place on a widget that can be pressed.</summary>
/// <param name="Page">The admin page it opens, for <see cref="WidgetAction.OpenPage"/></param>
internal readonly record struct WidgetTarget(WidgetAction Action, SKRect Area, string? Page = null);

/// <summary>
/// Draws a widget onto a transparent canvas, in effective pixels; the canvas is scaled for the screen. The panel stands
/// <see cref="Halo"/> inside the picture, which leaves room for its shadow. Nothing here knows of windows: the desktop, the
/// app's previews and the review pictures are the same drawing.
/// </summary>
internal static class WidgetPainter
{
    public const int Halo = 12;
    private const float Radius = 22;

    /// <summary>The whole picture's size in effective pixels, shadow included.</summary>
    public static (int Width, int Height) PictureOf(WidgetSize size)
    {
        var (width, height) = WidgetPlacer.SizeOf(size);
        return (width + 2 * Halo, height + 2 * Halo);
    }

    public static SKImage Render(WidgetFace face, WidgetLook look, float scale)
    {
        var (width, height) = PictureOf(face.Size);
        using var surface = SKSurface.Create(new SKImageInfo((int)Math.Round(width * scale), (int)Math.Round(height * scale), SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        Paint(surface.Canvas, face, look, scale);
        return surface.Snapshot();
    }

    public static void Paint(SKCanvas canvas, WidgetFace face, WidgetLook look, float scale)
    {
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(Halo, Halo);
        new Drawing(canvas, face, look, scale).All();
        canvas.Restore();
    }

    /// <summary>What can be pressed, in effective pixels from the panel's corner, in reading order.</summary>
    public static IReadOnlyList<WidgetTarget> Targets(WidgetFace face, bool tools)
    {
        var targets = new List<WidgetTarget>();
        if (face.Message is { Button: not null } message) targets.Add(new WidgetTarget(message.Action, ButtonArea(face, message)));
        var width = WidgetPlacer.SizeOf(face.Size).Width;
        foreach (var place in new FaceLayout(face).Rows)
            if (place.Row.Page is { } page) targets.Add(new WidgetTarget(WidgetAction.OpenPage, face.RightToLeft ? new SKRect(width - place.Area.Right, place.Area.Top, width - place.Area.Left, place.Area.Bottom) : place.Area, page));
        if (tools)
            for (var i = 0; i < Tools.Length; i++) targets.Add(new WidgetTarget(Tools[i], ToolArea(face, i)));
        return targets;
    }

    internal static readonly WidgetAction[] Tools = [WidgetAction.Refresh, WidgetAction.OpenInAdmin, WidgetAction.Menu];

    private const float ToolSize = 30;

    private static SKRect ToolArea(WidgetFace face, int index)
    {
        var (width, _) = WidgetPlacer.SizeOf(face.Size);
        var fromEnd = 11 + (Tools.Length - 1 - index) * (ToolSize + 2);
        var left = face.RightToLeft ? fromEnd : width - fromEnd - ToolSize;
        return SKRect.Create(left, 12, ToolSize, ToolSize);
    }

    private static float Pad(WidgetFace face) => face.Size == WidgetSize.Small ? 18 : 22;

    private static SKRect ButtonArea(WidgetFace face, WidgetMessage message)
    {
        var (width, height) = WidgetPlacer.SizeOf(face.Size);
        var w = WidgetText.Width(message.Button!, 15, TextWeight.SemiBold) + 32;
        var x = Pad(face);
        return SKRect.Create(face.RightToLeft ? width - x - w : x, height - Pad(face) - 36, w, 36);
    }

    private sealed class Drawing(SKCanvas canvas, WidgetFace face, WidgetLook look, float scale)
    {
        private readonly WidgetPalette _p = WidgetPalette.Of(look.Dark, look.Opacity);
        private readonly bool _rtl = face.RightToLeft;
        private readonly float _w = WidgetPlacer.SizeOf(face.Size).Width;
        private readonly float _h = WidgetPlacer.SizeOf(face.Size).Height;
        private readonly float _pad = Pad(face);
        private readonly FaceLayout _l = new(face);
        private bool Small => face.Size == WidgetSize.Small;
        private bool Large => face.Size == WidgetSize.Large;
        /// <summary>One physical pixel</summary>
        private float Hair => 1 / scale;

        /// <summary>Where the pattern has to be quiet: words, signs, buttons and what is seen through, in the picture's own coordinates</summary>
        private readonly List<SKRect> _words = [];

        public void All()
        {
            // What the widget says is drawn first and kept, so the panel's pattern is quiet behind every word
            var panel = canvas;
            using var recorder = new SKPictureRecorder();
            canvas = recorder.BeginRecording(new SKRect(-Halo, -Halo, _w + Halo, _h + Halo));
            Contents();
            using var contents = recorder.EndRecording();
            canvas = panel;
            Panel();
            canvas.DrawPicture(contents);
        }

        private void Contents()
        {
            Header();
            if (face.Loading) Skeleton();
            else if (face.Message is { } message) Message(message);
            else Figures();
        }

        // ---- The panel ----

        private void Panel()
        {
            var rect = new SKRect(0, 0, _w, _h);
            using var shape = new SKRoundRect(rect, Radius);
            // The shadow lies outside the panel only, so a translucent panel is not darkened by its own shadow
            canvas.Save();
            canvas.ClipRoundRect(shape, SKClipOperation.Difference, antialias: true);
            using (var shadow = new SKPaint { IsAntialias = true, Color = SKColors.Black.WithAlpha(look.Dark ? (byte)110 : (byte)70), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4.5f) })
            {
                using var cast = new SKRoundRect(new SKRect(1, 3, _w - 1, _h + 2), Radius);
                canvas.DrawRoundRect(cast, shadow);
            }
            canvas.Restore();

            canvas.Save();
            canvas.ClipRoundRect(shape, SKClipOperation.Intersect, antialias: true);
            using (var fill = new SKPaint { Color = _p.Surface.WithAlpha((byte)Math.Round(255 * look.Opacity)) }) canvas.DrawRect(rect, fill);
            WidgetPattern.Paint(canvas, _w, _h, _rtl, _p.Motif, _words);
            // The lantern's light, from the corner the label starts in
            var lamp = new SKPoint(X(0), 0);
            using (var light = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(lamp, _w * 0.72f, [_p.Accent.WithAlpha(look.Dark ? (byte)20 : (byte)16), _p.Accent.WithAlpha(0)], SKShaderTileMode.Clamp) })
                canvas.DrawRect(rect, light);
            canvas.Restore();

            // The gold edge along the top that fades into the outline, as on the app's cards
            using var edge = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1, Hair),
                Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, _h),
                    look.Dark ? [_p.Accent.WithAlpha(190), _p.Motif.WithAlpha(64), _p.TextMuted.WithAlpha(46)] : [_p.Motif.WithAlpha(230), _p.Motif.WithAlpha(120), _p.Outline.WithAlpha(80)],
                    [0, 0.35f, 1], SKShaderTileMode.Clamp),
            };
            using var line = new SKRoundRect(SKRect.Inflate(rect, -0.5f, -0.5f), Radius - 0.5f);
            canvas.DrawRoundRect(line, edge);
        }

        // ---- The top line ----

        private void Header()
        {
            const float middle = FaceLayout.HeaderMiddle;
            Sign(SignOf(face.Kind), new SKPoint(X(_pad + 9), middle), 18, look.Dark ? _p.Accent : _p.Edge);
            var end = look.Tools ? _w - 11 - Tools.Length * (ToolSize + 2) : _w - _pad;
            var at = _pad + 26f;
            // A small widget's buttons may need the label's place; its sign stays
            if (at + WidgetText.Width(face.Label, 15.5f, TextWeight.SemiBold) <= end) at += Text(face.Label, at, middle + 5.5f, 15.5f, TextWeight.SemiBold, _p.Text);
            if (look.Tools)
            {
                for (var i = 0; i < Tools.Length; i++) Tool(Tools[i], ToolArea(face, i));
                _words.Add(SKRect.Union(ToolArea(face, 0), ToolArea(face, Tools.Length - 1)));
            }
            else
            {
                if (face.Stamp is { } stamp && WidgetText.Width(stamp.Text, 12.5f, TextWeight.Regular) is var width && at + 10 + width + (stamp.Sign == WidgetSign.None ? 0 : 19) <= end)
                {
                    var old = stamp.Sign != WidgetSign.None;
                    TextToEnd(stamp.Text, end, middle + 4.5f, 12.5f, old ? TextWeight.Medium : TextWeight.Regular, old ? _p.TextSecondary : _p.TextMuted);
                    if (old) Sign(stamp.Sign, new SKPoint(X(end - width - 12), middle), 13, _p.TextSecondary);
                    end -= width + (old ? 27 : 9);
                }
                if (face.Pill is { } pill && at + 20 + WidgetText.Width(pill, 12, TextWeight.SemiBold) <= end) end -= Pill(pill, end, middle, _p.TextSecondary, _p.Outline) + 8;
            }

            if (face.Environment is { } environment)
            {
                var width = WidgetText.Width(environment, 12, TextWeight.SemiBold) + 14;
                if (at + 8 + width <= end)
                {
                    Pill(environment, at + 8 + width, middle, _p.OnPrimary, _p.Primary, filled: true);
                    at += 8 + width;
                }
            }
            // Cut rather than left out when it is a sentence (an open incident); a stump of a word says nothing
            var room = end - 8 - at - 9;
            if (!Small && room >= Math.Min(90, WidgetText.Width(face.Context, 14, TextWeight.Regular))) Text(Fit(face.Context, 14, TextWeight.Regular, room), at + 9, middle + 5, 14, TextWeight.Regular, _p.TextMuted);
        }

        private static WidgetSign SignOf(WidgetKind kind) => kind switch
        {
            WidgetKind.Users => WidgetSign.People,
            WidgetKind.Visits => WidgetSign.Eye,
            WidgetKind.Costs => WidgetSign.Coin,
            WidgetKind.Attention => WidgetSign.Bell,
            WidgetKind.Health => WidgetSign.Pulse,
            WidgetKind.Live => WidgetSign.Broadcast,
            WidgetKind.Playback => WidgetSign.Play,
            WidgetKind.Videos => WidgetSign.Ranking,
            WidgetKind.Content => WidgetSign.Film,
            WidgetKind.Jobs => WidgetSign.Gear,
            WidgetKind.Cloud => WidgetSign.Cloud,
            _ => WidgetSign.Mail,
        };

        private float Pill(string text, float end, float middle, SKColor ink, SKColor line, bool filled = false)
        {
            var width = WidgetText.Width(text, 12, TextWeight.SemiBold) + 14;
            using var shape = new SKRoundRect(Mirrored(SKRect.Create(end - width, middle - 10, width, 20)), 10);
            using var paint = new SKPaint { IsAntialias = true, Style = filled ? SKPaintStyle.Fill : SKPaintStyle.Stroke, StrokeWidth = 1, Color = filled ? line : line.WithAlpha(130) };
            canvas.DrawRoundRect(shape, paint);
            Text(text, end - width + 7, middle + 4.2f, 12, TextWeight.SemiBold, ink);
            return width;
        }

        private void Tool(WidgetAction action, SKRect area)
        {
            var hot = look.Hot == action;
            if (hot)
            {
                using var back = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(look.Dark ? (byte)90 : (byte)60) };
                canvas.DrawRoundRect(area, 8, 8, back);
            }
            using var ink = Stroke(hot ? _p.Text : _p.TextSecondary, 1.6f);
            using var fill = new SKPaint { IsAntialias = true, Color = ink.Color };
            var (x, y) = (area.MidX, area.MidY);
            switch (action)
            {
                case WidgetAction.Refresh:
                    using (var arc = new SKPath())
                    {
                        arc.AddArc(SKRect.Create(x - 6, y - 6, 12, 12), -50, 290);
                        ink.Color = look.Busy ? ink.Color.WithAlpha(110) : ink.Color;
                        canvas.DrawPath(arc, ink);
                    }
                    fill.Color = ink.Color;
                    Shape(fill, (x + 1.4f, y - 8.2f), (x + 7.2f, y - 6.6f), (x + 3, y - 1.8f));
                    break;
                case WidgetAction.OpenInAdmin:
                    var side = _rtl ? -1 : 1;
                    Lines(ink, (x - side * 1, y - 5), (x - side * 5.5f, y - 5), (x - side * 5.5f, y + 5.5f), (x + side * 5, y + 5.5f), (x + side * 5, y + 1));
                    Lines(ink, (x + side * 2.5f, y - 6.5f), (x + side * 6.5f, y - 6.5f), (x + side * 6.5f, y - 2.5f));
                    Lines(ink, (x + side * 6.2f, y - 6.2f), (x - side * 0.5f, y + 0.5f));
                    break;
                default:
                    for (var i = -1; i <= 1; i++) canvas.DrawCircle(x + i * 5.2f, y, 1.6f, fill);
                    break;
            }
        }

        // ---- Figures ----

        private void Figures()
        {
            if (face.Headline is { } headline)
            {
                var end = _w - _pad;
                var aside = Small ? 0 : AsideWidth();
                // A long figure gets smaller, never cut and never into its neighbour
                var size = _l.HeadlineSize;
                var width = HeadlineWidth(headline, size);
                var room = end - _pad - (aside > 0 ? aside + 18 : 0);
                if (width > room) size *= room / width;
                DrawHeadline(headline, size, _l.HeadlineBaseline);
                if (Small) SmallAside();
                else Aside(end, _l.HeadlineBaseline);
            }
            if (_l.Meter is { } track && face.Meter is { } meter) Meter(meter, track);
            if (_l.Chart is { } area && face.Chart is { } chart) Chart(area, chart);
            if (_l.Stats is { } stats) Stats(stats);
            if (_l.Rule is { } rule)
                using (var line = Stroke(_p.Outline.WithAlpha(60), 1)) canvas.DrawLine(_pad, rule, _w - _pad, rule, line);
            foreach (var (text, place) in _l.Titles) Text(Fit(text, FaceLayout.TitleText, TextWeight.SemiBold, place.Width), place.Left, place.Top + 12, FaceLayout.TitleText, TextWeight.SemiBold, _p.TextMuted);
            Rows();
            if (look.Hover.Part != FacePart.None) Hover(look.Hover);
        }

        private static float Lesser(float size) => size * 0.5f;

        private float HeadlineWidth(Headline h, float size) =>
            (h.Before.Length > 0 ? WidgetText.Width(h.Before, Lesser(size), TextWeight.SemiBold) + 2 : 0)
            + WidgetText.Width(h.Number, size, TextWeight.SemiBold) + (h.Cents.Length > 0 ? WidgetText.Width(h.Cents, Lesser(size), TextWeight.SemiBold) + 2 : 0) + (h.After.Length > 0 ? WidgetText.Width(h.After, Lesser(size), TextWeight.SemiBold) + 2 : 0);

        private void DrawHeadline(Headline h, float size, float baseline)
        {
            var at = _pad - size * 0.03f;
            // The currency sign hangs at the top of the figure, as on a price; the cents and the scale word stand on its line
            if (h.Before.Length > 0) at += Text(h.Before, at, baseline - size * 0.33f, Lesser(size), TextWeight.SemiBold, _p.TextMuted) + 2;
            // The cents stand to the right of the dollars in Arabic too: a number runs left to right in both languages
            var cents = h.Cents.Length > 0 ? WidgetText.Width(h.Cents, Lesser(size), TextWeight.SemiBold) + 2 : 0;
            var number = WidgetText.Width(h.Number, size, TextWeight.SemiBold);
            Text(h.Number, _rtl ? at + cents : at, baseline, size, TextWeight.SemiBold, _p.Text);
            if (cents > 0) Text(h.Cents, _rtl ? at : at + number + 2, baseline, Lesser(size), TextWeight.SemiBold, _p.TextMuted);
            at += number + cents + 2;
            if (h.After.Length > 0) Text(h.After.Trim('\u00A0'), at + (h.After[0] == '\u00A0' ? size * 0.12f : 0), baseline, Lesser(size), TextWeight.SemiBold, _p.TextMuted);
        }

        private const float FigureSize = 18, CaptionSize = 13.5f;

        private float AsideWidth() => face.Aside is not { } a ? 0 : Math.Max(
            WidgetText.Width(a.Figure, FigureSize, TextWeight.SemiBold) + (a.Sign == WidgetSign.None ? 0 : 20),
            WidgetText.Width(a.Caption, CaptionSize, TextWeight.Regular));

        private SKColor Of(Tone tone) => tone switch { Tone.Good => _p.Success, Tone.Bad => _p.Error, Tone.Warn => _p.Warning, _ => _p.TextSecondary };

        private void Aside(float end, float baseline)
        {
            if (face.Aside is not { } aside) return;
            TextToEnd(aside.Caption, end, baseline, CaptionSize, TextWeight.Regular, _p.TextMuted);
            if (aside.Figure.Length == 0) return;
            TextToEnd(aside.Figure, end, baseline - 21, FigureSize, TextWeight.SemiBold, aside.Plain ? _p.Text : Of(aside.Tone));
            if (aside.Sign != WidgetSign.None)
                Sign(aside.Sign, new SKPoint(X(end - WidgetText.Width(aside.Figure, FigureSize, TextWeight.SemiBold) - 12), baseline - 27), 14, Of(aside.Tone));
        }

        private void SmallAside()
        {
            if (face.Aside is not { } aside) return;
            const float baseline = 118;
            if (face.Meter is { } meter)
            {
                Text(meter.Caption, _pad, baseline, 14, TextWeight.Regular, aside.Tone == Tone.Bad ? _p.Error : _p.TextMuted);
                return;
            }
            var at = _pad;
            if (aside.Sign != WidgetSign.None)
            {
                Sign(aside.Sign, new SKPoint(X(at + 6), baseline - 5), 13, Of(aside.Tone));
                at += 18;
            }
            if (aside.Figure.Length > 0) at += Text(aside.Figure, at, baseline, 14.5f, TextWeight.SemiBold, aside.Plain ? _p.Text : Of(aside.Tone)) + 7;
            var room = _w - _pad - at;
            var size = Math.Clamp(14 * room / Math.Max(1, WidgetText.Width(aside.Caption, 14, TextWeight.Regular)), 12.5f, 14);
            Text(Fit(aside.Caption, size, TextWeight.Regular, room), at, baseline, size, TextWeight.Regular, _p.TextMuted);
        }

        private void Stats(SKRect area)
        {
            var width = area.Width / face.Stats.Count;
            for (var i = 0; i < face.Stats.Count; i++)
            {
                var stat = face.Stats[i];
                // The first stands on the margin, and each of the others a little after its divider
                var left = area.Left + i * width + (i == 0 ? 0 : 12);
                if (i > 0)
                    using (var line = Stroke(_p.Outline.WithAlpha(60), 1)) canvas.DrawLine(X(area.Left + i * width), area.Top + 2, X(area.Left + i * width), area.Bottom - 1, line);
                var room = area.Left + (i + 1) * width - left - 6;
                Text(Fit(stat.Label, 12.5f, TextWeight.Regular, room), left, area.Top + 12, 12.5f, TextWeight.Regular, _p.TextMuted);
                var change = stat.Change is null ? 0 : WidgetText.Width(stat.Change, 12.5f, TextWeight.SemiBold) + 20;
                var size = Math.Min(19, 19 * (room - change) / Math.Max(1, WidgetText.Width(stat.Value, 19, TextWeight.SemiBold)));
                var at = left + Text(stat.Value, left, area.Top + 35, size, TextWeight.SemiBold, stat.Tone == Tone.Bad && stat.Change is null ? _p.Error : _p.Text) + 7;
                if (stat.Change is null) continue;
                Sign(stat.Sign, new SKPoint(X(at + 4.5f), area.Top + 29), 9.5f, Of(stat.Tone));
                Text(stat.Change, at + 12, area.Top + 34, 12.5f, TextWeight.SemiBold, Of(stat.Tone));
            }
        }

        // ---- Lists ----

        private void Rows()
        {
            foreach (var list in _l.Rows.GroupBy(r => (r.Area.Left, Stacked: face.SideBySide ? 0 : ListOf(r.Index))))
            {
                var rows = list.ToList();
                var values = rows.Max(r => WidgetText.Width(r.Row.Value, FaceLayout.RowText, TextWeight.SemiBold) + (r.Row.ValueToned && r.Row.Sign != WidgetSign.None ? 16 : 0));
                var notes = rows.Max(r => r.Row.Note is null ? 0 : WidgetText.Width(r.Row.Note, 12.5f, TextWeight.Regular) + 12);
                var lead = rows.Any(Leads) ? 20 : 0;
                var names = rows.Max(r => WidgetText.Width(r.Row.Name, FaceLayout.RowText, TextWeight.Regular));
                foreach (var row in rows)
                    if (FaceLayout.Tall(row.Row)) TallRow(row);
                    else Row(row, lead, names, values, notes);
            }

            static bool Leads(FaceLayout.RowPlace r) => r.Row.Sign != WidgetSign.None && !r.Row.ValueToned || r.Row is { ValueToned: true, Sign: WidgetSign.Cross or WidgetSign.Warning or WidgetSign.Clock };
        }

        private int ListOf(int row)
        {
            var list = 0;
            foreach (var one in face.Lists)
            {
                if (row < one.Rows.Count) break;
                row -= one.Rows.Count;
                list++;
            }
            return list;
        }

        /// <summary>An arrow belongs to the change it shows; any other sign stands before the name.</summary>
        private static bool ByValue(WidgetRow row) => row.ValueToned && row.Sign is WidgetSign.Up or WidgetSign.Down or WidgetSign.Level && row.ValueToned;

        private void Row(FaceLayout.RowPlace place, float lead, float names, float values, float notes)
        {
            var (row, area) = (place.Row, place.Area);
            Lit(place);
            var baseline = area.MidY + 5;
            var at = area.Left;
            if (row.Sign != WidgetSign.None && !ByValue(row)) Sign(row.Sign, new SKPoint(X(at + 6), area.MidY), row.Sign == WidgetSign.Dot ? 9 : 12, Of(row.Tone));
            at += lead;
            Value(row, area.Right, baseline);
            if (row.Note is not null) TextToEnd(row.Note, area.Right - values - 12, baseline, 12.5f, TextWeight.Regular, _p.TextMuted);
            // A note keeps to its column; without one, a name has all the line but for its own value
            var room = area.Right - at - 10 - (row.Note is null ? WidgetText.Width(row.Value, FaceLayout.RowText, TextWeight.SemiBold) + (ByValue(row) && row.Sign != WidgetSign.None ? 16 : 0) : values + notes);
            // Beside another list, or with a note, there is no room on the line: the bar is a fine one under it
            var under = area.Width < 300 || notes > 0;
            Title(row.Name, at, baseline, FaceLayout.RowText, TextWeight.Regular, _p.TextSecondary, row.Share is null || under ? room : Math.Min(room, 200));
            if (row.Share is not { } share) return;
            if (!under)
            {
                var from = at + Math.Min(200, names) + 14;
                Bar(new SKRect(from, area.MidY - 3, area.Right - values - notes - 14, area.MidY + 3), (float)share, BarInk(row));
            }
            else if (area.Height >= 20) Bar(new SKRect(at, area.Bottom - 2.5f, area.Right, area.Bottom), (float)share, BarInk(row));
        }

        private SKColor BarInk(WidgetRow row) => row.Tone == Tone.Bad ? _p.Error : _p.Accent;

        private void TallRow(FaceLayout.RowPlace place)
        {
            var (row, area) = (place.Row, place.Area);
            Lit(place);
            var at = area.Left;
            if (row.Picture is not null)
            {
                var height = Math.Min(38, area.Height - 7);
                var box = SKRect.Create(at, area.MidY - height / 2, height * 16 / 9, height);
                Picture(row.Picture, Mirrored(box));
                at = box.Right + 11;
            }
            else if (row.Sign != WidgetSign.None)
            {
                Sign(row.Sign, new SKPoint(X(at + 7), area.MidY - 5), row.Sign == WidgetSign.Dot ? 11 : 14, Of(row.Tone));
                at += 24;
            }
            var end = area.Right - Value(row, area.Right, row.Value.Length == 0 ? 0 : area.MidY + 5) - 14;
            Title(row.Name, at, area.MidY - 2, 14.5f, TextWeight.Medium, _p.Text, end - at);
            if (row.Under is not null) Text(Fit(row.Under, 12.5f, TextWeight.Regular, end - at), at, area.MidY + 15, 12.5f, TextWeight.Regular, _p.TextMuted);
        }

        private float Value(WidgetRow row, float end, float baseline)
        {
            if (row.Value.Length == 0) return 0;
            TextToEnd(row.Value, end, baseline, FaceLayout.RowText, TextWeight.SemiBold, row.ValueToned ? Of(row.Tone) : _p.Text);
            var width = WidgetText.Width(row.Value, FaceLayout.RowText, TextWeight.SemiBold);
            if (!ByValue(row)) return width;
            Sign(row.Sign, new SKPoint(X(end - width - 9), baseline - 5), 10, Of(row.Tone));
            return width + 16;
        }

        /// <summary>A line that opens a page shows it when the pointer is over it.</summary>
        private void Lit(FaceLayout.RowPlace place)
        {
            if (place.Row.Page is null || look.Hover != new WidgetHover(FacePart.Row, place.Index)) return;
            using var back = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(look.Dark ? (byte)64 : (byte)48) };
            canvas.DrawRoundRect(SKRect.Inflate(Mirrored(place.Area), 8, -1), 7, 7, back);
        }

        private void Picture(string id, SKRect box)
        {
            using var shape = new SKRoundRect(box, 5);
            canvas.Save();
            canvas.ClipRoundRect(shape, SKClipOperation.Intersect, antialias: true);
            using (var back = new SKPaint { Color = _p.Outline.WithAlpha(70) }) canvas.DrawRect(box, back);
            if (look.Pictures?.Invoke(id) is { } picture)
            {
                // Filled, as the site's own cards are: what is over the edges is cut
                var fit = Math.Max(box.Width / picture.Width, box.Height / picture.Height);
                var (w, h) = (picture.Width * fit, picture.Height * fit);
                canvas.DrawImage(picture, SKRect.Create(box.MidX - w / 2, box.MidY - h / 2, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }
            else
            {
                using var play = new SKPaint { IsAntialias = true, Color = _p.TextMuted.WithAlpha(170) };
                Shape(play, (box.MidX - 4, box.MidY - 6), (box.MidX + 6, box.MidY), (box.MidX - 4, box.MidY + 6));
            }
            canvas.Restore();
        }

        private void Bar(SKRect track, float share, SKColor ink)
        {
            var radius = track.Height / 2;
            using (var back = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(look.Dark ? (byte)56 : (byte)50) }) canvas.DrawRoundRect(Mirrored(track), radius, radius, back);
            if (share <= 0) return;
            var filled = Mirrored(SKRect.Create(track.Left, track.Top, Math.Max(track.Height, track.Width * Math.Min(1, share)), track.Height));
            using var paint = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, track.Top), new SKPoint(0, track.Bottom), Lit(ink), SKShaderTileMode.Clamp) };
            canvas.DrawRoundRect(filled, radius, radius, paint);
        }

        /// <summary>Light on the top of a bar, its own colour at the foot: what gives it body.</summary>
        private SKColor[] Lit(SKColor ink) => ink == _p.Error ? [WidgetPalette.Mix(ink, SKColors.White, look.Dark ? 0.25f : 0.2f), ink]
            : look.Dark ? [_p.Edge, _p.Accent] : [_p.Primary, WidgetPalette.Mix(_p.Primary, _p.Accent, 0.55f)];

        private void Meter(Meter meter, SKRect track)
        {
            Bar(track, (float)meter.Used, meter.Over ? _p.Error : _p.Accent);
            // Where the month is heading
            var at = track.Left + track.Width * (float)Math.Clamp(meter.Heading, 0, 1);
            using (var mark = Stroke(_p.Text, 2)) canvas.DrawLine(X(at), track.Top - 5, X(at), track.Bottom + 5, mark);
            if (face.Aside is not { } aside) return;
            var width = (aside.Sign == WidgetSign.None ? 0 : 18) + WidgetText.Width(Forecast(aside), 14, TextWeight.Medium);
            var left = Math.Clamp(at - width / 2, _pad, _w - _pad - width);
            if (aside.Sign != WidgetSign.None)
            {
                Sign(aside.Sign, new SKPoint(X(left + 6), track.Bottom + 21), 13, Of(aside.Tone));
                left += 18;
            }
            Text(Forecast(aside), left, track.Bottom + 26, 14, TextWeight.Medium, _p.TextSecondary);
        }

        private static string Forecast(Aside aside) => Shell.Loc.Format("Widget_Forecast", aside.Figure);

        // ---- Charts ----

        private void Chart(SKRect area, WidgetChart chart)
        {
            Ground(area);
            if (Large && chart.Top is { } top) Scale(area, top, chart.Latest);
            switch (chart)
            {
                case LineChart line: Curve(area, line.Values); break;
                case BarChart bars: Bars(area, bars.Values); break;
                case StackChart stack: Stack(area, stack); break;
                case StripChart strip: Strip(area, strip); break;
                case MonthChart month: Month(area, month); break;
            }
            if (_l.Under is { } under)
            {
                Ground(under);
                if (chart is MonthChart { Daily: var daily } same) QuietBars(under, daily.Select(d => (FaceLayout.DayX(same, area, d.Day), d.Usd)).ToList(), (area.Width - FaceLayout.LineEnd) / Math.Max(1, same.Days - 1), _p.Outline);
                else if (face.Under is BarChart { Quiet: true } quiet) QuietBars(under, quiet.Values.Select((v, i) => (FaceLayout.PointX(chart, area, i), v)).ToList(), area.Width / Math.Max(1, quiet.Values.Count), quiet.Tone == Tone.Bad ? _p.Error : _p.Outline);
            }
            if (_l.ChartLabels) Axis(_l.Under ?? area, chart);
        }

        private void Ground(SKRect area)
        {
            using var ground = Stroke(_p.Outline.WithAlpha(look.Dark ? (byte)70 : (byte)80), Math.Max(1, Hair));
            canvas.DrawLine(area.Left, area.Bottom + 0.5f, area.Right, area.Bottom + 0.5f, ground);
        }

        private void Axis(SKRect area, WidgetChart chart)
        {
            var baseline = area.Bottom + 20;
            var from = Text(chart.From, area.Left, baseline, 13, TextWeight.Regular, _p.TextMuted);
            var today = chart is LineChart or BarChart or StackChart { Bad: false };
            TextToEnd(chart.To, area.Right, baseline, 13, today ? TextWeight.Medium : TextWeight.Regular, today ? _p.TextSecondary : _p.TextMuted);
            var to = WidgetText.Width(chart.To, 13, TextWeight.Medium);
            var (left, right) = (area.Left + from + 14, area.Right - to - 14);
            if (chart is StackChart { Legend: { } legend })
            {
                const float key = 8;
                var width = 2 * (key + 5) + 14 + WidgetText.Width(legend.Lower, 12.5f, TextWeight.Regular) + WidgetText.Width(legend.Upper, 12.5f, TextWeight.Regular);
                if (width > right - left) return;
                var at = (left + right - width) / 2;
                foreach (var (name, colour) in new[] { (legend.Lower, _p.Accent), (legend.Upper, UpperInk((StackChart)chart)) })
                {
                    using var mark = new SKPaint { IsAntialias = true, Color = colour };
                    canvas.DrawRoundRect(Mirrored(SKRect.Create(at, baseline - 9, key, key)), 2, 2, mark);
                    at += key + 5;
                    at += Text(name, at, baseline, 12.5f, TextWeight.Regular, _p.TextMuted) + 14;
                }
            }
            else if ((face.Under?.Label ?? chart.Label) is { } label && WidgetText.Width(label, 12.5f, TextWeight.Regular) is var wide && wide <= right - left)
                Text(label, (left + right - wide) / 2, baseline, 12.5f, TextWeight.Regular, _p.TextMuted);
        }

        /// <summary>The busiest day's figure on a faint line at its height.</summary>
        private void Scale(SKRect area, string top, string? latest)
        {
            using var dash = Stroke(_p.Outline.WithAlpha(90), 1);
            dash.PathEffect = SKPathEffect.CreateDash([2, 4], 0);
            canvas.DrawLine(area.Left, area.Top, area.Right, area.Top, dash);
            Text(top, area.Left, area.Top - 5, 12.5f, TextWeight.Regular, _p.TextMuted);
            if (latest is not null) TextToEnd(latest, area.Right, area.Top - 5, 13, TextWeight.Medium, _p.TextSecondary);
        }

        private float LineY(SKRect area, IReadOnlyList<double> values, int index) => area.Bottom - 2 - (area.Height - 4) * (float)(values[index] / Math.Max(1, values.Max()));

        private void Curve(SKRect area, IReadOnlyList<double> values)
        {
            if (values.Count < 3) return;
            var chart = face.Chart!;
            var points = values.Select((_, i) => new SKPoint(X(FaceLayout.PointX(chart, area, i)), LineY(area, values, i))).ToArray();
            var full = points[..^1];
            Glowing(full, area, smooth: true);
            using (var way = Stroke(look.Dark ? _p.Glow : _p.Accent, 2.2f))
            {
                way.PathEffect = SKPathEffect.CreateDash([0.5f, 5], 0);
                canvas.DrawLine(full[^1], points[^1], way);
            }
            Lamp(points[^1]);
        }

        /// <summary>A line with its light: a glow around it and a fall of colour under it.</summary>
        private void Glowing(SKPoint[] points, SKRect area, bool smooth, SKColor? colour = null)
        {
            var ink = colour ?? (look.Dark ? _p.Glow : _p.Accent);
            using var line = smooth ? Smooth(points) : Straight(points);
            using (var under = new SKPath(line))
            {
                under.LineTo(points[^1].X, area.Bottom);
                under.LineTo(points[0].X, area.Bottom);
                under.Close();
                var tint = colour ?? _p.Primary;
                using var paint = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, points.Min(p => p.Y)), new SKPoint(0, area.Bottom), [tint.WithAlpha(look.Dark ? (byte)120 : (byte)130), tint.WithAlpha(look.Dark ? (byte)34 : (byte)40), tint.WithAlpha(0)], [0, 0.55f, 1], SKShaderTileMode.Clamp) };
                canvas.DrawPath(under, paint);
            }
            if (look.Dark)
            {
                using var glow = Stroke(ink.WithAlpha(120), 5);
                glow.MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4);
                canvas.DrawPath(line, glow);
            }
            using var stroke = Stroke(ink, 2.4f);
            canvas.DrawPath(line, stroke);
        }

        private void Lamp(SKPoint at, SKColor? colour = null)
        {
            var ink = colour ?? (look.Dark ? _p.Glow : _p.Accent);
            using (var halo = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(at, 13, [ink.WithAlpha(look.Dark ? (byte)150 : (byte)90), ink.WithAlpha(0)], SKShaderTileMode.Clamp) }) canvas.DrawCircle(at, 13, halo);
            using (var ring = new SKPaint { IsAntialias = true, Color = ink }) canvas.DrawCircle(at, 5, ring);
            using var core = new SKPaint { IsAntialias = true, Color = look.Dark ? new SKColor(0xFF, 0xF6, 0xDF) : _p.Raised };
            canvas.DrawCircle(at, 2.4f, core);
        }

        /// <summary>A column with round shoulders; one far narrower than a day's place would be a hair, so it is never under a pixel and a half.</summary>
        private static float BarWidth(float step) => step >= 6 ? (float)Math.Floor(step * 0.62f) : Math.Max(1.5f, step * 0.66f);

        private void Column(SKRect bar, bool shoulders, SKPaint paint)
        {
            using var shape = new SKRoundRect();
            var round = shoulders ? Math.Min(4, bar.Width / 2) : 0;
            shape.SetRectRadii(bar, [new(round, round), new(round, round), new(0, 0), new(0, 0)]);
            canvas.DrawRoundRect(shape, paint);
        }

        private void Bars(SKRect area, IReadOnlyList<double> values)
        {
            if (values.Count == 0) return;
            var most = Math.Max(1, values.Max());
            var step = area.Width / values.Count;
            var width = BarWidth(step);
            for (var i = 0; i < values.Count; i++)
            {
                var left = area.Left + i * step + (step - width) / 2;
                var lit = i >= values.Count - 8;
                var today = i == values.Count - 1;
                if (values[i] <= 0)
                {
                    using var none = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(130) };
                    canvas.DrawRoundRect(Mirrored(SKRect.Create(left, area.Bottom - 2, width, 2)), 1, 1, none);
                    continue;
                }
                var height = Math.Max(4, area.Height * (float)(values[i] / most));
                var bar = Mirrored(SKRect.Create(left, area.Bottom - height, width, height));
                // These are seen through, so the pattern is quiet behind them too
                if (today || !lit) _words.Add(bar);
                if (today)
                {
                    var ink = look.Dark ? _p.Glow : _p.Accent;
                    using var inside = new SKPaint { IsAntialias = true, Color = _p.Primary.WithAlpha(look.Dark ? (byte)70 : (byte)80) };
                    Column(bar, true, inside);
                    using var line = Stroke(ink, width < 6 ? 1 : 1.6f);
                    Column(SKRect.Inflate(bar, width < 6 ? -0.5f : -0.8f, -0.8f), true, line);
                    continue;
                }
                var quiet = look.Dark ? new[] { _p.Outline.WithAlpha(190), _p.Outline.WithAlpha(90) } : [_p.Outline.WithAlpha(150), _p.Outline.WithAlpha(100)];
                using var paint = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, bar.Top), new SKPoint(0, area.Bottom), lit ? Lit(_p.Accent) : quiet, SKShaderTileMode.Clamp) };
                Column(bar, true, paint);
            }
        }

        private SKColor UpperInk(StackChart stack) => stack.Bad ? _p.Error : look.Dark ? _p.Outline : WidgetPalette.Mix(_p.Outline, _p.Text, 0.25f);

        private void Stack(SKRect area, StackChart stack)
        {
            var count = stack.Lower.Count;
            if (count == 0) return;
            var most = Math.Max(1, Enumerable.Range(0, count).Max(i => stack.Lower[i] + stack.Upper[i]));
            var step = area.Width / count;
            var width = BarWidth(step);
            for (var i = 0; i < count; i++)
            {
                var left = area.Left + i * step + (step - width) / 2;
                var (lower, upper) = ((float)(area.Height * stack.Lower[i] / most), (float)(area.Height * stack.Upper[i] / most));
                if (stack.Lower[i] > 0) lower = Math.Max(3, lower);
                // One failure among hundreds must still be seen
                if (stack.Upper[i] > 0) upper = Math.Max(3, upper);
                if (lower + upper <= 0)
                {
                    using var none = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(130) };
                    canvas.DrawRoundRect(Mirrored(SKRect.Create(left, area.Bottom - 2, width, 2)), 1, 1, none);
                    continue;
                }
                if (lower > 0)
                {
                    var bar = Mirrored(SKRect.Create(left, area.Bottom - lower, width, lower));
                    using var paint = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, bar.Top), new SKPoint(0, area.Bottom), Lit(_p.Accent), SKShaderTileMode.Clamp) };
                    Column(bar, upper <= 0, paint);
                }
                if (upper <= 0) continue;
                using var over = new SKPaint { IsAntialias = true, Color = UpperInk(stack) };
                Column(Mirrored(SKRect.Create(left, area.Bottom - lower - upper - (lower > 0 ? 1 : 0), width, upper)), true, over);
            }
        }

        /// <summary>A bad day is shorter as well as another colour, so the strip can be read without seeing colours.</summary>
        private void Strip(SKRect area, StripChart strip)
        {
            var step = area.Width / Math.Max(1, strip.Days.Count);
            var width = BarWidth(step);
            _words.Add(Mirrored(area));
            for (var i = 0; i < strip.Days.Count; i++)
            {
                var (part, ink) = strip.Days[i] switch
                {
                    Tone.Good => (1f, _p.Success.WithAlpha(look.Dark ? (byte)205 : (byte)190)),
                    Tone.Bad => (0.4f, _p.Error),
                    null => (0.06f, _p.Outline.WithAlpha(130)),
                    _ => (0.72f, _p.Primary),
                };
                using var paint = new SKPaint { IsAntialias = true, Color = ink };
                var height = Math.Max(2, area.Height * part);
                Column(Mirrored(SKRect.Create(area.Left + i * step + (step - width) / 2, area.Bottom - height, width, height)), true, paint);
            }
        }

        /// <summary>A second chart under the first and on the same days: what each day added, or what went wrong on it.</summary>
        private void QuietBars(SKRect area, IReadOnlyList<(float Middle, double Value)> bars, float step, SKColor ink)
        {
            if (bars.Count == 0) return;
            var most = Math.Max(0.01, bars.Max(b => b.Value));
            var width = Math.Min(14, BarWidth(step));
            for (var i = 0; i < bars.Count; i++)
            {
                if (bars[i].Value <= 0) continue;
                var height = Math.Max(2, area.Height * (float)(bars[i].Value / most));
                using var paint = new SKPaint { IsAntialias = true, Color = ink.WithAlpha(i == bars.Count - 1 ? (byte)110 : (byte)190) };
                // Centred under the day's point; the first and the last keep inside the drawing
                var middle = Math.Clamp(bars[i].Middle, area.Left + width / 2, area.Right - width / 2);
                var bar = Mirrored(new SKRect(middle - width / 2, area.Bottom - height, middle + width / 2, area.Bottom));
                _words.Add(bar);
                Column(bar, true, paint);
            }
        }

        private (bool Fits, double Most) MonthScale(MonthChart month)
        {
            // A budget far above the spending would press the line flat on the ground: it is then named, not drawn to scale
            var fits = month.Budget is not { } b || b <= Math.Max(month.Projected, 1) * 4;
            return (fits, fits ? Math.Max(1, new[] { month.Projected, month.Budget ?? 0, month.Running.Count == 0 ? 0 : month.Running[^1].Usd }.Max()) : Math.Max(1, month.Projected) * 1.6);
        }

        private float MonthY(MonthChart month, SKRect area, double usd) => area.Bottom - 2 - (area.Height - 4) * (float)(usd / MonthScale(month).Most);

        private void Month(SKRect area, MonthChart month)
        {
            var fits = MonthScale(month).Fits;
            float Up(double usd) => MonthY(month, area, usd);
            var bad = month.Over ? _p.Error : (SKColor?)null;
            if (month.Budget is { } budget)
            {
                var y = fits ? Up(budget) : area.Top + 2;
                var name = month.BudgetLabel!;
                var width = WidgetText.Width(name, 13, TextWeight.Regular);
                using var line = Stroke(_p.Outline.WithAlpha(170), 1.2f);
                if (!fits) line.PathEffect = SKPathEffect.CreateDash([1, 5], 0);
                canvas.DrawLine(X(area.Left + width + 8), y, X(area.Right), y, line);
                Text(name, area.Left, y + 4.5f, 13, TextWeight.Regular, _p.TextMuted);
            }
            if (month.Running.Count == 0) return;
            var points = month.Running.Select(d => new SKPoint(X(FaceLayout.DayX(month, area, d.Day)), Up(d.Usd))).ToList();
            var last = points[^1];
            if (month.Running[^1].Day < month.Days)
            {
                using var way = Stroke((bad ?? (look.Dark ? _p.Motif : _p.Edge)).WithAlpha(210), 2);
                way.PathEffect = SKPathEffect.CreateDash([1, 6], 0);
                var goal = new SKPoint(X(FaceLayout.DayX(month, area, month.Days)), Up(month.Projected));
                canvas.DrawLine(last, goal, way);
                using var ring = Stroke(bad ?? (look.Dark ? _p.Motif : _p.Edge), 2);
                canvas.DrawCircle(goal, 3.6f, ring);
            }
            // The first of the month has one point: it starts from nothing
            if (points.Count == 1) points.Insert(0, new SKPoint(X(area.Left), Up(0)));
            Glowing([.. points], area, smooth: false, bad);
            Lamp(last, bad);
        }

        // ---- Under the pointer ----

        private void Hover(WidgetHover over)
        {
            switch (over.Part)
            {
                case FacePart.Headline when face.HeadlineTip is { } exact:
                    Tip(exact, new SKPoint(_pad + 60, _l.HeadlineBaseline + 4), below: true);
                    break;
                case FacePart.Row when _l.Rows.FirstOrDefault(r => r.Index == over.Index) is { Row.Tip: { } tip } place:
                    Tip(tip, new SKPoint(place.Area.MidX, place.Area.Top - 2), below: false, clear: place.Area);
                    break;
                case FacePart.Chart when _l.Chart is { } area && face.Chart is { } chart && over.Index < chart.Tips.Count:
                    var at = FaceLayout.PointX(chart, area, over.Index);
                    using (var line = Stroke(_p.Text.WithAlpha(120), 1)) canvas.DrawLine(X(at), area.Top - 2, X(at), (_l.Under ?? area).Bottom, line);
                    float? point = chart switch
                    {
                        LineChart curve => LineY(area, curve.Values, over.Index),
                        MonthChart month => MonthY(month, area, month.Running[over.Index].Usd),
                        _ => null,
                    };
                    if (point is { } y)
                    {
                        using var core = new SKPaint { IsAntialias = true, Color = _p.Text };
                        using var edge = Stroke(_p.Surface, 2);
                        canvas.DrawCircle(X(at), y, 4.5f, core);
                        canvas.DrawCircle(X(at), y, 5.5f, edge);
                    }
                    // Beside the point, on the side with more room, so the drawing around it stays in sight
                    var width = TipSize(chart.Tips[over.Index]).Width;
                    var side = at + 14 + width <= _w - 8 ? at + 14 + width / 2 : at - 14 - width / 2;
                    Tip(chart.Tips[over.Index], new SKPoint(side, area.Top - 4), below: true);
                    break;
            }
        }

        /// <summary>A line's figures leave the widget's name in sight.</summary>
        private const float HeaderFoot = 42;

        private static (float Width, float Height, float Names) TipSize(WidgetTip tip)
        {
            var names = tip.Lines.Max(l => WidgetText.Width(l.Name, 12.5f, TextWeight.Regular));
            var values = tip.Lines.Max(l => WidgetText.Width(l.Value, 13, TextWeight.SemiBold));
            return (Math.Max(names + 18 + values, Math.Min(230, WidgetText.Width(tip.Title, 12.5f, TextWeight.SemiBold))) + 22, 24 + tip.Lines.Count * 18 + 9, names);
        }

        /// <param name="at">The middle of its top edge when it hangs below this point, of its foot when it stands above it</param>
        /// <param name="clear">What it must not cover: with no room above, it goes below this</param>
        private void Tip(WidgetTip tip, SKPoint at, bool below, SKRect? clear = null)
        {
            var (width, height, _) = TipSize(tip);
            var left = Math.Clamp(at.X - width / 2, 8, _w - width - 8);
            var top = below ? at.Y : at.Y - height;
            if (top < HeaderFoot && clear is { } spare) top = spare.Bottom + 2;
            top = Math.Clamp(top, 8, Math.Max(8, _h - height - 8));
            var box = Mirrored(SKRect.Create(left, top, width, height));
            using (var shadow = new SKPaint { IsAntialias = true, Color = SKColors.Black.WithAlpha(look.Dark ? (byte)150 : (byte)60), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5) }) canvas.DrawRoundRect(SKRect.Create(box.Left, box.Top + 2, box.Width, box.Height), 9, 9, shadow);
            using (var fill = new SKPaint { IsAntialias = true, Color = _p.Raised }) canvas.DrawRoundRect(box, 9, 9, fill);
            using (var edge = Stroke(look.Dark ? _p.Accent.WithAlpha(120) : _p.Motif.WithAlpha(200), 1)) canvas.DrawRoundRect(SKRect.Inflate(box, -0.5f, -0.5f), 8.5f, 8.5f, edge);
            Title(tip.Title, left + 11, top + 18, 12.5f, TextWeight.SemiBold, _p.Text, width - 22);
            for (var i = 0; i < tip.Lines.Count; i++)
            {
                var baseline = top + 37 + i * 18;
                Text(tip.Lines[i].Name, left + 11, baseline, 12.5f, TextWeight.Regular, _p.TextSecondary);
                TextToEnd(tip.Lines[i].Value, left + width - 11, baseline, 13, TextWeight.SemiBold, _p.Text);
            }
        }

        // ---- Without figures ----

        private void Skeleton()
        {
            using var bone = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(look.Dark ? (byte)54 : (byte)46) };
            void Bone(float x, float y, float w, float h) => canvas.DrawRoundRect(Mirrored(SKRect.Create(x, y, w, h)), 6, 6, bone);
            Bone(_pad, Small ? 58 : 62, Small ? 104 : 140, 34);
            if (!Small)
            {
                Bone(_w - _pad - 70, 62, 70, 14);
                Bone(_w - _pad - 110, 84, 110, 12);
            }
            else Bone(_pad, 106, 128, 12);
            var (top, bottom) = Large ? (152f, 272f) : Small ? (146f, _h - 20) : (124f, 184f);
            for (var i = 0; i < 12; i++)
            {
                var step = (_w - 2 * _pad) / 12;
                var height = (bottom - top) * (0.35f + 0.3f * (float)(1 + Math.Sin(i * 0.9)) / 2 + i * 0.02f);
                Bone(_pad + i * step + step * 0.19f, bottom - height, step * 0.62f, height);
            }
            if (Large)
                for (var i = 0; i < 4; i++) Bone(_pad, 324 + i * 28, _w - 2 * _pad - i * 40, 12);
        }

        private void Message(WidgetMessage message)
        {
            var room = _w - 2 * _pad;
            var titles = WidgetText.Wrap(message.Title, 18, TextWeight.SemiBold, Small ? room : room - 64, 2);
            var body = WidgetText.Wrap(message.Body, 14.5f, TextWeight.Regular, Small ? room : room - 64, 3);
            // With nothing to press under it the message stands in the middle of what is left under the label
            var y = Large ? 150f : message.Button is null ? 48 + (_h - 48 - _pad - titles.Count * 24 - body.Count * 20) / 2 : 62f;
            var at = _pad;
            if (!Small)
            {
                using (var disc = new SKPaint { IsAntialias = true, Color = _p.Accent.WithAlpha(look.Dark ? (byte)40 : (byte)28) }) canvas.DrawCircle(X(_pad + 24), y + 24, 24, disc);
                Sign(message.Sign, new SKPoint(X(_pad + 24), y + 24), 24, look.Dark ? _p.Glow : _p.Accent);
                at = _pad + 64;
            }
            else
            {
                y = 52;
                if (message.Button is null) Sign(message.Sign, new SKPoint(X(_pad + 15), _h - _pad - 15), 30, _p.Outline.WithAlpha(150));
            }
            var line = y + 18;
            foreach (var part in titles)
            {
                Text(part, at, line, 18, TextWeight.SemiBold, _p.Text);
                line += 24;
            }
            line += 1;
            foreach (var part in body)
            {
                Text(part, at, line, 14.5f, TextWeight.Regular, _p.TextSecondary);
                line += 20;
            }
            if (message.Button is not { } button) return;
            var area = ButtonArea(face, message);
            var hot = look.Hot == message.Action;
            using (var fill = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, area.Top), new SKPoint(0, area.Bottom), hot ? [WidgetPalette.Night.Edge, WidgetPalette.Night.Glow] : [WidgetPalette.Night.Glow, WidgetPalette.Night.Accent], SKShaderTileMode.Clamp) }) canvas.DrawRoundRect(area, 10, 10, fill);
            WidgetText.Line text = WidgetText.Shape(button, 15, TextWeight.SemiBold, _rtl);
            using var ink = new SKPaint { IsAntialias = true, Color = _p.OnPrimary };
            text.Draw(canvas, area.MidX - text.Width / 2, area.MidY + 5.2f, ink);
        }

        // ---- Signs ----

        private void Sign(WidgetSign sign, SKPoint at, float size, SKColor colour)
        {
            if (sign == WidgetSign.None) return;
            _words.Add(SKRect.Create(at.X - size / 2, at.Y - size / 2, size, size));
            canvas.Save();
            canvas.Translate(at.X, at.Y);
            canvas.Scale(size / 20);
            using var ink = Stroke(colour, sign is WidgetSign.Up or WidgetSign.Down or WidgetSign.Level or WidgetSign.Check or WidgetSign.Cross ? 2.6f : 1.9f);
            using var fill = new SKPaint { IsAntialias = true, Color = colour };
            switch (sign)
            {
                case WidgetSign.People:
                    canvas.DrawCircle(-2.5f, -3.6f, 3.7f, ink);
                    Curved(ink, "M -9.2 8.2 C -9.2 3.9 -6.4 2.2 -2.5 2.2 C 1.4 2.2 4.2 3.9 4.2 8.2");
                    Curved(ink, "M 3.6 -7 C 5.9 -6.8 7.1 -5.3 7.1 -3.5 C 7.1 -1.8 6 -0.4 4.2 -0.1 M 6 2.5 C 8.2 3.2 9.4 5 9.4 8.2");
                    break;
                case WidgetSign.Eye:
                    Curved(ink, "M -9.4 0 C -6.8 -4.6 -3.6 -6.6 0 -6.6 C 3.6 -6.6 6.8 -4.6 9.4 0 C 6.8 4.6 3.6 6.6 0 6.6 C -3.6 6.6 -6.8 4.6 -9.4 0 Z");
                    canvas.DrawCircle(0, 0, 2.9f, ink);
                    break;
                case WidgetSign.Coin:
                    canvas.DrawCircle(0, 0, 8.6f, ink);
                    Curved(ink, "M 3 -3 C 2.4 -4.1 1.3 -4.6 0 -4.6 C -1.8 -4.6 -3 -3.7 -3 -2.3 C -3 0.7 3.1 -0.7 3.1 2.3 C 3.1 3.7 1.8 4.6 0 4.6 C -1.4 4.6 -2.6 4 -3.2 2.9 M 0 -6.3 L 0 -4.6 M 0 4.6 L 0 6.3");
                    break;
                case WidgetSign.Bell:
                    Curved(ink, "M -6.4 4.6 C -4.9 3 -5 1 -5 -1.6 C -5 -4.8 -3 -7 0 -7 C 3 -7 5 -4.8 5 -1.6 C 5 1 4.9 3 6.4 4.6 Z M -2.2 7.4 C -1.5 8.7 1.5 8.7 2.2 7.4 M 0 -7 L 0 -8.8");
                    break;
                case WidgetSign.Pulse:
                    Curved(ink, "M -9.4 0.6 L -5 0.6 L -2.4 -6.6 L 1.6 7 L 4.2 0.6 L 9.4 0.6");
                    break;
                case WidgetSign.Broadcast:
                    canvas.DrawCircle(0, 0, 2.2f, fill);
                    Curved(ink, "M -4 -4 C -6.2 -1.8 -6.2 1.8 -4 4 M 4 -4 C 6.2 -1.8 6.2 1.8 4 4 M -7 -7 C -10.8 -3.2 -10.8 3.2 -7 7 M 7 -7 C 10.8 -3.2 10.8 3.2 7 7");
                    break;
                case WidgetSign.Play:
                    canvas.DrawCircle(0, 0, 8.6f, ink);
                    Shape(fill, (-2.6f, -4), (4.4f, 0), (-2.6f, 4));
                    break;
                case WidgetSign.Ranking:
                    canvas.DrawRoundRect(SKRect.Create(-9, -1.4f, 5, 9.4f), 1.2f, 1.2f, ink);
                    canvas.DrawRoundRect(SKRect.Create(-2.5f, -8, 5, 16), 1.2f, 1.2f, ink);
                    canvas.DrawRoundRect(SKRect.Create(4, 2, 5, 6), 1.2f, 1.2f, ink);
                    break;
                case WidgetSign.Film:
                    canvas.DrawRoundRect(SKRect.Create(-8.8f, -4, 17.6f, 12), 2.2f, 2.2f, ink);
                    Curved(ink, "M -6.2 -7.6 L 6.2 -7.6");
                    Shape(fill, (-2, -1), (3.4f, 2), (-2, 5));
                    break;
                case WidgetSign.Gear:
                    canvas.DrawCircle(0, 0, 5.6f, ink);
                    canvas.DrawCircle(0, 0, 1.7f, fill);
                    for (var tooth = 0; tooth < 8; tooth++)
                    {
                        var (sin, cos) = MathF.SinCos(MathF.PI / 4 * tooth);
                        Lines(ink, (cos * 6.8f, sin * 6.8f), (cos * 8.8f, sin * 8.8f));
                    }
                    break;
                case WidgetSign.Cloud:
                    Curved(ink, "M -4.6 6.2 L 5 6.2 C 7.6 6.2 9.2 4.6 9.2 2.4 C 9.2 0.2 7.6 -1.3 5.4 -1.4 C 4.8 -4.4 2.6 -6 -0.2 -6 C -3.2 -6 -5.4 -4 -5.7 -1.3 C -7.9 -1.1 -9.2 0.4 -9.2 2.4 C -9.2 4.6 -7.4 6.2 -4.6 6.2 Z");
                    break;
                case WidgetSign.Mail:
                    canvas.DrawRoundRect(SKRect.Create(-9, -6.4f, 18, 12.8f), 2.2f, 2.2f, ink);
                    Lines(ink, (-8, -5), (0, 1.4f), (8, -5));
                    break;
                case WidgetSign.Cross:
                    Lines(ink, (-6, -6), (6, 6));
                    Lines(ink, (6, -6), (-6, 6));
                    break;
                case WidgetSign.Dot:
                    canvas.DrawCircle(0, 0, 8, fill);
                    break;
                case WidgetSign.Up:
                    Shape(fill, (0, -7), (8, 6), (-8, 6));
                    break;
                case WidgetSign.Down:
                    Shape(fill, (0, 7), (8, -6), (-8, -6));
                    break;
                case WidgetSign.Level:
                    Lines(ink, (-7, 0), (7, 0));
                    break;
                case WidgetSign.Check:
                    Lines(ink, (-7, 0.5f), (-2.4f, 5.4f), (7.4f, -5.2f));
                    break;
                case WidgetSign.Warning:
                    Curved(ink, "M 0 -8.4 L 9.2 7.6 L -9.2 7.6 Z");
                    Lines(ink, (0, -2.6f), (0, 2.2f));
                    canvas.DrawCircle(0, 5, 1.2f, fill);
                    break;
                case WidgetSign.Clock:
                    canvas.DrawCircle(0, 0, 8.4f, ink);
                    Lines(ink, (0, -4.8f), (0, 0.4f), (3.6f, 2.4f));
                    break;
                case WidgetSign.Offline:
                    Curved(ink, "M -4.6 6.2 L 5 6.2 C 7.6 6.2 9.2 4.6 9.2 2.4 C 9.2 0.2 7.6 -1.3 5.4 -1.4 C 4.8 -4.4 2.6 -6 -0.2 -6 C -3.2 -6 -5.4 -4 -5.7 -1.3 C -7.9 -1.1 -9.2 0.4 -9.2 2.4 C -9.2 4.6 -7.4 6.2 -4.6 6.2 Z");
                    Lines(ink, (-7.6f, -8), (7.6f, 8.6f));
                    break;
                case WidgetSign.Lock:
                    canvas.DrawRoundRect(SKRect.Create(-6.6f, -1.4f, 13.2f, 9.8f), 2.4f, 2.4f, ink);
                    Curved(ink, "M -4 -1.6 L -4 -4.2 C -4 -6.8 -2.4 -8.4 0 -8.4 C 2.4 -8.4 4 -6.8 4 -4.2 L 4 -1.6");
                    break;
                case WidgetSign.Key:
                    canvas.DrawCircle(-4.2f, 0, 4.4f, ink);
                    Lines(ink, (0.2f, 0), (9, 0), (9, 3.8f));
                    Lines(ink, (5, 0), (5, 3));
                    break;
            }
            canvas.Restore();
        }

        // ---- Small tools ----

        /// <summary>From the reading side to the picture's own coordinates</summary>
        private float X(float fromStart) => _rtl ? _w - fromStart : fromStart;

        private SKRect Mirrored(SKRect r) => _rtl ? new SKRect(_w - r.Right, r.Top, _w - r.Left, r.Bottom) : r;

        private float Text(string text, float fromStart, float baseline, float size, TextWeight weight, SKColor colour)
        {
            var line = WidgetText.Shape(text, size, weight, _rtl);
            using var ink = new SKPaint { IsAntialias = true, Color = colour };
            Write(line, fromStart, baseline, size, ink);
            return line.Width;
        }

        private void Write(WidgetText.Line line, float fromStart, float baseline, float size, SKPaint ink)
        {
            var left = _rtl ? _w - fromStart - line.Width : fromStart;
            line.Draw(canvas, left, baseline, ink);
            _words.Add(new SKRect(left, baseline - size * 0.8f, left + line.Width, baseline + size * 0.25f));
        }

        private void TextToEnd(string text, float end, float baseline, float size, TextWeight weight, SKColor colour) =>
            Text(text, end - WidgetText.Width(text, size, weight), baseline, size, weight, colour);

        /// <summary>A person's own words, such as a video's title: cut to the room there is, and read in their own direction whatever the app's language.</summary>
        private void Title(string text, float fromStart, float baseline, float size, TextWeight weight, SKColor colour, float room)
        {
            var line = WidgetText.Shape(Fit(text, size, weight, room), size, weight, BidiRuns.StartsRightToLeft(text) ?? _rtl);
            using var ink = new SKPaint { IsAntialias = true, Color = colour };
            Write(line, fromStart, baseline, size, ink);
        }

        private static string Fit(string text, float size, TextWeight weight, float room) => WidgetText.Fit(text, size, weight, room);

        private static SKPaint Stroke(SKColor colour, float width) =>
            new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width, Color = colour, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };

        private void Lines(SKPaint paint, params (float X, float Y)[] points)
        {
            using var path = Straight([.. points.Select(p => new SKPoint(p.X, p.Y))]);
            canvas.DrawPath(path, paint);
        }

        private void Shape(SKPaint paint, params (float X, float Y)[] points)
        {
            using var path = new SKPath();
            path.MoveTo(points[0].X, points[0].Y);
            foreach (var (x, y) in points.Skip(1)) path.LineTo(x, y);
            path.Close();
            canvas.DrawPath(path, paint);
        }

        private void Curved(SKPaint paint, string svg)
        {
            using var path = SKPath.ParseSvgPathData(svg);
            canvas.DrawPath(path, paint);
        }

        private static SKPath Straight(SKPoint[] points)
        {
            var path = new SKPath();
            path.MoveTo(points[0]);
            foreach (var point in points.Skip(1)) path.LineTo(point);
            return path;
        }

        /// <summary>A curve through every point that never swings above or below its neighbours (monotone cubic): no day looks higher than it was.</summary>
        private static SKPath Smooth(SKPoint[] p)
        {
            var path = new SKPath();
            path.MoveTo(p[0]);
            var n = p.Length;
            var slope = new float[n - 1];
            for (var i = 0; i < n - 1; i++) slope[i] = (p[i + 1].Y - p[i].Y) / (p[i + 1].X - p[i].X);
            var tangent = new float[n];
            (tangent[0], tangent[n - 1]) = (slope[0], slope[n - 2]);
            for (var i = 1; i < n - 1; i++)
                tangent[i] = slope[i - 1] * slope[i] <= 0 ? 0 : 2 * slope[i - 1] * slope[i] / (slope[i - 1] + slope[i]);
            for (var i = 0; i < n - 1; i++)
            {
                var third = (p[i + 1].X - p[i].X) / 3;
                path.CubicTo(p[i].X + third, p[i].Y + tangent[i] * third, p[i + 1].X - third, p[i + 1].Y - tangent[i + 1] * third, p[i + 1].X, p[i + 1].Y);
            }
            return path;
        }
    }
}
