using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// Review pictures of the widgets without a desktop (<c>TOOLS_DEMO=1 TOOLS_WIDGET_FRAMES=folder</c>): every widget, size and
/// state in both languages and themes, exact figures under the pointer, the presets on a whole screen and on smaller ones, and the two
/// wallpapers themselves. The wallpapers and the videos' pictures are drawn here, so they are ours to publish.
/// </summary>
internal static class WidgetFrames
{
    public static void Write(string folder)
    {
        Directory.CreateDirectory(folder);
        using var night = WidgetWallpaper.Draw(2560, 1440, dark: true);
        using var day = WidgetWallpaper.Draw(2560, 1440, dark: false);
        Save(night, Path.Combine(folder, "wallpaper-dark.png"));
        Save(day, Path.Combine(folder, "wallpaper-light.png"));
        // What this computer's own monitors are read as; of the path only whether there is one
        File.WriteAllLines(Path.Combine(folder, "monitors.txt"), Monitors.Now().Select(m => $"{Monitors.Named(m)}; {Monitors.About(m)}; scale {m.Scale}; known by its own path: {m.Id.StartsWith(@"\\?\", StringComparison.Ordinal)}"));
        var now = DateTimeOffset.Now;
        WidgetSnapshot Of(string state) => new(WidgetSummary.Parse(WidgetDemo.Summary(state, now)), now, WidgetProblem.None, false);
        WidgetFace Face(WidgetKind kind, WidgetSize size, WidgetSnapshot snapshot, string state = "ok", ToolsEnvironmentKind environment = ToolsEnvironmentKind.Production) =>
            WidgetFaces.Of(kind, size, snapshot, environment, now, WidgetDemo.Imports(state));
        foreach (var language in new[] { "en", "ar" })
        {
            ShellState.ApplyLanguage(language);
            Save(Number(2, 280), Path.Combine(folder, $"screen-number-{language}.png"));
            var ok = Of("ok");
            foreach (var dark in new[] { true, false })
            {
                var name = $"{language}-{(dark ? "dark" : "light")}";
                var wall = dark ? night : day;
                var looks = new WidgetLook(dark, WidgetBoard.DefaultOpacity / 100f, Pictures: WidgetDemo.Picture);
                void Sheet(string file, IEnumerable<(WidgetFace, WidgetLook)> widgets, int columns, float scale = 1) => Save(Over(wall, widgets.ToList(), columns, scale), Path.Combine(folder, $"{file}-{name}.png"));

                foreach (var kind in Enum.GetValues<WidgetKind>())
                    foreach (var size in Enum.GetValues<WidgetSize>())
                        Sheet($"{kind.ToString().ToLowerInvariant()}-{size.ToString().ToLowerInvariant()}", [(Face(kind, size, ok), looks)], 1);
                foreach (var size in Enum.GetValues<WidgetSize>())
                    Sheet("all-" + size.ToString().ToLowerInvariant(), Enum.GetValues<WidgetKind>().Select(k => (Face(k, size, ok), looks)), size == WidgetSize.Medium ? 3 : 4);
                // The other wallpaper behind it: a light picture behind the dark panels, a dark one behind the light ones
                Save(Over(dark ? day : night, Enum.GetValues<WidgetKind>().Select(k => (Face(k, WidgetSize.Medium, ok), looks)).ToList(), 3), Path.Combine(folder, $"all-medium-{name}-on-the-other-wallpaper.png"));

                // The stars and bands behind the figures: near, and with as much of a wallpaper through them as can be asked for
                foreach (var size in Enum.GetValues<WidgetSize>()) Save(Near(wall, Face(WidgetKind.Users, size, ok), looks), Path.Combine(folder, $"pattern-near-{size.ToString().ToLowerInvariant()}-{name}.png"));
                foreach (var (behind, on) in new[] { (night, "dark"), (day, "light") })
                    foreach (var scale in new[] { 1f, 1.5f })
                        Save(Over(behind, new[] { WidgetKind.Users, WidgetKind.Attention, WidgetKind.Visits, WidgetKind.Costs }.Select(k => (Face(k, WidgetSize.Medium, ok), looks with { Opacity = WidgetBoard.LeastOpacity / 100f })).ToList(), 2, scale), Path.Combine(folder, $"pattern-seen-through-{scale * 100:0}-{name}-on-{on}.png"));

                WidgetSnapshot Without(WidgetProblem problem) => new(null, null, problem, false);
                (WidgetKind Kind, WidgetSnapshot Snapshot, string State, WidgetLook Look)[] states =
                [
                    (WidgetKind.Users, WidgetSnapshot.Loading, "ok", looks),
                    (WidgetKind.Attention, Without(WidgetProblem.SignedOut), "ok", looks),
                    (WidgetKind.Visits, Without(WidgetProblem.Offline), "ok", looks),
                    (WidgetKind.Costs, Of("forbidden"), "ok", looks),
                    (WidgetKind.Visits, ok with { Problem = WidgetProblem.Offline }, "ok", looks),
                    (WidgetKind.Costs, Of("over"), "over", looks),
                    (WidgetKind.Health, Of("over"), "over", looks),
                    (WidgetKind.Jobs, Of("over"), "over", looks),
                    (WidgetKind.Cloud, Of("over"), "over", looks),
                    (WidgetKind.Attention, Of("quiet"), "quiet", looks),
                    (WidgetKind.Live, Of("quiet"), "quiet", looks),
                    (WidgetKind.Jobs, Of("quiet"), "quiet", looks),
                    (WidgetKind.Live, Of("empty"), "empty", looks),
                    (WidgetKind.Users, Of("empty"), "empty", looks),
                    (WidgetKind.Playback, Of("empty"), "empty", looks),
                    (WidgetKind.Videos, Of("failed"), "ok", looks),
                    (WidgetKind.Users, Without(WidgetProblem.NotThere), "ok", looks),
                    (WidgetKind.Users, ok, "ok", looks with { Tools = true, Hot = WidgetAction.OpenInAdmin }),
                ];
                foreach (var size in Enum.GetValues<WidgetSize>())
                    Sheet("states-" + size.ToString().ToLowerInvariant(), states.Select(s => (Face(s.Kind, size, s.Snapshot, s.State, s.Look.Tools ? ToolsEnvironmentKind.Qa : ToolsEnvironmentKind.Production), s.Look)), size == WidgetSize.Medium ? 3 : 6);
                foreach (var scale in new[] { 1.25f, 1.5f, 2f })
                    Sheet($"scaling-{scale * 100:0}", new[] { WidgetKind.Users, WidgetKind.Costs, WidgetKind.Attention }.Select(k => (Face(k, WidgetSize.Large, ok), looks)), 3, scale);
                (WidgetKind Kind, WidgetHover Hover)[] hovers =
                [
                    (WidgetKind.Users, new(FacePart.Chart, 24)), (WidgetKind.Visits, new(FacePart.Chart, 4)), (WidgetKind.Costs, new(FacePart.Chart, now.Day / 2)), (WidgetKind.Health, new(FacePart.Chart, 52)),
                    (WidgetKind.Playback, new(FacePart.Chart, 5)), (WidgetKind.Jobs, new(FacePart.Chart, 17)), (WidgetKind.Cloud, new(FacePart.Row, 2)), (WidgetKind.Videos, new(FacePart.Row, 1)),
                ];
                Sheet("hover-large", hovers.Select(h => (Face(h.Kind, WidgetSize.Large, ok), looks with { Hover = h.Hover, Tools = true })), 4);
                Sheet("hover-medium", hovers.Select(h => (Face(h.Kind, WidgetSize.Medium, ok), looks with { Hover = h.Hover, Tools = true })), 4);
                void Screen(WidgetPreset preset, ScreenArea screen, string on, bool iconsAtRight = false) =>
                    Save(WidgetScreenPicture.Draw(wall, WidgetPresets.On(preset, screen, iconsAtRight), screen, [screen], k => Face(k.Kind, k.Size, ok), looks, screen.Work.Width), Path.Combine(folder, $"preset-{preset.ToString().ToLowerInvariant()}{on}-{name}.png"));
                foreach (var preset in WidgetPresets.Ready) Screen(preset, WidgetScreenPicture.Usual, "");
                // A Windows in Arabic has its icons on the right, and the widgets begin at the left
                if (language == "ar" && dark) foreach (var preset in WidgetPresets.Ready) Screen(preset, WidgetScreenPicture.Usual, "-on-a-windows-in-arabic", iconsAtRight: true);
                if (language != "en" || !dark) continue;
                // Smaller screens and higher scaling, less a taskbar of 48
                foreach (var preset in new[] { WidgetPreset.All, WidgetPreset.Critical })
                    foreach (var (width, height, percent) in new[] { (2560, 1440, 150), (2560, 1440, 200), (1920, 1080, 100), (1920, 1080, 125), (1920, 1080, 150) })
                        Screen(preset, new ScreenArea("", new PixelBox(0, 0, width, height - 48 * percent / 100), percent / 100d, true), $"-on-{width}x{height}-at-{percent}");
            }
        }
    }

    /// <summary>Widgets on a piece of wallpaper, in rows, at real pixel size.</summary>
    private static SKImage Over(SKImage wall, IReadOnlyList<(WidgetFace Face, WidgetLook Look)> widgets, int columns, float scale = 1)
    {
        var (width, height) = WidgetPlacer.SizeOf(widgets[0].Face.Size);
        const int gap = WidgetPlacer.Gap, margin = WidgetPlacer.Margin + 8;
        var rows = (widgets.Count + columns - 1) / columns;
        columns = Math.Min(columns, widgets.Count);
        var info = new SKImageInfo((int)((2 * margin + columns * (width + gap) - gap) * scale), (int)((2 * margin + rows * (height + gap) - gap) * scale), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        // The part of the wallpaper where the widgets stand by default: the upper right
        surface.Canvas.DrawImage(wall, SKRect.Create(wall.Width - Math.Min(wall.Width, info.Width), 0, Math.Min(wall.Width, info.Width), Math.Min(wall.Height, info.Height)), info.Rect, new SKSamplingOptions(SKFilterMode.Linear));
        for (var i = 0; i < widgets.Count; i++)
        {
            using var picture = WidgetPainter.Render(widgets[i].Face, widgets[i].Look, scale);
            surface.Canvas.DrawImage(picture, (margin - WidgetPainter.Halo + i % columns * (width + gap)) * scale, (margin - WidgetPainter.Halo + i / columns * (height + gap)) * scale);
        }
        return surface.Snapshot();
    }

    /// <summary>A widget's far top corner, five times its size.</summary>
    private static SKImage Near(SKImage wall, WidgetFace face, WidgetLook look)
    {
        const float near = 5;
        const int part = 190, side = (int)(part * near);
        using var whole = WidgetPainter.Render(face, look, near);
        using var surface = SKSurface.Create(new SKImageInfo(side, side, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.DrawImage(wall, SKRect.Create(1200, 200, part, part), SKRect.Create(side, side), new SKSamplingOptions(SKFilterMode.Linear));
        surface.Canvas.DrawImage(whole, face.RightToLeft ? 0 : side - whole.Width, 0);
        return surface.Snapshot();
    }

    /// <summary>What a screen shows for a moment to tell which it is.</summary>
    private static SKImage Number(int number, int side)
    {
        using var surface = SKSurface.Create(new SKImageInfo(side, side, SKColorType.Bgra8888, SKAlphaType.Premul));
        ScreenNumbers.Paint(surface.Canvas, number, side);
        return surface.Snapshot();
    }

    private static void Save(SKImage image, string path)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }
}
