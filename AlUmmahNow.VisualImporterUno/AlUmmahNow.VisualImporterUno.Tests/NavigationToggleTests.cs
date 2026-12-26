using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public class NavigationToggleTests
{
    [Theory]
    [InlineData(false, false, NavigationViewPaneDisplayMode.Left, true)]
    [InlineData(true, false, NavigationViewPaneDisplayMode.LeftCompact, false)]
    // Narrow: only its icons take room beside the page, and once opened it lies over the page
    [InlineData(false, true, NavigationViewPaneDisplayMode.LeftCompact, false)]
    [InlineData(true, true, NavigationViewPaneDisplayMode.LeftCompact, false)]
    public void An_open_menu_never_squeezes_the_page_of_a_narrow_window(bool collapsed, bool narrow, NavigationViewPaneDisplayMode mode, bool open)
    {
        Assert.Equal((mode, open), WorkspaceView.PaneFor(collapsed, narrow));
    }

    [Theory]
    [InlineData("en", true, "\uE76B", "Collapse navigation")]
    [InlineData("en", false, "\uE76C", "Expand navigation")]
    [InlineData("ar", true, "\uE76C", "طي قائمة التنقل")]
    [InlineData("ar", false, "\uE76B", "توسيع قائمة التنقل")]
    public void The_glyph_points_toward_the_destination_and_the_label_names_the_action(string language, bool open, string glyph, string label)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal((glyph, label), WorkspaceView.PaneToggleAppearance(open, Loc.IsArabic));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
