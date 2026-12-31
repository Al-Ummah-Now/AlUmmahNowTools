using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// One visit to a page whose choices are kept (<see cref="KeptPages"/>): the page opens where it was left, and once it is gone it
/// lets go of what stands behind it, which the next visit's page shows.
/// </summary>
internal static class PageVisit
{
    /// <summary>The page of each kind that was shown last: the one before may go only after the next has come.</summary>
    private static readonly Dictionary<Type, Page> Shown = new();

    /// <param name="update">Binds the page again, when the same one is shown once more</param>
    /// <param name="stop">Ends its bindings</param>
    /// <param name="left">The page went, and no other of its kind is shown</param>
    /// <param name="stays">False when the page goes somewhere else by itself</param>
    public static void Follow(Page page, ScrollViewer? area, Action update, Action stop, Action? left = null, Func<bool>? stays = null)
    {
        var kept = ImportWorkspace.Current.Pages;
        var type = page.GetType();
        var (ready, went) = (false, false);
        page.Loaded += async (_, _) =>
        {
            if (went) update();
            went = false;
            Shown[type] = page;
            if (area is not null && stays?.Invoke() != false) await GoToAsync(page, area, kept.PlaceOf(type));
            ready = page.IsLoaded;
        };
        page.Unloaded += (_, _) =>
        {
            (ready, went) = (false, true);
            stop();
            LetGo(page);
            if (!ReferenceEquals(Shown.GetValueOrDefault(type), page)) return;
            Shown.Remove(type);
            left?.Invoke();
        };
        if (area is not null) area.ViewChanged += (_, _) =>
        {
            if (ready && page.IsLoaded) kept.SetPlace(type, area.VerticalOffset);
        };
    }

    /// <summary>Lists guess the height of the rows they have not made yet, so it takes a few goes to be there.</summary>
    private static async Task GoToAsync(Page page, ScrollViewer area, double place)
    {
        for (var (go, still) = (0, 0); place > 0 && go < 12 && still < 2 && page.IsLoaded; go++)
        {
            area.UpdateLayout();
            var there = Math.Abs(Math.Min(place, area.ScrollableHeight) - area.VerticalOffset) < 1;
            still = there ? still + 1 : 0;
            if (!there) area.ChangeView(null, place, null, true);
            await Task.Delay(40);
        }
    }

    /// <summary>A list follows its rows until it is given others, and would keep the whole page with it.</summary>
    private static void LetGo(DependencyObject element)
    {
        switch (element)
        {
            // Its choice is bound both ways: without its items it would be cleared
            case ComboBox or AutoSuggestBox: return;
            case ItemsRepeater repeater: repeater.ItemsSource = null; return;
            case ItemsControl { ItemsSource: not null } list: list.ItemsSource = null; return;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) LetGo(VisualTreeHelper.GetChild(element, i));
    }
}
