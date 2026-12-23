using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// Review pictures of the widgets without a desktop (<c>TOOLS_DEMO=1 TOOLS_WIDGET_FRAMES=folder</c>): every widget, size and
/// state over a dark and a light wallpaper, in both languages and themes, and the two wallpapers themselves. The wallpapers are
/// drawn here, so they are ours to publish.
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
        var now = DateTimeOffset.Now;
        foreach (var language in new[] { "en", "ar" })
        {
            ShellState.ApplyLanguage(language);
            var ok = new WidgetSnapshot(WidgetSummary.Parse(WidgetDemo.Summary("ok", now)), now, WidgetProblem.None, false);
            foreach (var dark in new[] { true, false })
            {
                var name = $"{language}-{(dark ? "dark" : "light")}";
                var looks = new WidgetLook(dark, WidgetBoard.DefaultOpacity / 100f);
                foreach (var kind in Enum.GetValues<WidgetKind>())
                    foreach (var size in WidgetBoard.SizesOf(kind))
                        foreach (var (wall, wallName) in new[] { (night, "dark"), (day, "light") })
                            Save(Over(wall, [(Face(kind, size, ok), looks)], 1), Path.Combine(folder, $"{kind.ToString().ToLowerInvariant()}-{size.ToString().ToLowerInvariant()}-{name}-on-{wallName}-wallpaper.png"));

                var states = new List<(WidgetFace, WidgetLook)>();
                WidgetSnapshot Of(string state) => new(WidgetSummary.Parse(WidgetDemo.Summary(state, now)), now, WidgetProblem.None, false);
                WidgetSnapshot Without(WidgetProblem problem) => new(null, null, problem, false);
                var medium = new (WidgetKind Kind, WidgetSnapshot Snapshot, WidgetLook Look)[]
                {
                    (WidgetKind.Users, WidgetSnapshot.Loading, looks),
                    (WidgetKind.Users, Without(WidgetProblem.SignedOut), looks),
                    (WidgetKind.Visits, Without(WidgetProblem.Offline), looks),
                    (WidgetKind.Costs, Of("forbidden"), looks),
                    (WidgetKind.Visits, ok with { Problem = WidgetProblem.Offline }, looks),
                    (WidgetKind.Costs, Of("over"), looks),
                    (WidgetKind.Users, Of("empty"), looks),
                    (WidgetKind.Visits, Of("empty"), looks),
                    (WidgetKind.Users, ok, looks with { Tools = true, Hot = WidgetAction.OpenInAdmin }),
                    (WidgetKind.Users, Without(WidgetProblem.NotThere), looks),
                };
                foreach (var one in medium) states.Add((Face(one.Kind, WidgetSize.Medium, one.Snapshot, one.Snapshot == ok && one.Look.Tools ? ToolsEnvironmentKind.Qa : ToolsEnvironmentKind.Production), one.Look));
                Save(Over(dark ? night : day, states, 2), Path.Combine(folder, $"states-medium-{name}.png"));
                Save(Over(dark ? night : day, medium.Select(m => (Face(m.Kind, WidgetSize.Small, m.Snapshot), m.Look)).ToList(), 5), Path.Combine(folder, $"states-small-{name}.png"));
                foreach (var scale in new[] { 1.25f, 1.5f, 2f })
                    Save(Over(dark ? night : day, [(Face(WidgetKind.Users, WidgetSize.Medium, ok), looks), (Face(WidgetKind.Visits, WidgetSize.Medium, ok), looks), (Face(WidgetKind.Costs, WidgetSize.Medium, ok), looks)], 1, scale), Path.Combine(folder, $"scaling-{scale * 100:0}-{name}.png"));
            }
        }

        WidgetFace Face(WidgetKind kind, WidgetSize size, WidgetSnapshot snapshot, ToolsEnvironmentKind environment = ToolsEnvironmentKind.Production) =>
            WidgetFaces.Of(kind, size, snapshot, environment, now);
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

    private static void Save(SKImage image, string path)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
    }
}
