using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.UI.Xaml.Controls;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The desktop runtime's fix for marks (UnoSkiaTextFix.targets). A font says how far above its place a mark stands, and the
/// canvas counts downwards, so the distance has to be taken away. Uno added it, and a shadda over a low letter flew above it.
/// Scroll check takes the pictures of it; this looks at the Uno this app is built with.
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

    private static string? Calls(MethodInfo from, byte[] il, int at)
    {
        try { return from.Module.ResolveMethod(BitConverter.ToInt32(il, at + 1))?.Name; }
        catch (Exception e) when (e is ArgumentException or BadImageFormatException or TypeLoadException or FileNotFoundException) { return null; }
    }
}
