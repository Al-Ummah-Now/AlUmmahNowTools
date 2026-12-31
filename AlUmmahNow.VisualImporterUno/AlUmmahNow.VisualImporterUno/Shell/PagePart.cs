using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Brings the part of a page that a link names to the top, moves the keyboard there and outlines it for a moment.</summary>
internal static class PagePart
{
    /// <summary>How long the outline stays.</summary>
    private static readonly TimeSpan Marked = TimeSpan.FromSeconds(3);

    /// <param name="top">What goes to the top; the keyboard goes there too</param>
    public static void Show(FrameworkElement page, string part)
    {
        if (page.IsLoaded) Soon();
        else page.Loaded += OnLoaded;

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            page.Loaded -= OnLoaded;
            Soon();
        }

        // After the page has filled itself in: what is above the part has its height then
        void Soon() => page.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (page.FindName(part) is FrameworkElement { Visibility: Visibility.Visible } found) Show(found);
        });
    }

    public static void Show(FrameworkElement part)
    {
        if (Scroller(part) is not { } area) return;
        ToTop(area, part);
        // The keyboard's place, without its ring: a click brought it here
        QuietFocus.On(FocusManager.FindFirstFocusableElement(part) as Control);
        // Focus and late text may have moved it
        part.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ToTop(area, part));
        if (part is Border card) Mark(card);
        // The window of a picture gets its size after the page is shown
        if (ShellState.Current.Demo is not null) area.SizeChanged += (_, _) => part.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ToTop(area, part));
    }

    private static void ToTop(ScrollViewer area, FrameworkElement part)
    {
        if (area.Content is not UIElement content || !part.IsLoaded) return;
        area.UpdateLayout();
        var top = part.TransformToVisual(content).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        area.ChangeView(null, Math.Max(0, top - 8), null, true);
    }

    /// <summary>The last card of a page cannot go to the top, so the outline says which one was meant.</summary>
    private static void Mark(Border card)
    {
        if (card.Tag as string == "marked") return;
        var (brush, tag) = (card.BorderBrush, card.Tag);
        (card.BorderBrush, card.Tag) = ((Brush)Application.Current.Resources["FanousLinkBrush"], "marked");
        var timer = card.DispatcherQueue.CreateTimer();
        (timer.Interval, timer.IsRepeating) = (Marked, false);
        timer.Tick += (_, _) => (card.BorderBrush, card.Tag) = (brush, tag);
        timer.Start();
    }

    private static ScrollViewer? Scroller(DependencyObject element)
    {
        for (var up = VisualTreeHelper.GetParent(element); up is not null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollViewer area) return area;
        return null;
    }
}
