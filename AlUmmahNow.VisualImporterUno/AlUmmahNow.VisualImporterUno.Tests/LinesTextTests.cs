using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// LinesText's lines and its name for screen readers. The control itself needs Uno's UI running, which these tests do not
/// start; the review frames show it on every page that uses it.
/// </summary>
[Collection("CultureSensitive")]
public sealed class LinesTextTests
{
    [Fact]
    public void A_line_each_and_latin_lines_left_to_right_in_a_right_to_left_control()
    {
        LinesText.Layout("لم يعثر على محول المرئيات.\r\nffmpeg\n", rightToLeft: true, inPopup: false)
            .Should().Equal(("لم يعثر على محول المرئيات.", false), ("ffmpeg", true));
    }

    [Fact]
    public void A_left_to_right_control_leaves_every_line_in_its_direction()
    {
        LinesText.Layout("Not found.\nلم يعثر", rightToLeft: false, inPopup: false)
            .Should().Equal(("Not found.", false), ("لم يعثر", false));
    }

    [Fact]
    public void Blank_lines_inside_stay_and_a_break_at_the_end_adds_none()
    {
        LinesText.Layout("one\r\rtwo\r\n", rightToLeft: true, inPopup: false).Select(l => l.Text).Should().Equal("one", "", "two");
        LinesText.Layout("", rightToLeft: true, inPopup: false).Should().BeEmpty();
    }

    [Fact]
    public void In_a_popup_each_line_is_put_in_order_for_it()
    {
        var lines = new[] { "فقه الصيام: النية", "ffmpeg" };
        LinesText.Layout(string.Join("\n", lines), rightToLeft: true, inPopup: true).Select(l => l.Text)
            .Should().Equal(lines.Select(Loc.PopupLine));
    }

    [Fact]
    public void Screen_readers_get_the_whole_text()
    {
        LinesText.SpokenName("Saved.\r\nC:\\tools\n").Should().Be("Saved.\nC:\\tools");
        LinesText.SpokenName(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Microsoft.UI.Xaml.TextAlignment.Left, false, Microsoft.UI.Xaml.TextAlignment.Left)]
    [InlineData(Microsoft.UI.Xaml.TextAlignment.Left, true, Microsoft.UI.Xaml.TextAlignment.Right)]
    [InlineData(Microsoft.UI.Xaml.TextAlignment.Right, true, Microsoft.UI.Xaml.TextAlignment.Left)]
    [InlineData(Microsoft.UI.Xaml.TextAlignment.Center, true, Microsoft.UI.Xaml.TextAlignment.Center)]
    public void A_Latin_line_in_Arabic_keeps_the_edge_of_the_lines_around_it(Microsoft.UI.Xaml.TextAlignment control, bool ownLeftToRight, Microsoft.UI.Xaml.TextAlignment line)
    {
        LinesText.LineAlignment(control, ownLeftToRight).Should().Be(line);
    }

    [Fact]
    public void An_Arabic_dialog_shows_its_lines_as_they_are()
    {
        // Uno 6.5 lays a dialog out right to left in Arabic; reversing the pieces put the full stop at the start
        var culture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("ar");
            Loc.PopupLine("لن تُرفع، وتخرج من هذه القائمة.").Should().Be("لن تُرفع، وتخرج من هذه القائمة.");
            LinesText.Layout("تبقى الملفات في مجلداتها.\nfiqh-of-fasting-11.srt", rightToLeft: true, inPopup: true)
                .Should().Equal(("تبقى الملفات في مجلداتها.", false), ("fiqh-of-fasting-11.srt", true));
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }
}
