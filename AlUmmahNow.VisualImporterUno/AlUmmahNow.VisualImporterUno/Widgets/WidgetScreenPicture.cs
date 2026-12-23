using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>A ready layout as it stands on a 2560 × 1440 screen with a taskbar, at any scale: on the Widgets page and in review frames.</summary>
internal static class WidgetScreenPicture
{
    private const int Width = 2560, Height = 1440, Taskbar = 48;

    public static SKImage Draw(SKImage wall, WidgetLayout layout, Func<WidgetEntry, WidgetFace> face, WidgetLook look, float scale = 1)
    {
        var screen = new ScreenArea("", new PixelBox(0, 0, Width, Height - Taskbar), 1, true);
        var entries = WidgetLayouts.Of(layout, screen);
        var boxes = WidgetPlacer.Lay(entries.Select(e => (e.Size, (WidgetSpot?)null, (PixelBox?)null)).ToList(), [screen]);
        var info = new SKImageInfo((int)Math.Round(Width * scale), (int)Math.Round(Height * scale), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.DrawImage(wall, info.Rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        foreach (var (entry, box) in entries.Zip(boxes))
        {
            using var picture = WidgetPainter.Render(face(entry), look, scale);
            surface.Canvas.DrawImage(picture, (box.X - WidgetPainter.Halo) * scale, (box.Y - WidgetPainter.Halo) * scale);
        }
        return surface.Snapshot();
    }
}
