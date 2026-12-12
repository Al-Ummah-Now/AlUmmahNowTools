using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public class NavigationToggleTests
{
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
