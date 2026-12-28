using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// Two of the desktop runtime's fixes (UnoSkiaTextFix.targets), read from the Uno this app is built with; Scroll check
/// takes the pictures of them. A font says how far above its place a mark stands, and the canvas counts downwards, so the
/// distance has to be taken away: Uno added it, and a shadda over a low letter flew above it. And a text box has to scroll
/// to its caret at once: over a second, a box that grew meanwhile stayed scrolled past its text.
/// </summary>
public sealed class UnoSkiaTextMarksTests
{
    [Fact]
    public void A_marks_distance_above_the_line_is_taken_away()
    {
        var draw = typeof(TextBlock).Assembly.GetType("Microsoft.UI.Xaml.Documents.UnicodeText", throwOnError: true)!
            .GetMethod("Draw", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        var il = draw.GetMethodBody()!.GetILAsByteArray()!;

        var offsets = Enumerable.Range(0, il.Length - 5)
            .Where(at => (il[at] == OpCodes.Call.Value || il[at] == OpCodes.Callvirt.Value) && Calls(draw, il, at) == "get_YOffset")
            .ToList();
        offsets.Should().ContainSingle();
        // The offset times the font's scale, then on to the line's place, then the point made of it
        var onto = Enumerable.Range(offsets[0] + 5, il.Length - offsets[0] - 7)
            .First(at => il[at] == OpCodes.Mul.Value && il[at + 2] == OpCodes.Newobj.Value) + 1;
        il[onto].Should().Be((byte)OpCodes.Sub.Value);
    }

    [Fact]
    public void A_text_box_scrolls_to_its_caret_at_once()
    {
        var scroll = typeof(TextBox).GetMethod("UpdateScrolling", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(bool)])!;
        var il = scroll.GetMethodBody()!.GetILAsByteArray()!;

        var changes = Enumerable.Range(1, il.Length - 6)
            .Where(at => (il[at] == OpCodes.Call.Value || il[at] == OpCodes.Callvirt.Value) && Called(scroll, il, at)?.Name == "ChangeView")
            .ToList();
        changes.Should().ContainSingle();
        Called(scroll, il, changes[0])!.GetParameters().Last().Name.Should().Be("disableAnimation");
        il[changes[0] - 1].Should().Be((byte)OpCodes.Ldc_I4_1.Value);
    }

    private static string? Calls(MethodInfo from, byte[] il, int at) => Called(from, il, at)?.Name;

    private static MethodBase? Called(MethodInfo from, byte[] il, int at)
    {
        try { return from.Module.ResolveMethod(BitConverter.ToInt32(il, at + 1)); }
        catch (Exception e) when (e is ArgumentException or BadImageFormatException or TypeLoadException or FileNotFoundException) { return null; }
    }
}
