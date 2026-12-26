using System.Reflection;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The desktop runtime's text alignment fix (UnoSkiaTextFix.targets, Tools #153): under RightToLeft, Uno lays text out
/// with Left and Right swapped, so Left (Start) is the right edge as in WinUI. These tests build Uno's text layout
/// (UnicodeText) through its patched constructor, with no UI running, and read the alignment it keeps.
/// </summary>
public sealed class UnoSkiaTextAlignmentTests
{
    private static readonly Assembly Uno = typeof(TextBlock).Assembly;
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>The alignment UnicodeText lays out with, for empty text (it keeps it in <c>_textAlignment</c>).</summary>
    private static TextAlignment LaidOut(FlowDirection flow, TextAlignment given) =>
        (TextAlignment)Text.GetField("_textAlignment", Hidden)!.GetValue(Empty(flow, given))!;

    private static readonly Type Text = Uno.GetType("Microsoft.UI.Xaml.Documents.UnicodeText", throwOnError: true)!;

    /// <summary>Empty text laid out 200 wide.</summary>
    private static object Empty(FlowDirection flow, TextAlignment given)
    {
        var fontDetails = Uno.GetType("Microsoft.UI.Xaml.Documents.TextFormatting.FontDetails", throwOnError: true)!;
        var font = fontDetails.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static, [typeof(SKTypeface), typeof(float)])!
            .Invoke(null, [SKTypeface.Default, 14f]);
        var constructor = Text.GetConstructors(Hidden).Single(c => c.GetParameters().Any(p => p.Name == "textAlignment"));
        object?[] args =
        [
            new Windows.Foundation.Size(200, 100), Array.Empty<Inline>(), font, 0, 0f, LineStackingStrategy.MaxHeight,
            flow, (TextAlignment?)given, TextWrapping.Wrap, null,
        ];
        return constructor.Invoke(args);
    }

    [Theory]
    // Where one begins to type: the right in an Arabic box, and in a left-to-right one aligned to the right
    [InlineData(FlowDirection.RightToLeft, TextAlignment.Left, 198)]
    [InlineData(FlowDirection.LeftToRight, TextAlignment.Right, 198)]
    [InlineData(FlowDirection.LeftToRight, TextAlignment.Center, 100)]
    [InlineData(FlowDirection.LeftToRight, TextAlignment.Left, 0)]
    public void The_caret_of_an_empty_box_is_where_its_text_starts(FlowDirection flow, TextAlignment given, double x)
    {
        var caret = Text.GetMethod("GetCaretRectForIndex")!.Invoke(Empty(flow, given), [0, 2f]);
        ((Windows.Foundation.Rect)caret!).X.Should().Be(x);
    }

    [Theory]
    [InlineData(TextAlignment.Left, TextAlignment.Right)]
    [InlineData(TextAlignment.Right, TextAlignment.Left)]
    [InlineData(TextAlignment.Center, TextAlignment.Center)]
    [InlineData(TextAlignment.Justify, TextAlignment.Justify)]
    [InlineData(TextAlignment.DetectFromContent, TextAlignment.DetectFromContent)]
    public void Right_to_left_text_swaps_Left_and_Right(TextAlignment given, TextAlignment laidOut)
    {
        LaidOut(FlowDirection.RightToLeft, given).Should().Be(laidOut);
    }

    [Theory]
    [InlineData(TextAlignment.Left)]
    [InlineData(TextAlignment.Right)]
    [InlineData(TextAlignment.Center)]
    [InlineData(TextAlignment.Justify)]
    [InlineData(TextAlignment.DetectFromContent)]
    public void Left_to_right_text_keeps_its_alignment(TextAlignment given)
    {
        LaidOut(FlowDirection.LeftToRight, given).Should().Be(given);
    }
}
