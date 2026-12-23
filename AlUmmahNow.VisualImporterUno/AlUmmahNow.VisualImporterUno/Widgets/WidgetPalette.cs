using AlUmmahNow.ToolsCore.Widgets;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// The Fanous colours the widgets draw with. They draw outside XAML, where the theme's resources cannot be read, so the
/// values are repeated here; WidgetPaletteTests holds each to Themes/Fawanees/Fanous.Colors.xaml.
/// </summary>
internal sealed record WidgetPalette(
    bool Dark, SKColor Surface, SKColor Raised, SKColor Background,
    SKColor Text, SKColor TextSecondary, SKColor TextMuted,
    SKColor Accent, SKColor Glow, SKColor Edge, SKColor Motif, SKColor Outline,
    SKColor Success, SKColor Error, SKColor Primary, SKColor OnPrimary)
{
    /// <summary>Worth a look: the theme's gold, as its accents</summary>
    public SKColor Warning { get; init; } = Accent;

    public static readonly WidgetPalette Night = new(true,
        C(0x0E2B3D), C(0x184456), C(0x09151E), C(0xF7F1E8), C(0xD6DFE2), C(0xB0C0C8),
        C(0xF4AE3A), C(0xFBC661), C(0xFFD98A), C(0xF5CF92), C(0x8BA3AE), C(0x4ADE80), C(0xFF9C94), C(0xF4AE3A), C(0x09151E));

    public static readonly WidgetPalette Day = new(false,
        C(0xFFFDF9), C(0xFFFFFF), C(0xF3EEE5), C(0x16232B), C(0x35434B), C(0x4B5860),
        C(0x8A4900), C(0xA85600), C(0x8A5A12), C(0xB98C52), C(0x7A7468), C(0x0F5A2C), C(0xB00020), C(0xF4AE3A), C(0x09151E));

    /// <summary>
    /// The colours for a panel this solid. When more of the wallpaper comes through than by default, the quiet text and the
    /// coloured figures move towards the main text, so they stay readable over a white photo and over a black one.
    /// </summary>
    public static WidgetPalette Of(bool dark, float opacity)
    {
        var palette = dark ? Night : Day;
        return opacity >= WidgetBoard.DefaultOpacity / 100f ? palette : palette with
        {
            TextMuted = palette.TextSecondary,
            Success = Mix(palette.Success, palette.Text, 0.65f),
            Error = Mix(palette.Error, palette.Text, 0.65f),
            Warning = Mix(palette.Warning, palette.Text, 0.65f),
        };
    }

    internal static SKColor Mix(SKColor a, SKColor b, float part) => new(
        (byte)(a.Red + (b.Red - a.Red) * part), (byte)(a.Green + (b.Green - a.Green) * part), (byte)(a.Blue + (b.Blue - a.Blue) * part), a.Alpha);

    private static SKColor C(uint rgb) => new(0xFF000000 | rgb);
}
