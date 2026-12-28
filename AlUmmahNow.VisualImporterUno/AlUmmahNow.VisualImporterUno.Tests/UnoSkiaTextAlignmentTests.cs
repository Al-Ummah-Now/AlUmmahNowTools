using System.Reflection;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The desktop runtime's text alignment fix (UnoSkiaTextFix.targets, Tools #153): under RightToLeft, Uno lays text out
/// with Left and Right swapped, so Left (Start) is the right edge as in WinUI. These tests build Uno's text layout
/// (UnicodeText) through its patched constructor, with no UI running, and read the alignment and the lines it keeps.
/// </summary>
[Collection(nameof(UnoSkiaTextAlignmentTests))]
[CollectionDefinition(nameof(UnoSkiaTextAlignmentTests), DisableParallelization = true)]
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
        var constructor = Text.GetConstructors(Hidden).Single(c => c.GetParameters().Any(p => p.Name == "textAlignment"));
        object?[] args =
        [
            new Windows.Foundation.Size(200, 100), Array.Empty<Inline>(), Font(14), 0, 0f, LineStackingStrategy.MaxHeight,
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

    /// <summary>
    /// A wrapped line ends in a space, which has no place of its own. Uno counted it: the text was wider than its place, and
    /// an Arabic line was pushed out at the right, where it starts, so its first letter was cut.
    /// </summary>
    [Theory]
    [InlineData(FlowDirection.RightToLeft, "سلسلة السيرة النبوية ودروس الفقه مع الشيخ أحمد الأزهري")]
    [InlineData(FlowDirection.LeftToRight, "Weekly lessons on the jurisprudence of worship with the shaykh")]
    public void A_wrapped_line_starts_at_its_edge_at_every_width(FlowDirection flow, string words) => OnUiThread(() =>
    {
        var pushed = 0;
        for (var width = 80; width <= 260; width++)
        {
            var (needs, lines) = LayOut(flow, words, width);
            needs.Should().BeLessThanOrEqualTo(width);
            foreach (var (start, length) in lines)
            {
                if (flow == FlowDirection.RightToLeft) (start + length).Should().BeApproximately(width, 0.01f);
                else start.Should().Be(0);
                if (length > width) pushed++;
            }
        }
        // The widths where the space has no room, which is what this is about
        pushed.Should().BeGreaterThan(0);
    });

    private static (double Needs, List<(float Start, float Length)> Lines) LayOut(FlowDirection flow, string words, double width)
    {
        object?[] args =
        [
            new Windows.Foundation.Size(width, 1000), new Inline[] { new Run { Text = words, FontSize = 20, FlowDirection = flow, FontFamily = new FontFamily(OperatingSystem.IsLinux() ? "DejaVu Sans" : "Arial") } }, Font(20), 0, 0f, LineStackingStrategy.MaxHeight,
            flow, (TextAlignment?)TextAlignment.Left, TextWrapping.Wrap, null,
        ];
        var laidOut = Text.GetConstructors(Hidden).Single(c => c.GetParameters().Any(p => p.Name == "textAlignment")).Invoke(args);
        var lines = ((System.Collections.IEnumerable)Text.GetField("_lines", Hidden)!.GetValue(laidOut)!).Cast<object>()
            .Select(line => ((float)Of(line, "xAlignmentOffset"), ((System.Collections.IEnumerable)Of(line, "runs")).Cast<object>().Sum(run => (float)Of(run, "width"))))
            .ToList();
        return (((Windows.Foundation.Size)args[^1]!).Width, lines);

        static object Of(object part, string name) => part.GetType().GetProperty(name, Hidden | BindingFlags.Public)!.GetValue(part)!;
    }

    private static object Font(float size) => Uno.GetType("Microsoft.UI.Xaml.Documents.TextFormatting.FontDetails", throwOnError: true)!
        .GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static, [typeof(SKTypeface), typeof(float)])!.Invoke(null, [SKTypeface.Default, size])!;

    /// <summary>
    /// Lays out words with what an app gives Uno when it starts: a UI thread, and the library that knows letters. The thread is
    /// the test's own and ends with it: Uno remembers on it that it is the UI's, and a later test there would wait for one.
    /// </summary>
    private static void OnUiThread(Action test)
    {
        var uiThread = Type.GetType("Uno.UI.Dispatching.NativeDispatcher, Uno.UI.Dispatching", throwOnError: true)!
            .GetField("HasThreadAccessOverride", BindingFlags.NonPublic | BindingFlags.Static)!;
        var before = uiThread.GetValue(null);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                var here = Environment.CurrentManagedThreadId;
                uiThread.SetValue(null, () => Environment.CurrentManagedThreadId == here);
                Text.GetNestedType("ICU", BindingFlags.NonPublic)!.GetMethod("SetDataAssembly", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [typeof(App).Assembly]);
                test();
            }
            catch (Exception e) { failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        });
        thread.Start();
        thread.Join();
        uiThread.SetValue(null, before);
        failed?.Throw();
    }
}
