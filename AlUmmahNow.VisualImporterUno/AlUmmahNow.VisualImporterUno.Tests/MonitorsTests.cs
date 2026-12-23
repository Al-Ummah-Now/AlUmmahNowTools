using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>What a monitor is called on the Widgets page and in the menus, and where its number shows.</summary>
[Collection("CultureSensitive")]
public class MonitorsTests
{
    private static ScreenArea Screen(string name, bool main = false, bool builtIn = false, double scale = 1) =>
        new("id", new PixelBox(-2560, 300, 2560, 1392), scale, main) { Whole = new PixelBox(-2560, 300, 2560, 1440), Name = name, BuiltIn = builtIn, Number = 2 };

    [Theory]
    [InlineData("en", "Desk 27", true, false, "Screen 2, Desk 27, Main", "Desk 27, 2560 × 1440, Main")]
    [InlineData("en", "", false, false, "Screen 2", "2560 × 1440")]
    [InlineData("en", "", false, true, "Screen 2, Built-in screen", "Built-in screen, 2560 × 1440")]
    [InlineData("ar", "Desk 27", true, false, "الشاشة ٢، Desk 27، الرئيسية", "Desk 27، ٢٥٦٠ × ١٤٤٠، الرئيسية")]
    [InlineData("ar", "", false, true, "الشاشة ٢، الشاشة المدمجة", "الشاشة المدمجة، ٢٥٦٠ × ١٤٤٠")]
    public void A_monitor_has_its_number_its_name_and_its_size(string language, string name, bool main, bool builtIn, string named, string about)
    {
        ShellState.ApplyLanguage(language);
        try { Assert.Equal((named, about), (Monitors.Named(Screen(name, main, builtIn)), Monitors.About(Screen(name, main, builtIn)))); }
        finally { ShellState.ApplyLanguage("en"); }
    }

    [Theory]
    [InlineData(1, 280)]
    [InlineData(1.5, 420)]
    [InlineData(8, 1440)]
    public void Its_number_shows_in_the_middle_of_it(double scale, int side)
    {
        var box = ScreenNumbers.Place(Screen("", scale: scale));
        Assert.Equal((side, side, -1280, 1020), (box.Width, box.Height, box.X + box.Width / 2, box.Y + box.Height / 2));
    }
}
