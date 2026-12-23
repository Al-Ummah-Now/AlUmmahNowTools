using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>How a widget is drawn, apart from what it says.</summary>
/// <param name="Opacity">Of the panel only, 0 to 1. Text and charts are always solid.</param>
/// <param name="Tools">The pointer is over it: its three buttons show</param>
/// <param name="Hot">The button under the pointer</param>
internal readonly record struct WidgetLook(bool Dark, float Opacity, bool Tools = false, WidgetAction Hot = WidgetAction.None, bool Busy = false);

/// <summary>A place on a widget that can be pressed.</summary>
internal readonly record struct WidgetTarget(WidgetAction Action, SKRect Area);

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
        private bool Small => face.Size == WidgetSize.Small;
        private bool Large => face.Size == WidgetSize.Large;
        /// <summary>One physical pixel</summary>
        private float Hair => 1 / scale;

        public void All()
        {
            Panel();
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
            Lattice();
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

        /// <summary>The eight-fold star lattice of the Fanous lantern, cut into the far corner and gone before it reaches a word.</summary>
        private void Lattice()
        {
            const float cell = 46;
            using var stars = new SKPath();
            for (var row = 0; row < 5; row++)
                for (var column = 0; column < 7; column++)
                {
                    var centre = new SKPoint(X(_w - 6 - column * cell), 6 + row * cell);
                    for (var turn = 0; turn < 2; turn++)
                        for (var corner = 0; corner <= 4; corner++)
                        {
                            var angle = Math.PI / 4 * turn + Math.PI / 2 * corner;
                            var point = new SKPoint(centre.X + (float)Math.Cos(angle) * cell / 2, centre.Y + (float)Math.Sin(angle) * cell / 2);
                            if (corner == 0) stars.MoveTo(point);
                            else stars.LineTo(point);
                        }
                }
            using var ink = new SKPaint
            {
                IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1,
                Shader = SKShader.CreateRadialGradient(new SKPoint(X(_w), 0), Large ? 230 : 170, [_p.Motif.WithAlpha(look.Dark ? (byte)46 : (byte)84), _p.Motif.WithAlpha(0)], SKShaderTileMode.Clamp),
            };
            canvas.DrawPath(stars, ink);
        }

        // ---- The top line ----

        private void Header()
        {
            const float middle = 27;
            Sign(face.Kind switch { WidgetKind.Users => WidgetSign.People, WidgetKind.Visits => WidgetSign.Eye, _ => WidgetSign.Coin }, new SKPoint(X(_pad + 9), middle), 18, look.Dark ? _p.Accent : _p.Edge);
            var end = look.Tools ? _w - 11 - Tools.Length * (ToolSize + 2) : _w - _pad;
            var at = _pad + 26f;
            // A small widget's buttons may need the label's place; its sign stays
            if (at + WidgetText.Width(face.Label, 15.5f, TextWeight.SemiBold) <= end) at += Text(face.Label, at, middle + 5.5f, 15.5f, TextWeight.SemiBold, _p.Text);
            if (look.Tools)
            {
                for (var i = 0; i < Tools.Length; i++) Tool(Tools[i], ToolArea(face, i));
            }
            else if (face.Stamp is { } stamp)
            {
                var width = WidgetText.Width(stamp.Text, 13, TextWeight.Medium);
                TextToEnd(stamp.Text, end, middle + 4.5f, 13, TextWeight.Medium, _p.TextSecondary);
                Sign(stamp.Sign, new SKPoint(X(end - width - 13), middle), 14, _p.TextSecondary);
                end -= width + 28;
            }
            else if (face.Pill is { } pill && !face.Loading) end -= Pill(pill, end, middle, _p.TextSecondary, _p.Outline) + 8;

            if (face.Environment is { } environment)
            {
                var width = WidgetText.Width(environment, 12, TextWeight.SemiBold) + 14;
                if (at + 8 + width <= end)
                {
                    Pill(environment, at + 8 + width, middle, _p.OnPrimary, _p.Primary, filled: true);
                    at += 8 + width;
                }
            }
            if (!Small && at + 9 + WidgetText.Width(face.Context, 14, TextWeight.Regular) <= end - 8) Text(face.Context, at + 9, middle + 5, 14, TextWeight.Regular, _p.TextMuted);
        }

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
            if (face.Headline is not { } headline) return;
            var size = Large ? 62f : Small ? 45f : 54f;
            var baseline = Large ? 112f : Small ? 90f : 98f;
            var end = _w - _pad;
            var aside = Small ? 0 : AsideWidth();
            // A long figure gets smaller, never cut and never into its neighbour
            var width = HeadlineWidth(headline, size);
            var room = end - _pad - (aside > 0 ? aside + 18 : 0);
            if (width > room) size *= room / width;
            DrawHeadline(headline, size, baseline);
            if (Small)
            {
                SmallAside();
                if (face.Meter is { } meter) Meter(meter, new SKRect(_pad, 152, _w - _pad, 164));
                else Chart(new SKRect(_pad, 140, _w - _pad, _h - 20), labels: false);
                return;
            }
            Aside(end, baseline);
            if (Large)
            {
                if (face.Chart is MonthChart month)
                {
                    Chart(new SKRect(_pad, 140, _w - _pad, 222), labels: false);
                    Days(new SKRect(_pad, 238, _w - _pad, 280), month);
                    Axis(new SKRect(_pad, 238, _w - _pad, 280), month);
                }
                else Chart(new SKRect(_pad, 152, _w - _pad, 272), labels: true);
                Rows(334);
            }
            else Chart(new SKRect(_pad, 124, _w - _pad, 184), labels: true);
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

        private SKColor Of(Tone tone) => tone switch { Tone.Good => _p.Success, Tone.Bad => _p.Error, _ => _p.TextSecondary };

        private void Aside(float end, float baseline)
        {
            if (face.Aside is not { } aside) return;
            TextToEnd(aside.Caption, end, baseline, CaptionSize, TextWeight.Regular, _p.TextMuted);
            if (aside.Figure.Length == 0) return;
            TextToEnd(aside.Figure, end, baseline - 21, FigureSize, TextWeight.SemiBold, face.Kind == WidgetKind.Costs && aside.Tone != Tone.Bad ? _p.Text : Of(aside.Tone));
            if (aside.Sign != WidgetSign.None)
                Sign(aside.Sign, new SKPoint(X(end - WidgetText.Width(aside.Figure, FigureSize, TextWeight.SemiBold) - 12), baseline - 27), 14, Of(aside.Tone));
        }

        private void SmallAside()
        {
            if (face.Aside is not { } aside) return;
            const float baseline = 118;
            if (face.Meter is not null || face.Kind == WidgetKind.Costs)
            {
                Text(face.Meter?.Caption ?? aside.Caption, _pad, baseline, 14, TextWeight.Regular, aside.Tone == Tone.Bad ? _p.Error : _p.TextMuted);
                return;
            }
            var at = _pad;
            if (aside.Sign != WidgetSign.None)
            {
                Sign(aside.Sign, new SKPoint(X(at + 6), baseline - 5), 13, Of(aside.Tone));
                at += 17;
            }
            if (aside.Figure.Length > 0) at += Text(aside.Figure, at, baseline, 14.5f, TextWeight.SemiBold, Of(aside.Tone)) + 8;
            Text(aside.Caption, at, baseline, 14, TextWeight.Regular, _p.TextMuted);
        }

        private void Rows(float top)
        {
            if (face.Rows.Count == 0) return;
            using (var rule = Stroke(_p.Outline.WithAlpha(60), 1)) canvas.DrawLine(_pad, top - 14, _w - _pad, top - 14, rule);
            const float step = 25;
            var values = face.Rows.Max(r => WidgetText.Width(r.Value, 14, TextWeight.SemiBold));
            var names = Math.Min(170, face.Rows.Max(r => WidgetText.Width(r.Name, 14, TextWeight.Regular)));
            var notes = face.Rows.Max(r => r.Note is null ? 0 : WidgetText.Width(r.Note, 12.5f, TextWeight.Regular) + 14);
            for (var i = 0; i < face.Rows.Count; i++)
            {
                var row = face.Rows[i];
                var baseline = top + 8 + i * step;
                Text(row.Name, _pad, baseline, 14, TextWeight.Regular, _p.TextSecondary);
                TextToEnd(row.Value, _w - _pad, baseline, 14, TextWeight.SemiBold, _p.Text);
                if (row.Note is not null) TextToEnd(row.Note, _w - _pad - values - 14, baseline, 12.5f, TextWeight.Regular, _p.TextMuted);
                var (from, to) = (_pad + names + 14, _w - _pad - values - notes - 14);
                Bar(new SKRect(from, baseline - 8, to, baseline - 2), (float)row.Share, _p.Accent);
            }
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

        private void Chart(SKRect area, bool labels)
        {
            if (face.Chart is not { } chart) return;
            using (var ground = Stroke(_p.Outline.WithAlpha(look.Dark ? (byte)70 : (byte)80), Math.Max(1, Hair))) canvas.DrawLine(area.Left, area.Bottom + 0.5f, area.Right, area.Bottom + 0.5f, ground);
            if (Large && chart is LineChart or BarChart && chart.Top is { } top) Scale(area, top);
            switch (chart)
            {
                case LineChart line: Curve(area, line.Values); break;
                case BarChart bars: Bars(area, bars.Values); break;
                case MonthChart month: Month(area, month); break;
            }
            if (labels) Axis(area, chart);
        }

        private void Axis(SKRect area, WidgetChart chart)
        {
            Text(chart.From, area.Left, area.Bottom + 20, 13, TextWeight.Regular, _p.TextMuted);
            TextToEnd(chart.To, area.Right, area.Bottom + 20, 13, chart is MonthChart ? TextWeight.Regular : TextWeight.Medium, chart is MonthChart ? _p.TextMuted : _p.TextSecondary);
        }

        /// <summary>The busiest day's figure on a faint line at its height.</summary>
        private void Scale(SKRect area, string top)
        {
            using var dash = Stroke(_p.Outline.WithAlpha(90), 1);
            dash.PathEffect = SKPathEffect.CreateDash([2, 4], 0);
            canvas.DrawLine(area.Left, area.Top, area.Right, area.Top, dash);
            Text(top, area.Left, area.Top - 6, 13, TextWeight.Regular, _p.TextMuted);
        }

        private void Curve(SKRect area, IReadOnlyList<double> values)
        {
            if (values.Count < 3) return;
            var most = Math.Max(1, values.Max());
            // Room at the end for the light around today
            var right = area.Right - 6;
            var points = values.Select((v, i) => new SKPoint(X(area.Left + (right - area.Left) * i / (values.Count - 1)), area.Bottom - 2 - (area.Height - 4) * (float)(v / most))).ToArray();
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

        private void Bars(SKRect area, IReadOnlyList<double> values)
        {
            if (values.Count == 0) return;
            var most = Math.Max(1, values.Max());
            var step = area.Width / values.Count;
            var width = (float)Math.Floor(step * 0.62f);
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
                using var shape = new SKRoundRect();
                var round = Math.Min(4, width / 2);
                shape.SetRectRadii(bar, [new(round, round), new(round, round), new(0, 0), new(0, 0)]);
                if (today)
                {
                    var ink = look.Dark ? _p.Glow : _p.Accent;
                    using var inside = new SKPaint { IsAntialias = true, Color = _p.Primary.WithAlpha(look.Dark ? (byte)70 : (byte)80) };
                    canvas.DrawRoundRect(shape, inside);
                    using var line = Stroke(ink, 1.6f);
                    using var outline = new SKRoundRect();
                    outline.SetRectRadii(SKRect.Inflate(bar, -0.8f, -0.8f), [new(round, round), new(round, round), new(0, 0), new(0, 0)]);
                    canvas.DrawRoundRect(outline, line);
                    continue;
                }
                var quiet = look.Dark ? new[] { _p.Outline.WithAlpha(190), _p.Outline.WithAlpha(90) } : [_p.Outline.WithAlpha(150), _p.Outline.WithAlpha(100)];
                using var paint = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new SKPoint(0, bar.Top), new SKPoint(0, area.Bottom), lit ? Lit(_p.Accent) : quiet, SKShaderTileMode.Clamp) };
                canvas.DrawRoundRect(shape, paint);
            }
        }

        /// <summary>Each day's own amount, under the running total and on the same days.</summary>
        private void Days(SKRect area, MonthChart month)
        {
            using (var ground = Stroke(_p.Outline.WithAlpha(look.Dark ? (byte)70 : (byte)80), Math.Max(1, Hair))) canvas.DrawLine(area.Left, area.Bottom + 0.5f, area.Right, area.Bottom + 0.5f, ground);
            var name = WidgetText.Width(month.DailyLabel, 13, TextWeight.Regular);
            Text(month.DailyLabel, _w / 2 - name / 2, area.Bottom + 20, 13, TextWeight.Regular, _p.TextMuted);
            if (month.Daily.Count == 0) return;
            var most = Math.Max(0.01, month.Daily.Max(d => d.Usd));
            var step = (area.Width - 6) / Math.Max(1, month.Days - 1);
            var width = (float)Math.Floor(step * 0.6f);
            for (var i = 0; i < month.Daily.Count; i++)
            {
                var (day, usd) = month.Daily[i];
                var height = Math.Max(2, area.Height * (float)(usd / most));
                // Centred on the day's point above, so the first one is cut in half by the edge
                var middle = area.Left + (day - 1) * step;
                var bar = Mirrored(new SKRect(Math.Max(area.Left, middle - width / 2), area.Bottom - height, middle + width / 2, area.Bottom));
                using var shape = new SKRoundRect();
                shape.SetRectRadii(bar, [new(3, 3), new(3, 3), new(0, 0), new(0, 0)]);
                using var paint = new SKPaint { IsAntialias = true, Color = _p.Outline.WithAlpha(i == month.Daily.Count - 1 ? (byte)110 : (byte)190) };
                canvas.DrawRoundRect(shape, paint);
            }
        }

        private void Month(SKRect area, MonthChart month)
        {
            var most = Math.Max(1, new[] { month.Projected, month.Budget ?? 0, month.Running.Count == 0 ? 0 : month.Running[^1].Usd }.Max());
            // A budget far above the spending would press the line flat on the ground: it is then named, not drawn to scale
            var fits = month.Budget is not { } b || b <= Math.Max(month.Projected, 1) * 4;
            if (!fits) most = Math.Max(1, month.Projected) * 1.6;
            float Across(double day) => area.Left + (area.Width - 6) * (float)((day - 1) / Math.Max(1, month.Days - 1));
            float Up(double usd) => area.Bottom - 2 - (area.Height - 4) * (float)(usd / most);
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
            var points = month.Running.Select(d => new SKPoint(X(Across(d.Day)), Up(d.Usd))).ToList();
            var last = points[^1];
            if (month.Running[^1].Day < month.Days)
            {
                using var way = Stroke((bad ?? (look.Dark ? _p.Motif : _p.Edge)).WithAlpha(210), 2);
                way.PathEffect = SKPathEffect.CreateDash([1, 6], 0);
                var goal = new SKPoint(X(Across(month.Days)), Up(month.Projected));
                canvas.DrawLine(last, goal, way);
                using var ring = Stroke(bad ?? (look.Dark ? _p.Motif : _p.Edge), 2);
                canvas.DrawCircle(goal, 3.6f, ring);
            }
            // The first of the month has one point: it starts from nothing
            if (points.Count == 1) points.Insert(0, new SKPoint(X(area.Left), Up(0)));
            Glowing([.. points], area, smooth: false, bad);
            Lamp(last, bad);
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
            canvas.Save();
            canvas.Translate(at.X, at.Y);
            canvas.Scale(size / 20);
            using var ink = Stroke(colour, sign is WidgetSign.Up or WidgetSign.Down or WidgetSign.Level or WidgetSign.Check ? 2.6f : 1.9f);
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
            line.Draw(canvas, _rtl ? _w - fromStart - line.Width : fromStart, baseline, ink);
            return line.Width;
        }

        private void TextToEnd(string text, float end, float baseline, float size, TextWeight weight, SKColor colour) =>
            Text(text, end - WidgetText.Width(text, size, weight), baseline, size, weight, colour);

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
