using System.Collections;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The check of the boxes that suggest while one types (scripts/suggest-check.mjs), demo only: <c>TOOLS_DEMO_SUGGEST_LOG=file</c>
/// moves to the page's first such box and writes down whenever its list opens, closes or changes. The script types with the
/// system's keyboard and reads the file. With the New channel dialog open (<c>TOOLS_DEMO_IMPORT_DIALOG=channel</c>) it is the dialog's.
/// </summary>
internal static class DemoSuggest
{
    private static string? LogPath => Environment.GetEnvironmentVariable("TOOLS_DEMO") == "1"
        ? Environment.GetEnvironmentVariable("TOOLS_DEMO_SUGGEST_LOG")
        : null;

    internal static bool OwnsFocus => LogPath is { Length: > 0 };

    public static void Start(DependencyObject root, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        if (LogPath is not { Length: > 0 } path) return;
        var focusRequest = path + ".focus";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var focused = false;
        var last = "";
        var inDialog = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "channel";
        var timer = dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(30);
        timer.Tick += (_, _) =>
        {
            if (clock.ElapsedMilliseconds < 4000) return;
            var dialog = inDialog ? OpenDialog(root) : null;
            if (inDialog && dialog is null)
            {
                if (focused && last != "closed") File.AppendAllText(path, $"{clock.ElapsedMilliseconds}\topen=0\titems=0\tfocus=\ttext=\tfirst=\trow=\tunder=\tchosen=\tdialog=0\tsaid=\n");
                if (focused) last = "closed";
                return;
            }
            if (Find<AutoSuggestBox>(dialog ?? root) is not { ActualWidth: > 0 } box)
            {
                if (inDialog) return;
                // Watched folders' box is in the form its first button opens; the Approvals filters are folded
                if (root is Frame { Content: Views.WatchManagementPage { ViewModel: { IsCreateDialogOpen: false } watch } }) watch.OpenCreateWatchDialogCommand.Execute(null);
                if (Find<Expander>(root) is { IsExpanded: false } folded) folded.IsExpanded = true;
                return;
            }
            var focusRequested = File.Exists(focusRequest);
            // What the page gets from the scanner while the box is in use
            if (File.Exists(path + ".refresh"))
            {
                File.Delete(path + ".refresh");
                if (root is Frame { Content: Views.WatchManagementPage watched }) watched.ViewModel.RefreshWatchesCommand.Execute(null);
                if (root is Frame { Content: Views.ApprovalWorkflowPage waiting }) waiting.ViewModel.RefreshApprovalsCommand.Execute(null);
            }
            // Typed and Create pressed in one go, before the box has told of its text: no keyboard is reliably that quick
            if (dialog is not null && File.Exists(path + ".create"))
            {
                var name = File.ReadAllText(path + ".create");
                File.Delete(path + ".create");
                TypeAndCreate(dialog, box, name);
            }
            if (!focused || focusRequested)
            {
                if (Find<TextBox>(box) is not { } text) return;
                text.Focus(FocusState.Keyboard);
                focused = ReferenceEquals(FocusManager.GetFocusedElement(box.XamlRoot!), text);
                if (focused && !focusRequested) text.SelectAll();
            }
            var items = (box.ItemsSource as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
            var state = $"open={(box.IsSuggestionListOpen ? 1 : 0)}\titems={items.Count}\tfocus={FocusManager.GetFocusedElement(box.XamlRoot!)?.GetType().Name}\ttext={box.Text}\tfirst={items.FirstOrDefault()}\trow={Row(box)}\tunder={Under(box)}\tchosen={(dialog is null ? Chosen(root) : Find<ChannelOwnerField>(dialog)?.Picker.Chosen?.Id)}\tdialog={(dialog is null ? 0 : 1)}\tsaid={(dialog is null ? null : Find<ChannelOwnerField>(dialog)?.Picker.Error)}\tfiles={Files(root)}";
            if (state != last)
            {
                File.AppendAllText(path, $"{clock.ElapsedMilliseconds}\t{state.ReplaceLineEndings(" ")}\n");
                last = state;
            }
            if (focusRequested && focused) File.Delete(focusRequest);
        };
        timer.Start();
    }

    private static void TypeAndCreate(ContentDialog dialog, AutoSuggestBox box, string name)
    {
        if (Find<TextBox>(box) is not { } text || Find<Button>(dialog, b => b.Name == "PrimaryButton") is not { } create) return;
        text.Text = name;
        (new ButtonAutomationPeer(create).GetPattern(PatternInterface.Invoke) as IInvokeProvider)?.Invoke();
    }

    private static ContentDialog? OpenDialog(DependencyObject root)
    {
        if ((root as FrameworkElement)?.XamlRoot is not { } window) return null;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(window))
            if (popup.Child is { } child && (child as ContentDialog ?? Find<ContentDialog>(child)) is { } dialog) return dialog;
        return null;
    }

    /// <summary>The middle of the open list's first row, in the window's own pixels: where the script clicks.</summary>
    private static string Row(AutoSuggestBox box)
    {
        if (!box.IsSuggestionListOpen || Find<Microsoft.UI.Xaml.Controls.Primitives.Popup>(box)?.Child is not { } list || Find<ListViewItem>(list) is not { ActualHeight: > 0 } row) return "";
        var scale = box.XamlRoot!.RasterizationScale;
        var at = row.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(row.ActualWidth / 2, row.ActualHeight / 2));
        return FormattableString.Invariant($"{at.X * scale:0},{at.Y * scale:0}");
    }

    /// <summary>What Approvals has and what it lists of it: "" until it has loaded.</summary>
    private static string? Files(DependencyObject root) =>
        (root as Frame)?.Content is Views.ApprovalWorkflowPage { ViewModel: { IsLoaded: true } waiting } ? $"{waiting.PendingApprovals.Count}/{waiting.FilteredApprovals.Count}" : null;

    private static string? Chosen(DependencyObject root) => (root as Frame)?.Content switch
    {
        Views.ImportView import => import.ViewModel.SelectedChannel?.Id,
        Views.SocialSourcesPage social => social.ViewModel.SelectedChannel?.Id,
        _ => null,
    };

    /// <summary>How far the open list's left edge is from the box's.</summary>
    private static string Under(AutoSuggestBox box)
    {
        if (!box.IsSuggestionListOpen || Find<Microsoft.UI.Xaml.Controls.Primitives.Popup>(box)?.Child is not FrameworkElement { ActualWidth: > 0 } list) return "";
        double Left(FrameworkElement e) => e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight)).Left;
        return FormattableString.Invariant($"{Left(list) - Left(box):0}");
    }

    private static T? Find<T>(DependencyObject parent, Func<T, bool>? which = null) where T : class
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && which?.Invoke(match) != false) return match;
            if (Find(child, which) is { } deeper) return deeper;
        }
        return null;
    }
}
