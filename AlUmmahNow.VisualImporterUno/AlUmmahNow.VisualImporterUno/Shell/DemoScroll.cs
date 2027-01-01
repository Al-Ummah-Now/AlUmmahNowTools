#if !WINDOWS
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Measures the scroll bars for scripts/scroll-check.mjs, demo only (<c>TOOLS_DEMO_SCROLL_LOG=file</c>, with <c>TOOLS_SCREENSHOT</c>):
/// no control and no text may lie under a bar at its widest, at the top and at the end; no two of them may lie over each other; nothing is scrolled past its end;
/// a dialog's content is in its middle, scrolled or not, and has one scrolling area; and no text anywhere is wider than its place (Uno's Skia text knows no TextTrimming:
/// such a text is cut in the middle of a letter, without "…"). <c>TOOLS_DEMO_SCROLL=end</c> leaves the frame at the end, with the widest bar.
/// </summary>
internal static class DemoScroll
{
    /// <summary>The outline of a control that has the keyboard, drawn around it.</summary>
    private const double Outline = 3;

    public static async Task CheckAsync(Window window, string path)
    {
        var lines = new List<string>();
        try
        {
            var root = (UIElement)window.Content!;
            var dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot!).Select(p => Self(p.Child).FirstOrDefault(e => e is FrameworkElement { Name: "BackgroundElement", ActualHeight: > 0 })).OfType<FrameworkElement>().FirstOrDefault();
            var end = Environment.GetEnvironmentVariable("TOOLS_DEMO_SCROLL") == "end";
            var areas = Self(dialog ?? root).OfType<ScrollViewer>().Where(s => s.Visibility == Visibility.Visible && AppDialogs.IsShown(s) && Scrolls(s) && !InsideBox(s)).ToList();
            lines.Add($"shown\t{(dialog is null ? "page" : "dialog")}\t{areas.Count}");
            if (dialog is not null) Middle(dialog, areas, lines);
            // With a dialog, also the lists and tips open over it
            foreach (var place in dialog is null ? [root] : VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot!).Select(p => p.Child))
            {
                // A row kept for later has the width it was last tried at: named in the log, and no problem of the page
                foreach (var (cut, kept) in CutTexts(place)) lines.Add($"{(kept ? "kept" : "FAIL")}\t{cut}");
                foreach (var over in Overlaps(place)) lines.Add($"FAIL\t{over}");
                // Uno draws a text's padding on the side it is written for, whatever the direction
                foreach (var text in Self(place).OfType<TextBlock>().Where(t => t.FlowDirection == FlowDirection.RightToLeft && Math.Abs(t.Padding.Left - t.Padding.Right) > 1 && !string.IsNullOrWhiteSpace(t.Text) && t.ActualWidth > 0 && AppDialogs.IsShown(t)))
                    lines.Add($"FAIL\tthe room beside a text is on the wrong side: \"{text.Text}\" {text.Name}".ReplaceLineEndings(" "));
                // The hint of an empty box reads in its own language, also where what is typed reads left to right (a path)
                foreach (var hint in Self(place).OfType<TextBox>().Where(b => string.IsNullOrEmpty(b.Text) && b.FlowDirection == FlowDirection.LeftToRight && b.TextAlignment != TextAlignment.Right && b.PlaceholderText.Any(c => c is >= '\u0600' and <= '\u06FF') && AppDialogs.IsShown(b)))
                    lines.Add($"FAIL\tan Arabic hint is at the left of its box: \"{hint.PlaceholderText}\" {hint.Name}".ReplaceLineEndings(" "));
                foreach (var past in Self(place).OfType<ScrollViewer>().Where(s => AppDialogs.IsShown(s) && (s.HorizontalOffset > s.ScrollableWidth + 1 || s.VerticalOffset > s.ScrollableHeight + 1)))
                    lines.Add(FormattableString.Invariant($"FAIL\tscrolled past its end: \"{Self(past).OfType<TextBlock>().FirstOrDefault()?.Text}\", at {past.HorizontalOffset:F0},{past.VerticalOffset:F0} of {past.ScrollableWidth:F0},{past.ScrollableHeight:F0}").ReplaceLineEndings(" "));
            }
            foreach (var area in areas)
            {
                foreach (var atEnd in new[] { false, true })
                {
                    area.ChangeView(atEnd ? area.ScrollableWidth : 0, atEnd ? area.ScrollableHeight : 0, null, true);
                    await Task.Delay(300);
                    area.UpdateLayout();
                    Bars(area, atEnd ? "end" : "top", lines);
                }
                if (!end) area.ChangeView(0, 0, null, true);
            }
            await Task.Delay(300);
            // A page's picture ends at the window; what is further down is in a second one, as long as the page
            if (dialog is null && areas.Where(a => !areas.Any(outer => Within(a, outer))).OrderByDescending(a => a.ActualWidth * a.ActualHeight).FirstOrDefault() is { Content: UIElement whole }
                && Self(root).OfType<Grid>().First(g => g.Name == "Root").Background is SolidColorBrush ground) await ScreenshotRunner.SaveAsync(whole, ground.Color, Path.ChangeExtension(path, null) + "-whole.png");
            foreach (var area in areas) Show(area, end);
            await Task.Delay(700);
        }
        catch (Exception ex)
        {
            lines.Add("FAIL\t" + ex.ToString().ReplaceLineEndings(" "));
        }
        await File.WriteAllLinesAsync(path, lines);
    }

    private static bool Scrolls(ScrollViewer area) =>
        (area.ScrollableHeight > 0.5 && area.VerticalScrollBarVisibility is not ScrollBarVisibility.Disabled and not ScrollBarVisibility.Hidden)
        || (area.ScrollableWidth > 0.5 && area.HorizontalScrollBarVisibility is not ScrollBarVisibility.Disabled and not ScrollBarVisibility.Hidden);

    /// <summary>A text box scrolls its own text.</summary>
    private static bool InsideBox(DependencyObject element)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is TextBox) return true;
        return false;
    }

    private static void Middle(FrameworkElement dialog, List<ScrollViewer> areas, List<string> lines)
    {
        foreach (var inner in areas)
            for (var up = VisualTreeHelper.GetParent(inner); up is not null; up = VisualTreeHelper.GetParent(up))
                if (up is ScrollViewer outer && areas.Contains(outer)) lines.Add("FAIL\ttwo scrolling areas inside each other");
        // The dialog's own area holds the title too: its first inner one is ours, whether it has something to scroll or not
        var content = Self(dialog).OfType<ContentPresenter>().FirstOrDefault(c => c.Name == "Content");
        var ours = content is null ? null : Self(content).OfType<ScrollViewer>().FirstOrDefault(s => !InsideBox(s));
        if (content is null || ours is null) { lines.Add("FAIL\tthe content cannot scroll"); return; }
        var (box, at) = (Bounds(dialog), Bounds(content));
        lines.Add(FormattableString.Invariant($"middle\t{at.Left - box.Left:F1}\t{box.Right - at.Right:F1}"));
        if (Math.Abs(at.Left - box.Left - (box.Right - at.Right)) > 1) lines.Add("FAIL\tthe content is not in the middle");
        // What scrolls lies where the content's place is, unless it is a card in it (the log history)
        if (ours.Content is FrameworkElement { ActualWidth: > 0 } inside && VisualTreeHelper.GetParent(ours) == content && Bounds(inside) is var form && (Math.Abs(form.Left - at.Left) > 1 || Math.Abs(form.Right - at.Right) > 1))
            lines.Add(FormattableString.Invariant($"FAIL\tthe form is moved: {form.Left - at.Left:F1} and {at.Right - form.Right:F1}"));
    }

    /// <summary>
    /// The texts wider than their place. Uno gives an element that needs more than its slot all it needs, and clips it to the
    /// slot: the text itself, or something it lies in, is then wider than its slot.
    /// </summary>
    private static IEnumerable<(string Cut, bool Kept)> CutTexts(DependencyObject? place)
    {
        foreach (var text in Self(place).OfType<TextBlock>())
        {
            // An icon is a letter of its own font. What is typed in a box scrolls there; the hint of an empty box does not
            if (string.IsNullOrWhiteSpace(text.Text) || text.Text[0] is >= '\uE000' and <= '\uF8FF' || text.ActualWidth <= 0 || text.Opacity == 0 || !AppDialogs.IsShown(text) || (InsideBox(text) && text.Name != "PlaceholderTextContentPresenter")) continue;
            for (DependencyObject? up = text; up is FrameworkElement element; up = VisualTreeHelper.GetParent(up))
            {
                // What scrolls sideways may be as wide as it likes
                if (element is ScrollViewer { HorizontalScrollBarVisibility: not ScrollBarVisibility.Disabled } area && area.ScrollableWidth > 0) break;
                // Not ActualWidth: a TextBlock's is what it was given, not what it needs
                var needs = element.RenderSize.Width;
                var slot = LayoutInformation.GetLayoutSlot(element).Width;
                var has = Math.Min(slot - element.Margin.Left - element.Margin.Right, element.MaxWidth);
                if (slot > 0 && needs > has + 1)
                {
                    var at = Bounds(text);
                    yield return (FormattableString.Invariant($"a text is cut: \"{text.Text}\", {element.GetType().Name} {element.Name} needs {needs:F0} and has {has:F0}, at {at.X:F0},{at.Y:F0}").ReplaceLineEndings(" "), Parked(text));
                    break;
                }
                if (up == place) break;
            }
        }
    }

    /// <summary>
    /// Texts and controls that lie over each other. What scrolls is compared with what scrolls along: the rest of the page may
    /// be behind the header.
    /// </summary>
    private static IEnumerable<string> Overlaps(DependencyObject? place)
    {
        // Two boxes may touch: a text's box has room above and below its letters
        const double touch = 3;
        var shown = Self(place).OfType<FrameworkElement>()
            .Where(e => e is TextBlock { Opacity: > 0 } text && !string.IsNullOrWhiteSpace(text.Text) || e is ButtonBase or ComboBox or TextBox or ToggleSwitch or Slider or NumberBox)
            .Where(e => e.ActualWidth > 0 && e.ActualHeight > 0 && AppDialogs.IsShown(e) && !InsideBar(e) && !PartOfOne(e) && !Parked(e))
            .Select(e => (Part: e, Area: Owner(e), At: Without(e))).ToList();
        for (var i = 0; i < shown.Count; i++)
            for (var j = i + 1; j < shown.Count; j++)
            {
                var (one, other) = (shown[i], shown[j]);
                if (one.Area != other.Area) continue;
                var both = one.At;
                both.Intersect(other.At);
                if (both.IsEmpty || both.Width <= touch || both.Height <= touch || Within(one.Part, other.Part) || Within(other.Part, one.Part)) continue;
                yield return $"over each other: {Named(one.Part)} and {Named(other.Part)}, {both.Width:F0}x{both.Height:F0}".ReplaceLineEndings(" ");
            }

        static string Named(FrameworkElement part) => part is TextBlock text ? $"\"{text.Text}\"" : $"{part.GetType().Name} {part.Name} \"{Self(part).OfType<TextBlock>().FirstOrDefault(t => t.Text.Length > 0)?.Text}\"";
    }

    /// <summary>
    /// In a row its list keeps for later: no longer one of the list's rows, and laid some 10,000 pixels outside the window, where
    /// several of them share one corner. Any row nearer than thousands of pixels counts, in the window or not.
    /// </summary>
    private static bool Parked(FrameworkElement element)
    {
        DependencyObject row = element;
        for (var up = VisualTreeHelper.GetParent(row); up is not null; row = up, up = VisualTreeHelper.GetParent(up))
        {
            if (up is not ItemsRepeater list || row is not FrameworkElement kept || list.GetElementIndex(kept) >= 0) continue;
            var at = Bounds(kept);
            if (IsParkedAt(at, element.XamlRoot!.Size)) return true;
        }
        return false;
    }

    /// <summary>Seen at -9910 and -9551: a row that was only scrolled out, or laid a little wrong, is never this far.</summary>
    internal static bool IsParkedAt(Rect row, Size window)
    {
        const double far = 5000;
        return row.Right < -far || row.Bottom < -far || row.Left > window.Width + far || row.Top > window.Height + far;
    }

    /// <summary>"On" and "Off" of a switch, the arrows in a number's box: made to share one place, and counted as the one control.</summary>
    private static bool PartOfOne(DependencyObject element)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is ToggleSwitch or NumberBox) return true;
        return false;
    }

    /// <summary>Where it lies without its margin, which Uno counts in a text's height.</summary>
    private static Rect Without(FrameworkElement element)
    {
        var at = Bounds(element);
        var own = LayoutInformation.GetLayoutSlot(element).Height - element.Margin.Top - element.Margin.Bottom;
        if (element is TextBlock && own > 0 && own < at.Height) at.Height = own;
        return at;
    }

    private static bool Within(DependencyObject element, DependencyObject outer)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up == outer) return true;
        return false;
    }

    private static void Bars(ScrollViewer area, string place, List<string> lines)
    {
        foreach (var bar in Self(area).OfType<ScrollBar>().Where(b => b.Visibility == Visibility.Visible && b.ActualWidth > 0 && b.ActualHeight > 0 && Owner(b) == area))
        {
            var upright = bar.Orientation == Orientation.Vertical;
            if (upright ? area.ScrollableHeight <= 0.5 : area.ScrollableWidth <= 0.5) continue;
            var taken = Bounds(bar);
            if (upright && Loc.IsArabic != taken.Left < Bounds(area).Left + area.ActualWidth / 2) lines.Add("FAIL\tthe bar is on the wrong side");
            var view = Bounds(area);
            var under = new List<string>();
            foreach (var part in Self(area.Content as DependencyObject).OfType<FrameworkElement>().Where(Counts))
            {
                if (!AppDialogs.IsShown(part)) continue;
                var there = Bounds(part);
                if (part is Control) there = new Rect(there.X - Outline, there.Y - Outline, there.Width + 2 * Outline, there.Height + 2 * Outline);
                there.Intersect(view);
                if (there.IsEmpty) continue;
                there.Intersect(taken);
                if (!there.IsEmpty && there.Width > 0.5 && there.Height > 0.5) under.Add($"{part.GetType().Name} {part.Name} {(part as TextBlock)?.Text}".ReplaceLineEndings(" "));
            }
            lines.Add(FormattableString.Invariant($"bar\t{place}\t{bar.Orientation}\t{taken.X:F0},{taken.Y:F0} {taken.Width:F0}x{taken.Height:F0}"));
            if (under.Count > 0) lines.Add($"FAIL\tunder the bar at the {place}: {string.Join("; ", under.Distinct().Take(8))}");
        }
    }

    private static bool Counts(FrameworkElement part) => part is { ActualWidth: > 0, ActualHeight: > 0 } && part switch
    {
        ScrollBar or ScrollViewer or ItemsControl => false,
        TextBlock or Image or IconElement => true,
        Border border => border.BorderThickness != default || border.Background is SolidColorBrush { Color.A: > 0 },
        ButtonBase => !InsideBar(part),
        ContentControl => part is SelectorItem or ComboBox,
        Control => part is TextBox or ProgressBar or ProgressRing or ToggleSwitch,
        _ => false,
    } && !InsideBar(part) && !InsideBox(part);

    private static bool InsideBar(DependencyObject element)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollBar) return true;
        return false;
    }

    private static ScrollViewer? Owner(DependencyObject element)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollViewer owner) return owner;
        return null;
    }

    /// <summary>The bar as the pointer shows it: thin when it is near, wide when it is over the bar.</summary>
    private static void Show(ScrollViewer area, bool wide)
    {
        foreach (var bar in Self(area).OfType<ScrollBar>().Where(b => Owner(b) == area))
        {
            bar.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
            VisualStateManager.GoToState(bar, "MouseIndicator", false);
            if (wide) VisualStateManager.GoToState(bar, "Expanded", false);
        }
    }

    /// <summary>
    /// Where it is on the screen. Uno doesn't mirror a right-to-left text itself: it measures from the left of the text's line, and draws
    /// at the right of it.
    /// </summary>
    private static Rect Bounds(FrameworkElement element)
    {
        var x = 0d;
        if (element is TextBlock { FlowDirection: FlowDirection.RightToLeft, HorizontalAlignment: HorizontalAlignment.Stretch, TextAlignment: TextAlignment.Left or TextAlignment.DetectFromContent } text)
        {
            var line = LayoutInformation.GetLayoutSlot(text).Width - text.Margin.Left - text.Margin.Right;
            if (line > text.ActualWidth && text.MaxWidth >= line) x = line - text.ActualWidth;
        }
        return element.TransformToVisual(null).TransformBounds(new Rect(x, 0, element.ActualWidth, element.ActualHeight));
    }

    private static IEnumerable<DependencyObject> Self(DependencyObject? element)
    {
        if (element is null) yield break;
        yield return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            foreach (var below in Self(VisualTreeHelper.GetChild(element, i))) yield return below;
    }
}
#endif
