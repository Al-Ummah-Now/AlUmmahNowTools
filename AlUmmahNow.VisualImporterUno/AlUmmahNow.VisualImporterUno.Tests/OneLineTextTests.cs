using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>A name that does not fit ends with "…", as Uno's Skia text never draws one itself.</summary>
public sealed class OneLineTextTests
{
    // Each character one wide
    private static string Fit(string text, double room) => OneLineText.Fit(text, room, t => t.Length);

    [Theory]
    [InlineData("lesson.mp4", 10, "lesson.mp4")]
    [InlineData("lesson.mp4", double.PositiveInfinity, "lesson.mp4")]
    [InlineData("lesson.mp4", 7, "lesson…")]
    [InlineData("Mariam Haddad", 8, "Mariam…")]
    [InlineData("مريم الحداد", 7, "مريم ا…")]
    [InlineData("lesson.mp4", 0, "…")]
    [InlineData("", 5, "")]
    public void As_much_as_there_is_room_for(string text, double room, string shown) => Fit(text, room).Should().Be(shown);

    [Fact]
    public void A_letter_keeps_its_marks_and_its_other_half()
    {
        Fit("معرّف", 5).Should().Be("معرّف");
        Fit("معرّفات", 5).Should().Be("معرّ…");
        Fit("معرّفات", 4).Should().Be("مع…");
        Fit("ab😀cd", 4).Should().Be("ab…");
    }
}
