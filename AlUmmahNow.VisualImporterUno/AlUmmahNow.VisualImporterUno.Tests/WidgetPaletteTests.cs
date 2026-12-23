using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Widgets;
using FluentAssertions;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The widgets draw outside XAML with a copy of the theme's colours: the copy has to be true, and readable on any wallpaper.</summary>
public sealed class WidgetPaletteTests
{
    private static string AppFolder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "AlUmmahNow.VisualImporterUno");

    [Theory]
    [InlineData(true, "Default")]
    [InlineData(false, "Light")]
    public void Every_colour_is_the_themes(bool dark, string theme)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var colours = XDocument.Load(Path.Combine(AppFolder(), "Themes", "Fawanees", "Fanous.Colors.xaml")).Descendants()
            .Single(e => e.Name.LocalName == "ResourceDictionary" && (string?)e.Attribute(x + "Key") == theme)
            .Elements().Where(e => e.Name.LocalName == "Color").ToDictionary(e => (string)e.Attribute(x + "Key")!, e => SKColor.Parse(e.Value));
        var palette = WidgetPalette.Of(dark, 1);

        new Dictionary<string, SKColor>
        {
            ["FanousSurfaceColor"] = palette.Surface, ["FanousSurfaceRaisedColor"] = palette.Raised, ["FanousBackgroundColor"] = palette.Background,
            ["FanousTextPrimaryColor"] = palette.Text, ["FanousTextSecondaryColor"] = palette.TextSecondary, ["FanousTextMutedColor"] = palette.TextMuted,
            ["FanousAccentColor"] = palette.Accent, ["FanousFocusGlowColor"] = palette.Glow, ["FanousPrimaryEdgeColor"] = palette.Edge,
            ["FanousMotifColor"] = palette.Motif, ["FanousOutlineColor"] = palette.Outline, ["FanousSuccessTextColor"] = palette.Success,
            ["FanousErrorTextColor"] = palette.Error, ["FanousPrimaryColor"] = palette.Primary, ["FanousOnPrimaryColor"] = palette.OnPrimary,
        }.Should().AllSatisfy(pair => colours[pair.Key].Should().Be(pair.Value, pair.Key));
    }

    /// <summary>The hardest wallpapers there are: plain white behind the dark panel, plain black behind the light one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Text_is_readable_over_any_wallpaper_at_every_opacity(bool dark)
    {
        for (var opacity = WidgetBoard.LeastOpacity; opacity <= 100; opacity += 5)
        {
            var palette = WidgetPalette.Of(dark, opacity / 100f);
            var panel = WidgetPalette.Mix(dark ? SKColors.White : SKColors.Black, palette.Surface, opacity / 100f);
            foreach (var ink in new[] { palette.Text, palette.TextSecondary, palette.TextMuted, palette.Success, palette.Error, palette.Warning })
                Contrast(ink, panel).Should().BeGreaterThanOrEqualTo(4.5, "{0} on a panel of {1}%", ink, opacity);
            // Lines and bars
            Contrast(dark ? palette.Glow : palette.Accent, panel).Should().BeGreaterThanOrEqualTo(3, "the chart on a panel of {0}%", opacity);
        }
    }

    internal static double Contrast(SKColor a, SKColor b)
    {
        var (x, y) = (Light(a), Light(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        static double Light(SKColor c) => 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);
        static double Linear(byte v) => v / 255.0 is <= 0.04045 and var low ? low / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
    }
}
