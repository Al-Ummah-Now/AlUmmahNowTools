using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>An arrangement as it stands on a screen, without its taskbar: on the Widgets page and in review frames.</summary>
internal static class WidgetScreenPicture
{
    /// <summary>The owner's: 2560 × 1440 at 100%, less the taskbar</summary>
    public static ScreenArea Usual { get; } = new("", new PixelBox(0, 0, 2560, 1392), 1, true) { Whole = new PixelBox(0, 0, 2560, 1440) };

    /// <param name="screens">All there are: those on another one than <paramref name="screen"/> are not in this picture</param>
    /// <param name="width">Of the picture, in pixels</param>
    public static SKImage Draw(SKImage wall, IReadOnlyList<WidgetEntry> entries, ScreenArea screen, IReadOnlyList<ScreenArea> screens, Func<WidgetEntry, WidgetFace> face, WidgetLook look, int width)
    {
        var boxes = WidgetPlacer.Lay(entries.Select(e => (e.Size, e.Spot, (PixelBox?)null)).ToList(), screens, WidgetService.IconsAtRight, screen);
        var scale = (float)width / screen.Work.Width;
        var info = new SKImageInfo(width, Math.Max(1, (int)Math.Round(screen.Work.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        // The wallpaper fills it and keeps its shape, as Windows does
        var fill = Math.Max((float)info.Width / wall.Width, (float)info.Height / wall.Height);
        var (w, h) = (wall.Width * fill, wall.Height * fill);
        surface.Canvas.DrawImage(wall, SKRect.Create((info.Width - w) / 2, (info.Height - h) / 2, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        var each = (float)(scale * screen.Scale);
        foreach (var (entry, place) in entries.Zip(boxes))
        {
            if (place is not { } box || WidgetPlacer.ScreenOf(box, screens).Id != screen.Id) continue;
            using var picture = WidgetPainter.Render(face(entry), look, each);
            surface.Canvas.DrawImage(picture, (box.X - screen.Work.X) * scale - WidgetPainter.Halo * each, (box.Y - screen.Work.Y) * scale - WidgetPainter.Halo * each);
        }
        return surface.Snapshot();
    }
}
