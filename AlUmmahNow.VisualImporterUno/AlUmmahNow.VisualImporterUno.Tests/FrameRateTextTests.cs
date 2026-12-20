using System.Globalization;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The frame rate agrees with its noun (owner 2026-12-20, counted nouns): «٣٠ إطارًا», «١٢٠ إطار», «٢٩٫٩٧ إطار».</summary>
[Collection("CultureSensitive")]
public sealed class FrameRateTextTests
{
    private static void WithCulture(string cultureName, Action test)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
            test();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Theory]
    [InlineData(1, "إطار واحد في الثانية")]
    [InlineData(2, "إطاران في الثانية")]
    [InlineData(3, "٣ إطارات في الثانية")]
    [InlineData(10, "١٠ إطارات في الثانية")]
    [InlineData(11, "١١ إطارًا في الثانية")]
    [InlineData(30, "٣٠ إطارًا في الثانية")]
    [InlineData(99, "٩٩ إطارًا في الثانية")]
    [InlineData(100, "١٠٠ إطار في الثانية")]
    [InlineData(101, "١٠١ إطار في الثانية")]
    [InlineData(1000, "١٠٠٠ إطار في الثانية")]
    public void Arabic_whole_rates_take_their_plural_form(double fps, string expected) =>
        WithCulture("ar", () => ApprovalViewModel.FrameRate(fps).Should().Be(expected));

    [Fact]
    public void A_fractional_rate_takes_the_singular() =>
        WithCulture("ar", () => ApprovalViewModel.FrameRate(29.97).Should().EndWith(" إطار في الثانية"));

    [Fact]
    public void English_says_one_frame() => WithCulture("en-US", () =>
    {
        ApprovalViewModel.FrameRate(1).Should().Be("1 frame a second");
        ApprovalViewModel.FrameRate(30).Should().Be("30 frames a second");
    });
}
