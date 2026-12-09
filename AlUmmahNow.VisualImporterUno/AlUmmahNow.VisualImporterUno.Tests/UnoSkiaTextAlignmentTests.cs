using System.Reflection;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The desktop runtime's text alignment fix (UnoSkiaTextFix.targets, Tools #153): under RightToLeft, Uno lays text out
/// with Left and Right swapped, so Left (Start) is the right edge as in WinUI. The layout itself needs Uno's UI running,
/// which these tests do not start; the review frames show it on every page.
/// </summary>
public sealed class UnoSkiaTextAlignmentTests
{
    private static MethodInfo? Mirror() =>
        typeof(Microsoft.UI.Xaml.Controls.TextBlock).Assembly
            .GetType("Microsoft.UI.Xaml.Documents.UnicodeText")?
            .GetMethod("MirrorForRightToLeft", BindingFlags.NonPublic | BindingFlags.Static);

    [Fact]
    public void The_runtime_in_use_is_the_fixed_one()
    {
        Mirror().Should().NotBeNull("the build should swap in the fixed Uno Skia runtime");
    }

    [Theory]
    [InlineData(TextAlignment.Left, TextAlignment.Right)]
    [InlineData(TextAlignment.Right, TextAlignment.Left)]
    [InlineData(TextAlignment.Center, TextAlignment.Center)]
    [InlineData(TextAlignment.Justify, TextAlignment.Justify)]
    public void Right_to_left_text_swaps_Left_and_Right(TextAlignment given, TextAlignment laidOut)
    {
        Mirror()!.Invoke(null, [given]).Should().Be(laidOut);
    }
}
