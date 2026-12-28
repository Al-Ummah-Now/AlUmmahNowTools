using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The desktop runtime's fix for marks (UnoSkiaTextFix.targets): a mark is drawn where the font puts it. Uno turned the
/// distance upside down, and a shadda over a low letter flew above it. These tests draw through Uno's own text layout and look
/// at the pixels; the letters are Latin, as every system has a font that raises an accent over a capital.
/// </summary>
public sealed class UnoSkiaTextMarksTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static readonly Assembly Uno = typeof(TextBlock).Assembly;

    [Fact]
    public void An_accent_over_a_capital_is_above_it()
    {
        var letter = Top("X");
        var marked = Top("X\u0301");
        letter.Should().BeGreaterThan(0);
        // An accent stands clear of a capital by about a fifth of the letter; turned upside down it lies in it
        (letter - marked).Should().BeGreaterThan(8);
    }

    /// <summary>The first row with ink of a text 100 high.</summary>
    private static int Top(string text)
    {
        using var bitmap = new SKBitmap(400, 200);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        Draw(canvas, text);
        canvas.Flush();
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
                if (bitmap.GetPixel(x, y).Red < 128) return y;
        return -1;
    }

    private static void Draw(SKCanvas canvas, string text)
    {
        var layout = Uno.GetType("Microsoft.UI.Xaml.Documents.UnicodeText", throwOnError: true)!;
        var details = Uno.GetType("Microsoft.UI.Xaml.Documents.TextFormatting.FontDetails", throwOnError: true)!;
        var font = details.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static, [typeof(SKTypeface), typeof(float)])!.Invoke(null, [SKTypeface.Default, 100f]);
        var run = new Run { Text = text, FontSize = 100, FontFamily = new FontFamily("Arial"), Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        var made = layout.GetConstructors(Hidden).Single(c => c.GetParameters().Any(p => p.Name == "textAlignment")).Invoke(
        [
            new Windows.Foundation.Size(400, 200), new Inline[] { run }, font, 0, 0f, LineStackingStrategy.MaxHeight,
            FlowDirection.LeftToRight, (TextAlignment?)TextAlignment.Left, TextWrapping.NoWrap, null,
        ]);

        // What it draws on is a ref struct that reflection cannot hold: a small method makes it and passes it on
        var session = typeof(Visual).GetNestedType("PaintingSession", BindingFlags.NonPublic)!;
        var draw = layout.GetMethod("Draw", Hidden)!;
        var call = new DynamicMethod("DrawText", null, [typeof(object), typeof(SKCanvas), typeof(Matrix4x4).MakeByRefType()], layout, skipVisibility: true);
        var il = call.GetILGenerator();
        var at = il.DeclareLocal(session);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Newobj, session.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single());
        il.Emit(OpCodes.Stloc, at);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, layout);
        il.Emit(OpCodes.Ldloca, at);
        // No caret, no selection
        foreach (var rest in draw.GetParameters().Skip(1))
        {
            var none = il.DeclareLocal(rest.ParameterType);
            il.Emit(OpCodes.Ldloca, none);
            il.Emit(OpCodes.Initobj, rest.ParameterType);
            il.Emit(OpCodes.Ldloc, none);
        }
        il.Emit(OpCodes.Callvirt, draw);
        il.Emit(OpCodes.Ret);
        var matrix = Matrix4x4.Identity;
        call.CreateDelegate<Drawer>()(made, canvas, ref matrix);
    }

    private delegate void Drawer(object text, SKCanvas canvas, ref Matrix4x4 matrix);
}
