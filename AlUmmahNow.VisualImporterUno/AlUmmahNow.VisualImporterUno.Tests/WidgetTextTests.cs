using AlUmmahNow.VisualImporterUno.Widgets;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class WidgetTextTests
{
    /// <summary>The line as the eye meets it from left to right, right-to-left stretches turned round.</summary>
    private static string Seen(string text, bool rightToLeft) =>
        string.Concat(BidiRuns.Order(text, rightToLeft).Select(r => r.RightToLeft ? string.Concat(text.Substring(r.Start, r.Length).Reverse()) : text.Substring(r.Start, r.Length)));

    [Theory]
    [InlineData("Today: 43", false, "Today: 43")]
    [InlineData("$266.38", false, "$266.38")]
    [InlineData("اليوم: ٤٣", true, "٤٣ :مويلا")]
    [InlineData("٢٨٫٥ ألف في ٧ أيام", true, "مايأ ٧ يف فلأ ٢٨٫٥")]
    [InlineData("آخر 30 يوم", true, "موي 30 رخآ")]
    [InlineData("من Bunny اليوم", true, "مويلا Bunny نم")]
    [InlineData("(قطر)", true, ")رطق(")]
    public void A_line_is_ordered_as_it_is_read(string text, bool rightToLeft, string seen) =>
        Seen(text, rightToLeft).Should().Be(seen);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("٪")]
    [InlineData("2:05 – 3:10")]
    [InlineData("a١b")]
    public void Every_letter_is_drawn_once(string text)
    {
        foreach (var rightToLeft in new[] { true, false })
            BidiRuns.Order(text, rightToLeft).SelectMany(r => Enumerable.Range(r.Start, r.Length)).Order().Should().Equal(Enumerable.Range(0, text.Length));
    }

    [Fact]
    public void Arabic_letters_are_joined()
    {
        // Joined forms are narrower than the four letters on their own
        var joined = WidgetText.Width("سنسن", 20, TextWeight.Regular);
        joined.Should().BeLessThan("سنسن".Sum(c => WidgetText.Width(c.ToString(), 20, TextWeight.Regular)));
    }

    /// <summary>A video's title is in any language, whatever the app's own.</summary>
    [Theory]
    [InlineData("Friday from Istanbul", false)]
    [InlineData("الجمعة من إسطنبول", true)]
    [InlineData("«2026» سورة الرحمن", true)]
    [InlineData("12:30", null)]
    public void A_title_is_read_from_its_own_side(string text, bool? rightToLeft) => BidiRuns.StartsRightToLeft(text).Should().Be(rightToLeft);

    /// <summary>The widgets' fonts have Latin and Arabic letters; others come from the system's, and none is lost.</summary>
    [Theory]
    [InlineData("Привет")]
    [InlineData("मेरा गाँव")]
    [InlineData("東京のモスク")]
    [InlineData("Live 🕌 now")]
    public void Another_script_is_drawn_too(string text)
    {
        WidgetText.Width(text, 20, TextWeight.Regular).Should().BeGreaterThan(20);
        WidgetText.Fit(text, 20, TextWeight.Regular, 30).Should().EndWith("…");
    }

    [Fact]
    public void Lines_are_about_as_long_as_each_other()
    {
        const string text = "Your account can see users and visits, and not the costs.";
        var lines = WidgetText.Wrap(text, 14.5f, TextWeight.Regular, 300, 3);

        lines.Should().HaveCount(2);
        string.Join(" ", lines).Should().Be(text);
        lines[1].Split(' ').Length.Should().BeGreaterThan(2);
    }
}
