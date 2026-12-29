using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>The Import page (wiki TOOLS-ADMIN TA-11): channel, folder, review, and the work queue.</summary>
public sealed partial class ImportView : Page
{
    private const double NarrowWidth = 640;

    public BulkImportViewModel ViewModel { get; }

    public ImportView()
    {
        ViewModel = App.GetService<BulkImportViewModel>();
        InitializeComponent();
        // A radio button takes every arrow key for itself, also when it goes nowhere with it
        QueueFilters.AddHandler(KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler(QueueFilters_KeyDown), true);
        DataContext = ViewModel;
        if (ViewModel.SelectedChannel is { } channel) ChannelBox.Text = channel.LocalizedName;
        SuggestionsUnderBox.Attach(ChannelBox);
        SuggestionBoxes.Attach(ChannelBox, ViewModel.ChannelSearch, channel => ViewModel.SelectedChannel = channel);
        AutomationProperties.SetName(RemoveSelectedButton, Loc.Get("Import_RemoveSelectedName"));
        Loaded += (_, _) =>
        {
            var fixture = ImportWorkspace.Current.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FIXTURE") is { Length: > 0 };
            var clock = fixture ? System.Diagnostics.Stopwatch.StartNew() : null;
            ViewModel.Attach();
            ViewModel.PropertyChanged += ViewModelChanged;
            ViewModel.Added += VideosAdded;
            UpdateBars();
            ShowQueueFilter();
            ShowWhatWasAskedFor();
            if (clock is not null)
            {
                Console.WriteLine($"import UI attach: {clock.Elapsed.TotalMilliseconds:F0} ms");
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    UpdateLayout();
                    using var process = System.Diagnostics.Process.GetCurrentProcess();
                    Console.WriteLine($"import UI first layout: {clock.Elapsed.TotalMilliseconds:F0} ms, RSS {process.WorkingSet64 / 1048576d:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576d:F1} MiB, queue={ViewModel.QueueRows.Count}, review={ViewModel.ReviewRows.Count}");
                });
            }
            SetChannelValueDirection();
            KeepLastWords(PageContent);
            OpenDemoDialog();
        };
        Unloaded += (_, _) =>
        {
            _saySelected?.Stop();
            ViewModel.PropertyChanged -= ViewModelChanged;
            ViewModel.Added -= VideosAdded;
            ViewModel.Detach();
        };
    }

    // ------------------------------------------------------------ The bars under the page

    /// <summary>Both bars are too much for a window this low: it shows the one for what is on screen. A wide one has room for both sooner, as their buttons take fewer lines.</summary>
    private const double LowPage = 600;
    private const double LowWidePage = 440;
    private const double WidePage = 900;

    private DispatcherTimer? _saySelected;

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.HasReview) or nameof(ViewModel.HasQueue) or nameof(ViewModel.HasChannel)) UpdateBars();
        else if (e.PropertyName == nameof(ViewModel.QueueFilter)) ShowQueueFilter();
        else if (e.PropertyName == nameof(ViewModel.HasNeedsYou)) ShowNeedsYouLink();
        else if (e.PropertyName is nameof(ViewModel.CanPauseAll) or nameof(ViewModel.CanResumeAll) or nameof(ViewModel.CanRecheckAll) or nameof(ViewModel.HasFinished)
            or nameof(ViewModel.NewPaused) or nameof(ViewModel.RetryAllFailedText) or nameof(ViewModel.ResendThumbnailsText) or nameof(ViewModel.HasQueueSelection) or nameof(ViewModel.NothingShown) or nameof(ViewModel.NeedsYouButtonText)) FitQueueBarSoon();
        else if (e.PropertyName == nameof(ViewModel.ReviewSelectedText)) SaySelected();
    }

    /// <summary>Screen readers hear how many are selected once the ticking pauses, not once per tick.</summary>
    private void SaySelected()
    {
        if (_saySelected is null)
        {
            _saySelected = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _saySelected.Tick += (_, _) =>
            {
                _saySelected.Stop();
                if (ViewModel.HasReview)
                    Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(ReviewSelected)?
                        .RaiseAutomationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationEvents.LiveRegionChanged);
            };
        }
        _saySelected.Stop();
        _saySelected.Start();
    }

    private void PageScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateBars();

    private void PageContent_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateBars();

    /// <summary>
    /// The bar of the videos found stays as long as there are any. The queue's joins it once the queue is on screen, or is
    /// alone when nothing is left to choose. Where the queue starts is measured against the whole page, bars included, so a
    /// bar that appears never moves the line that made it appear.
    /// </summary>
    private void UpdateBars()
    {
        var (review, queue) = (ViewModel.HasReview, ViewModel.HasQueue);
        var atQueue = queue && QueueCard.ActualHeight > 0
            && QueueCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - PageScroll.VerticalOffset < PageRoot.ActualHeight - 160;
        var bar = queue && (atQueue || !review);
        if (bar && QueueBar.Visibility == Visibility.Collapsed) FitQueueBarSoon();
        QueueBar.Visibility = Shown(bar);
        ReviewBar.Visibility = Shown(review && !(atQueue && PageRoot.ActualHeight < (PageRoot.ActualWidth < WidePage ? LowPage : LowWidePage)));
        // Without a channel that comes first, and the two links take a line more in a narrow window
        GoToQueueLink.Visibility = Shown(queue && !atQueue && ViewModel.HasChannel);
        ShowNeedsYouLink();
    }

    /// <summary>The queue's bar has it too, once that is there.</summary>
    private void ShowNeedsYouLink() => NeedsYouLink.Visibility = Shown(ViewModel.HasNeedsYou && QueueBar.Visibility == Visibility.Collapsed);

    /// <summary>Only what stopped, from its first row; pressed again, the whole queue.</summary>
    private async void NeedsYou_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.QueueFilter = ViewModel.OnlyNeedsYou && ReferenceEquals(sender, NeedsYouButton) ? QueueGroup.All : QueueGroup.NeedsYou;
        await GoToQueueAsync();
        if (ReferenceEquals(sender, NeedsYouLink)) AppDialogs.KeepFocus(() => QueueFocus);
    }

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The queue's buttons that go in the More menu when the bar is too narrow, in their order.</summary>
    private (Button Button, bool Offered, string Label, Action Do)[] QueueExtras() =>
    [
        (ResendThumbnailsButton, ViewModel.HasThumbnailsToResend, ViewModel.ResendThumbnailsText, () => ViewModel.ResendThumbnailsCommand.Execute(null)),
        (PauseNewButton, !ViewModel.NewPaused, ViewModel.NewUploadsText, () => ViewModel.ToggleNewUploadsCommand.Execute(null)),
        (RecheckAllButton, ViewModel.CanRecheckAll, Loc.Get("Import_RecheckAll/Text"), () => ViewModel.RecheckAllCommand.Execute(null)),
        (ClearFinishedButton, ViewModel.HasFinished, Loc.Get("Import_ClearFinished/Text"), () => ViewModel.ClearFinishedCommand.Execute(null)),
        (SelectQueueButton, !ViewModel.NothingShown, Loc.Get("Import_SelectQueue/Text"), () => SelectQueue_Click(this, new RoutedEventArgs())),
    ];

    private bool _fitting;

    /// <summary>Once for all that changed together.</summary>
    private void FitQueueBarSoon()
    {
        if (_fitting) return;
        _fitting = DispatcherQueue.TryEnqueue(() =>
        {
            _fitting = false;
            FitQueueBar();
        });
    }

    private void QueueBarContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width) FitQueueBarSoon();
    }

    /// <summary>The buttons that fit stay in the bar; those that would add a row to it go in the More menu.</summary>
    private void FitQueueBar()
    {
        var width = QueueBarContent.ActualWidth - QueueBarContent.Padding.Left - QueueBarContent.Padding.Right;
        if (width <= 0 || ViewModel.HasQueueSelection) return;
        var extras = QueueExtras().Where(extra => extra.Offered).ToArray();
        foreach (var extra in QueueExtras()) extra.Button.Visibility = Shown(extra.Offered);
        QueueMoreButton.Visibility = Visibility.Visible;
        var always = new[] { NeedsYouButton, RetryAllFailedButton, PauseAllButton, ResumeAllButton, ResumeNewButton }.Where(button => button.Visibility == Visibility.Visible);
        var stay = BarFit.Shown([.. always.Select(Wide)], [.. extras.Select(extra => Wide(extra.Button))], Wide(QueueMoreButton), width, QueueButtons.Spacing);
        foreach (var extra in extras.Skip(stay)) extra.Button.Visibility = Visibility.Collapsed;
        QueueMoreButton.Visibility = Shown(stay < extras.Length);

        static double Wide(FrameworkElement button)
        {
            button.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return button.DesiredSize.Width;
        }
    }

    /// <summary>
    /// A button goes while the keyboard is on it: once pressed, into the menu, or with its whole bar. The keyboard stays in the
    /// bars, on the same button when that was only off while it worked.
    /// </summary>
    private void Bar_LostFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control left && !Usable(left)) AppDialogs.KeepFocus(() => Usable(left) ? left : BarFocus);

        static bool Usable(Control button) => button.IsEnabled && AppDialogs.IsShown(button);
    }

    private Control? BarFocus => QueueBar.Visibility == Visibility.Visible ? QueueFocus
        : ReviewBar.Visibility == Visibility.Collapsed ? null
        : AddButton.IsEnabled ? AddButton
        : GoToQueueLink.Visibility == Visibility.Visible ? GoToQueueLink : null;

    /// <summary>What the page opens on, for the page that sends here: files of a channel folder (empty: added by hand) of one group.</summary>
    internal static (string Pair, QueueGroup Group)? OpenOn { get; set; }

    private void ShowWhatWasAskedFor()
    {
        if (OpenOn is not { } asked) return;
        OpenOn = null;
        ViewModel.ShowFrom(asked.Pair);
        ViewModel.QueueFilter = asked.Group;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => QueueCard.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false }));
    }

    private void SourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Null while its list is filled again
        if (SourceBox.SelectedItem is QueueSource source) ViewModel.QueueSource = source;
    }

    private RadioButton ChosenFilter => ViewModel.QueueFilter switch
    {
        QueueGroup.NeedsYou => FilterNeedsYou,
        QueueGroup.InProgress => FilterInProgress,
        QueueGroup.Finished => FilterFinished,
        _ => FilterAll,
    };

    private void ShowQueueFilter()
    {
        ChosenFilter.IsChecked = true;
        // One stop for Tab: the chosen one
        foreach (var filter in new[] { FilterAll, FilterNeedsYou, FilterInProgress, FilterFinished }) filter.IsTabStop = filter == ChosenFilter;
    }

    /// <summary>The arrow keys choose, as in any group of radio buttons; Uno moves the focus at most.</summary>
    private void QueueFilters_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (ViewModel.QueueFilter.Arrow(e.Key, QueueFilters.FlowDirection == FlowDirection.RightToLeft) is not { } next) return;
        e.Handled = true;
        ViewModel.QueueFilter = next;
        ChosenFilter.Focus(FocusState.Keyboard);
    }

    private void QueueFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (Enum.TryParse<QueueGroup>((sender as FrameworkElement)?.Tag as string, out var group)) ViewModel.QueueFilter = group;
    }

    /// <summary>The row may have left the filter with what was pressed on it, and its button with it.</summary>
    private void KeepRowFocus()
    {
        if (ViewModel.QueueFilter != QueueGroup.All) AppDialogs.KeepFocus(() => QueueFocus);
    }

    /// <summary>Where a keyboard goes on in the queue's bar, or at its filter when that shows no file.</summary>
    private Control QueueFocus => ViewModel.HasQueueSelection ? ClearQueueSelectionButton
        : ViewModel.NothingShown ? ChosenFilter
        : SelectQueueButton.Visibility == Visibility.Visible ? SelectQueueButton : QueueMoreButton;

    private void QueueMoreMenu_Opening(object? sender, object e)
    {
        QueueMoreMenu.Items.Clear();
        foreach (var extra in QueueExtras())
        {
            if (!extra.Offered || extra.Button.Visibility == Visibility.Visible) continue;
            // The menu opens in its own popup, outside what the page's font reaches
            var item = new MenuFlyoutItem { Text = Loc.PopupLine(extra.Label), FontFamily = FontFamily };
            AutomationProperties.SetName(item, extra.Label);
            if (ReferenceEquals(extra.Button, PauseNewButton)) AutomationProperties.SetHelpText(item, ViewModel.NewUploadsTip);
            item.Click += (_, _) => extra.Do();
            QueueMoreMenu.Items.Add(item);
        }
    }

    /// <summary>
    /// The list above the queue guesses the height of the rows it has not made, and guesses again as they come into view, so
    /// the queue moves while the page scrolls to it: go on until it stays where the page went, half a second at most.
    /// </summary>
    private async Task GoToQueueAsync()
    {
        for (var (go, still) = (0, 0); go < 12 && still < 2 && IsLoaded; go++)
        {
            UpdateLayout();
            var top = Math.Max(0, QueueCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - 8);
            var there = Math.Abs(Math.Min(top, PageScroll.ScrollableHeight) - PageScroll.VerticalOffset) < 1;
            still = there ? still + 1 : 0;
            if (!there) PageScroll.ChangeView(null, top, null, true);
            await Task.Delay(40);
        }
        if (!IsLoaded) return;
        UpdateBars();
        AppDialogs.KeepFocus(() => QueueFocus);
    }

    private void GoToQueue_Click(object sender, RoutedEventArgs e) => _ = GoToQueueAsync();

    /// <summary>With every video added the page goes on to the queue; with some left it stays, and the bar has the way there.</summary>
    private void VideosAdded()
    {
        if (!ViewModel.HasReview) _ = GoToQueueAsync();
        else AppDialogs.KeepFocus(GoToQueueLink);
    }

    private void ChooseChannel_Click(object sender, RoutedEventArgs e)
    {
        PageScroll.ChangeView(null, 0, null, true);
        ChannelBox.Focus(FocusState.Keyboard);
    }

    /// <summary>
    /// The link is gone once pressed: the keyboard goes on from the start of its row, at once. Left to Uno it lands on the first
    /// video's tick, where one more Space takes that video out of the import.
    /// </summary>
    private void AcceptTitles_Click(object sender, RoutedEventArgs e)
    {
        if (AcceptTitlesLink.FocusState is not FocusState.Unfocused and var state) SelectAllLink.Focus(state);
    }

    private readonly SemaphoreSlim _thumbnailReads = new(2);

    private async void ReviewElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not FrameworkElement { DataContext: ReviewRow row } element
            || row.Video.ThumbnailPath is not { } path || FindChild<Image>(element) is not { } image) return;

        var load = new CancellationTokenSource();
        image.Tag = load;
        try
        {
            await _thumbnailReads.WaitAsync(load.Token);
            try
            {
                await using var file = await Task.Run(() => File.OpenRead(path), load.Token);
                if (file.Length > AttachStep.MaxThumbnailBytes || load.IsCancellationRequested) return;
                using var stream = file.AsRandomAccessStream();
                // Decode for the small preview, at the window's display density.
                var preview = new BitmapImage { DecodePixelWidth = (int)Math.Ceiling(image.Width * (XamlRoot?.RasterizationScale ?? 1)) };
                await preview.SetSourceAsync(stream);
                if (load.IsCancellationRequested) return;
                image.Source = preview;
                image.Visibility = Visibility.Visible;
            }
            finally
            {
                _thumbnailReads.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            // Removing or changing a local preview does not affect the import.
        }
        finally
        {
            if (ReferenceEquals(image.Tag, load)) image.Tag = null;
            load.Dispose();
        }
    }

    private void ReviewElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (FindChild<Image>(args.Element) is not { } image) return;
        if (image.Tag is CancellationTokenSource load) load.Cancel();
        image.Tag = null;
        image.Source = null;
        image.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Screenshots of the dialogs and the channel suggestions (<c>TOOLS_DEMO_IMPORT_DIALOG=log|log-history|remove|remove-all|channel|tags|tags-tip|tags-typing|tags-long|tags-review|tags-error|suggest|suggest-searching|suggest-none</c>)
    /// and of the queue (<c>TOOLS_DEMO_IMPORT_SCROLL=end</c>: the queue card at the top, so no line is cut under the
    /// header), demo only.
    /// </summary>
    private async void OpenDemoDialog()
    {
        if (!ImportWorkspace.Current.IsDemo) return;
        // Frames of the import form alone (TOOLS_DEMO_IMPORT_FRAME=form): the queue card is left out, so the frame ends at
        // the form card's edge in every language, never part way into the queue (AUDIT-2 2026-11-22)
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FRAME") == "form") QueueCard.Visibility = Visibility.Collapsed;
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") == "end")
        {
            // Room below the queue, so its card can sit at the top however short it is. A fixed amount, not the
            // viewport's height: the screenshot window grows after this, and a smaller room clamped the scroll back
            // (the page subtitle's divider showed above the card, AUDIT-2 2026-11-22)
            PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, Math.Max(PageScroll.ViewportHeight, 4000));
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var top = QueueCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                PageScroll.ChangeView(null, Math.Max(0, top - 8), null, true);
            });
        }
        // Frames of the queue's filter (TOOLS_DEMO_IMPORT_FILTER=NeedsYou|InProgress|Finished)
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FROM") == "folder") ViewModel.ShowFrom(DemoFolders.QueuePairs[0].Id);
        if (Enum.TryParse<QueueGroup>(Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FILTER"), out var shown)) ViewModel.QueueFilter = shown;
        if (DemoImport.BulkRetry)
        {
            if (DemoImport.State is "bulk-retry-selected" or "bulk-retry-running")
            {
                ViewModel.QueueRows[4].IsSelected = true;
                ViewModel.QueueRows[5].IsSelected = true;
                ViewModel.QueueRows[6].IsSelected = true;
            }
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                PageScroll.ChangeView(null, QueueCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y + 420, null, true));
            if (DemoImport.State == "bulk-retry-running") await ViewModel.RetrySelectedCommand.ExecuteAsync(null);
        }
        // Frames of the switch turned off (TOOLS_DEMO_ENCODE=off), with what it changed in the queue
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_ENCODE") == "off") ViewModel.ChooseEncode(false);
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") is "encode" or "speech" or "log" or "parallel" or "row5" or "review")
        {
            FrameworkElement part = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") switch
            {
                "parallel" => ParallelGrid,
                "row5" or "log" => QueueCard,
                "review" => ReviewCard,
                "speech" => SpeechCard,
                _ => EncodeCard,
            };
            // The fifth row, the one that is encoded, whatever the rows above it wrap to
            // (log: the first row, for its opened log)
            var down = part == QueueCard ? (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") == "log" ? 260 : 620) : part == ParallelGrid ? -120 : 0;
            PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                PageScroll.ChangeView(null, Math.Max(0, part.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - 8 + down), null, true));
        }
        var dialog = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") ?? (DemoImport.State == "remove-all" ? "remove-all" : null);
        // No caret in a frame unless it shows typing: focus rests on a button, without its keyboard ring
        if (!DemoSuggest.OwnsFocus && dialog?.StartsWith("suggest", StringComparison.Ordinal) != true) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => BrowseButton.Focus(FocusState.Programmatic));
        if (await PressForFrameAsync() || dialog is null) return;
        // A dialog needs the window's XamlRoot, which is ready a moment after the page loads
        await System.Threading.Tasks.Task.Delay(1000);
        // TOOLS_DEMO_IMPORT_ROW picks the row (the transcribed one is 10); the upload retry otherwise
        var row = ViewModel.QueueRows.Skip(int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_ROW"), out var at) ? at : 3).FirstOrDefault();
        var tag = new Border { Tag = row };
        switch (dialog)
        {
            case "log" when row is not null:
                ViewModel.Logs.Toggle(row);
                if (DemoImport.State != "tag-shortened") break;
                // The first file's open log, in view above the bars
                PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
                for (var i = 0; i < 4; i++)
                {
                    await Task.Delay(150);
                    PageScroll.ChangeView(null, QueueCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y + 132, null, true);
                }

                break;
            case "log-history" when row is not null:
                ViewModel.Logs.Toggle(row);
                await ShowLogHistoryAsync(row);
                break;
            case "remove" when row is not null: Remove_Click(tag, new RoutedEventArgs()); break;
            case "remove-all": await ConfirmQueueRemovalAsync(selectedOnly: false); break;
            case "channel": NewChannel_Click(this, new RoutedEventArgs()); break;
            // A file's tags: in the queue, in the list of videos found, a pasted list with a tag that is too long, and tags that could not be read
            case "tags" or "tags-tip" or "tags-typing" or "tags-long" or "tags-error" when row is not null: await ShowTagsAsync(ViewModel.EditTags(row)); break;
            case "tags-review" when ViewModel.ReviewRows.FirstOrDefault() is { } found: await ShowTagsAsync(ViewModel.EditTags(found)); break;
            // With TOOLS_DEMO_IMPORT=empty: the row while searching (TOOLS_DEMO_CHANNELS_MS=60000), and the one when nothing is found
            case "suggest-searching" or "suggest-none":
                await System.Threading.Tasks.Task.Delay(1200);
                ChannelBox.Text = Loc.IsArabic ? "درس" : "tafsir";
                await System.Threading.Tasks.Task.Delay(300);
                ChannelBox.Focus(FocusState.Keyboard);
                // The caret after what is typed, never through its first letter
                if (FindChild<TextBox>(ChannelBox) is { } searched) searched.Select(searched.Text.Length, 0);
                break;
            case "suggest":
                // The window has its size by then: a list closes when its box gets another width
                await System.Threading.Tasks.Task.Delay(1200);
                ChannelBox.Focus(FocusState.Keyboard);
                // The caret after the typed name, as when typing, never through its first letter
                if (FindChild<TextBox>(ChannelBox) is { } typed) typed.Select(typed.Text.Length, 0);
                ChannelBox.IsSuggestionListOpen = true;
                break;
        }
    }

    /// <summary>
    /// Frames of the videos found: a place in the list (<c>TOOLS_DEMO_IMPORT_LIST=top|middle|end</c>), and what is pressed
    /// first (<c>TOOLS_DEMO_IMPORT_PRESS=titles|none|add|add-some|channel|queue|more|tick</c>). Demo only; false when neither is asked for.
    /// </summary>
    private async Task<bool> PressForFrameAsync()
    {
        var press = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_PRESS");
        var place = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_LIST");
        if (string.IsNullOrEmpty(press) && string.IsNullOrEmpty(place)) return false;
        // The window has its size by then
        await Task.Delay(1500);
        // The rows above are measured as they come into view, so the place is found in a few goes
        for (var i = 0; i < 4 && place is not (null or ""); i++)
        {
            UpdateLayout();
            var top = ReviewCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - 8;
            PageScroll.ChangeView(null, place switch
            {
                "middle" => top + ReviewCard.ActualHeight / 2,
                "end" => top + 16 + ReviewCard.ActualHeight - PageScroll.ViewportHeight,
                _ => top,
            }, null, true);
            await Task.Delay(150);
        }
        switch (press)
        {
            case "titles": ViewModel.AcceptAllTitlesCommand.Execute(null); break;
            case "none": ViewModel.SelectNoneCommand.Execute(null); break;
            case "channel": ChooseChannel_Click(this, new RoutedEventArgs()); break;
            case "queue": await GoToQueueAsync(); break;
            case "more":
                await GoToQueueAsync();
                await Task.Delay(100);
                if (QueueMoreButton.Visibility == Visibility.Visible) QueueMoreMenu.ShowAt(QueueMoreButton);
                break;
            case "tick":
                await GoToQueueAsync();
                foreach (var row in ViewModel.QueueRows.Take(2)) row.IsSelected = true;
                break;
            case "add" or "add-some":
                for (var i = 14; press == "add-some" && i < ViewModel.ReviewRows.Count; i++) ViewModel.ReviewRows[i].IsSelected = false;
                _ = ViewModel.AddToQueueCommand.ExecuteAsync(null);
                break;
        }
        await Task.Delay(500);
        Console.WriteLine($"import review: {ViewModel.ReviewRows.Count} videos, {Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(ReviewList)} rows made, page {PageScroll.ViewportWidth:F0}x{PageRoot.ActualHeight:F0}, bars {ReviewBar.ActualHeight:F0} + {QueueBar.ActualHeight:F0}, at {PageScroll.VerticalOffset:F0} of {PageScroll.ScrollableHeight:F0}");
        return true;
    }

    /// <summary>
    /// A path reads left to right but starts at the field's start edge, the right in Arabic (AUDIT-2 2026-11-22); the empty
    /// field's placeholder reads in the interface's language, on its side.
    /// </summary>
    private void FolderBox_TextChanged(object sender, RoutedEventArgs e) => SetValueDirection(FolderBox, latinOnly: true);

    /// <summary>
    /// A typed value in a field of an Arabic page: Arabic text runs right to left; a Latin value (a path, a Latin channel
    /// name) keeps its left-to-right order but starts at the right edge, like the rows under it. English pages: left.
    /// </summary>
    private static void SetValueDirection(TextBox box, bool latinOnly = false)
    {
        var text = box.Text ?? "";
        var arabicText = !latinOnly && text.Any(c => c is >= '\u0600' and <= '\u06FF');
        var direction = Loc.IsArabic && (text.Length == 0 || arabicText) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        // In a left-to-right box, Right is the visual right edge; in a right-to-left one, Start is
        var align = Loc.IsArabic && direction == FlowDirection.LeftToRight ? TextAlignment.Right : TextAlignment.Start;
        if (box.FlowDirection != direction) box.FlowDirection = direction;
        BoxAlignment.Set(box, align);
    }

    /// <summary>The channel box's own text box, once its template has loaded.</summary>
    private void SetChannelValueDirection()
    {
        // The box stays right to left in Arabic, so its search button keeps the mirrored side; the value starts at
        // the box's start edge, the right, even when it is a Latin name
        if (FindChild<TextBox>(ChannelBox) is { } typed && Loc.IsArabic) BoxAlignment.Set(typed, TextAlignment.Start);
    }

    private static T? FindChild<T>(DependencyObject parent) where T : class
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>The page's own wrapping text (headings and help) never ends a line on a lone word.</summary>
    private static void KeepLastWords(DependencyObject parent)
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock { TextWrapping: TextWrapping.Wrap } text && text.Text is { Length: > 0 } value) text.Text = Loc.KeepLastWords(value);
            KeepLastWords(child);
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Bindings.Update();
    }

    /// <summary>Narrow windows stack each field's button under it, and the four counts under each other.</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < NarrowWidth;
        foreach (var (row, button) in new (Grid, FrameworkElement)[] { (ChannelRow, NewChannelButton), (FolderRow, BrowseButton) })
        {
            Grid.SetRow(button, narrow ? 1 : 0);
            Grid.SetColumn(button, narrow ? 0 : 1);
            row.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : GridLength.Auto;
            row.ColumnSpacing = narrow ? 0 : 12;
        }
        // The Add button goes under the count, across the bar
        Grid.SetRow(AddButton, narrow ? 1 : 0);
        Grid.SetColumn(AddButton, narrow ? 0 : 1);
        Grid.SetColumnSpan(AddButton, narrow ? 2 : 1);
        AddButton.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        UpdateBars();
        // Two by two, or one column when narrow
        var boxes = new FrameworkElement[] { HashBox, EncodeBox, UploadBox, AttachBox };
        while (narrow && ParallelGrid.RowDefinitions.Count < boxes.Length) ParallelGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ParallelGrid.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ParallelGrid.ColumnSpacing = narrow ? 0 : 12;
        for (var i = 0; i < boxes.Length; i++)
        {
            Grid.SetRow(boxes[i], narrow ? i : i / 2);
            Grid.SetColumn(boxes[i], narrow ? 0 : i % 2);
        }
    }

    // ------------------------------------------------------------ Channel

    private void ChannelBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => SetChannelValueDirection();

    private async void NewChannel_Click(object sender, RoutedEventArgs e)
    {
        var namePair = new LocalizedFieldPair(
            Loc.Get("Import_NewChannelName"),
            "channels.name",
            ViewModel.TranslateFieldAsync,
            required: true,
            multiline: false,
            maxLength: ChannelValidation.MaxNameLength);
        // The handle is typed left to right in both languages; its label follows the dialog's direction
        var handle = new TextBox { FlowDirection = FlowDirection.LeftToRight, TextAlignment = TextAlignment.Left, PlaceholderText = "@" };
        var handleLabel = new TextBlock
        {
            Text = Loc.PopupLine(Loc.Get("Import_NewChannelHandle")),
            Style = (Style)Application.Current.Resources["ToolsLabel"],
            Margin = new Thickness(0, 0, 0, -6),
        };
        AutomationProperties.SetName(handle, Loc.Get("Import_NewChannelHandle"));
        var descriptionPair = new LocalizedFieldPair(
            Loc.Get("Import_NewChannelDescription"),
            "channels.description",
            ViewModel.TranslateFieldAsync,
            required: false,
            multiline: true,
            maxLength: ChannelValidation.MaxDescriptionLength);
        using var picker = ViewModel.NewOwnerPicker();
        var owner = picker.Shown ? new ChannelOwnerField(picker) : null;

        if (ImportWorkspace.Current.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_CHANNEL") is { Length: > 0 } demoMode)
        {
            switch (demoMode)
            {
                case "filled":
                    namePair.SetValues("Fiqh Academy", "أكاديمية الفقه");
                    handle.Text = "fiqhacademy";
                    descriptionPair.SetValues("Weekly lessons on the jurisprudence of worship.", "دروس أسبوعية في فقه العبادات.");
                    break;
                case "working":
                    namePair.SetValues("Fiqh Academy", "");
                    handle.Text = "fiqhacademy";
                    descriptionPair.SetValues("Weekly lessons on the jurisprudence of worship.", "دروس أسبوعية في فقه العبادات.");
                    namePair.SetDemoWorking();
                    break;
                case "undo":
                    namePair.SetValues("Fiqh Academy", "أكاديمية الفقه الإسلامي");
                    handle.Text = "fiqhacademy";
                    descriptionPair.SetValues("Weekly lessons on the jurisprudence of worship.", "دروس أسبوعية في فقه العبادات.");
                    namePair.SetDemoUndo("ar", "أكاديمية الفقه", Loc.Format("Localized_Replaced", Loc.Get("Localized_LangArabic")));
                    break;
                case "error-source-empty":
                    namePair.SetValues("", "");
                    namePair.SetDemoStatus(Loc.Format("Localized_SourceEmpty", Loc.Get("Localized_LangEnglish")), isError: true);
                    break;
                case "error-quran":
                    namePair.SetValues("Quran Reflections", "تأملات قرآنية");
                    descriptionPair.SetValues("", "الله لا إله إلا هو الحي القيوم");
                    descriptionPair.SetDemoStatus(
                        Loc.Get("Localized_QuranRefused"),
                        isError: true,
                        detailLabel: Loc.Get("Localized_QuranRefs"),
                        detailValue: "Al-Baqarah 2:255");
                    break;
                case "error-limit":
                    namePair.SetValues("Fiqh Academy", "");
                    namePair.SetDemoStatus(Loc.Get("Localized_ErrorLimit"), isError: true);
                    break;
                case "error-failed":
                    namePair.SetValues("Fiqh Academy", "");
                    namePair.SetDemoStatus(Loc.Get("Localized_ErrorFailed"), isError: true);
                    break;
                case "errors-validation":
                    namePair.SetValues("Fiqh Academy", "");
                    descriptionPair.SetValues("Weekly lessons on the jurisprudence of worship.", "");
                    // What Create answers for these texts: the name needs both languages, the description doesn't
                    namePair.SetErrors(null, ChannelFieldErrorText("NameAr", "required"));
                    break;
            }
        }

        // A TextBlock per line of the server's answer, each put in order for the popup
        var error = new LinesText { TextStyle = (Style)Application.Current.Resources["ToolsMuted"], Visibility = Visibility.Collapsed, InPopup = true };
        error.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["FanousErrorTextBrush"];
        // A definite width, so the two languages are equally wide whatever they hold; the window has no smallest size,
        // so it is never more than the window has
        var panel = new StackPanel { Spacing = 14 };
        var root = XamlRoot;
        void FitPanel() => panel.Width = Math.Min(560, Math.Max(200, root.Size.Width - 96));
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitPanel();
        FitPanel();
        panel.Children.Add(DialogText(Loc.Get(owner is null ? "Import_NewChannelBody" : "Import_NewChannelBodyOwner")));
        panel.Children.Add(namePair.Element);
        // Near the top, so it is seen before Create is pressed
        if (owner is not null) panel.Children.Add(owner);
        panel.Children.Add(handleLabel);
        panel.Children.Add(handle);
        panel.Children.Add(descriptionPair.Element);
        panel.Children.Add(error);
        var scroller = DialogScroll.Of(panel);
        scroller.MaxHeight = 560;
        var dialog = new ContentDialog
        {
            Title = Loc.PopupLine(Loc.Get("Import_NewChannelTitle")),
            PrimaryButtonText = Loc.PopupLine(Loc.Get("Import_NewChannelCreate")),
            CloseButtonText = Loc.PopupLine(Loc.Get("Import_Cancel")),
            DefaultButton = ContentDialogButton.Primary,
            Content = scroller,
            FlowDirection = FlowDirection,
            XamlRoot = XamlRoot,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 660.0;
        // Frames of a short or narrow window: the dialog scrolled to its end (TOOLS_DEMO_IMPORT_CHANNEL_SCROLL=end)
        if (ImportWorkspace.Current.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_CHANNEL_SCROLL") == "end")
        {
            dialog.Opened += async (_, _) =>
            {
                await System.Threading.Tasks.Task.Delay(500);
                scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            };
        }
        if (Loc.IsArabic && ShellState.TextFontFor("ar") is { } arFont) dialog.FontFamily = arFont;
        DialogLook.Apply(dialog);
        var made = false;
        async Task<bool> CreateAsync()
        {
            namePair.SetErrors(null, null);
            descriptionPair.SetErrors(null, null);
            error.Visibility = Visibility.Collapsed;
            owner?.TakeTyped();
            var outcome = await ViewModel.CreateChannelAsync(
                namePair.English,
                namePair.Arabic,
                handle.Text,
                descriptionPair.English,
                descriptionPair.Arabic,
                picker);
            if (outcome.FieldErrors is { } fe)
            {
                namePair.SetErrors(
                    ChannelFieldErrorText("NameEn", fe.NameEn),
                    ChannelFieldErrorText("NameAr", fe.NameAr));
                descriptionPair.SetErrors(
                    ChannelFieldErrorText("DescEn", fe.DescriptionEn),
                    ChannelFieldErrorText("DescAr", fe.DescriptionAr));
            }
            if (outcome.Error is not null)
            {
                error.Text = outcome.Error;
                error.Visibility = Visibility.Visible;
            }
            // Its reason is at the field, which may be scrolled away
            if (outcome.OwnerRefused) owner?.StartBringIntoView();
            return made = outcome.Succeeded;
        }
        dialog.PrimaryButtonClick += async (d, args) =>
        {
            // Keep the dialog open until admin-api has answered, and show inline or server errors when refused
            var deferral = args.GetDeferral();
            try
            {
                args.Cancel = !await CreateAsync();
            }
            finally
            {
                deferral.Complete();
            }
        };
        if (owner is not null && ImportWorkspace.Current.IsDemo) DemoOwners.Drive(dialog, owner, CreateAsync);
        root.Changed += RootChanged;
        try
        {
            await AppDialogs.ShowAsync(_ => dialog, AlUmmahNow.ToolsCore.DialogKind.Question, root);
        }
        finally
        {
            root.Changed -= RootChanged;
        }
        if (made && ViewModel.SelectedChannel is { } channel) ChannelBox.Text = channel.LocalizedName;
    }

    private static string? ChannelFieldErrorText(string slot, string? code) => code switch
    {
        null => null,
        "required" => Loc.Get($"Import_NewChannelError_{slot}_Required"),
        "too_long" => Loc.Format(
            $"Import_NewChannelError_{slot}_TooLong",
            Loc.Number(slot.StartsWith("Name", StringComparison.Ordinal) ? ChannelValidation.MaxNameLength : ChannelValidation.MaxDescriptionLength)),
        _ => Loc.Get("Import_NewChannelNameNeeded"),
    };

    // ------------------------------------------------------------ Tags

    private async void Tags_Click(object sender, RoutedEventArgs e)
    {
        await ShowTagsAsync((sender as FrameworkElement)?.Tag switch
        {
            ReviewRow row => ViewModel.EditTags(row),
            QueueRow row => ViewModel.EditTags(row),
            _ => null,
        });
    }

    /// <summary>One file's tags in a dialog, which stays open until they are saved.</summary>
    private async Task ShowTagsAsync(TagsEditor? editor)
    {
        if (editor is null) return;
        using var open = editor;
        var resources = Application.Current.Resources;
        var field = new TagField(editor.Field);
        var title = new RightToLeftText { Text = editor.Title, TextStyle = (Style)resources["ToolsBody"] };
        var loading = new ProgressRing { Width = 24, Height = 24, IsIndeterminate = BulkImportViewModel.SpinnersMove, Value = 100, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(loading, Loc.Get("Tags_Loading"));
        var error = new LinesText { TextStyle = (Style)resources["ToolsMuted"], Foreground = (Microsoft.UI.Xaml.Media.Brush)resources["FanousErrorTextBrush"], InPopup = true };
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var again = new HyperlinkButton { Content = Loc.PopupLine(Loc.Get("Tags_LoadAgain")), Style = (Style)resources["ToolsLinkButton"], Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(-8, 0, 0, 0) };
        again.Click += async (_, _) => await editor.LoadAsync();
        var panel = new StackPanel { Spacing = 12 };
        foreach (var part in new UIElement[] { title, loading, field, error, again }) panel.Children.Add(part);
        var scroller = DialogScroll.Of(panel);
        var root = XamlRoot;
        void Fit()
        {
            // A definite width, so that rows of chips wrap; never more than the window has
            panel.Width = Math.Min(560, Math.Max(200, root.Size.Width - 96));
            scroller.MaxHeight = Math.Clamp(root.Size.Height - 210, 100, 560);
        }
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        Fit();
        var dialog = new ContentDialog
        {
            Title = Loc.PopupLine(Loc.Get("Tags_Title")),
            PrimaryButtonText = Loc.PopupLine(Loc.Get("Tags_Save")),
            CloseButtonText = Loc.PopupLine(Loc.Get("Import_Cancel")),
            DefaultButton = ContentDialogButton.Primary,
            Content = scroller,
            FlowDirection = FlowDirection,
            XamlRoot = root,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 660.0;
        if (Loc.IsArabic && ShellState.TextFontFor("ar") is { } font) dialog.FontFamily = font;
        DialogLook.Apply(dialog);
        // Not before the dialog is open: it would put the keyboard on the first chip, whose tooltip then opens by itself
        var isOpen = false;
        void Show()
        {
            loading.Visibility = editor is { IsBusy: true, IsReady: false } ? Visibility.Visible : Visibility.Collapsed;
            field.Visibility = isOpen && editor.IsReady ? Visibility.Visible : Visibility.Collapsed;
            error.Text = editor.Error;
            error.Visibility = editor.Error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            again.Visibility = editor.CanLoadAgain ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = editor is { IsReady: true, IsBusy: false };
        }
        editor.PropertyChanged += (_, _) => Show();
        Show();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                args.Cancel = !await editor.SaveAsync();
                // Its reason is at the box or under the field, which may be scrolled away
                if (args.Cancel && editor.Error.Length > 0) error.StartBringIntoView();
                else if (args.Cancel) field.FocusBox();
            }
            finally
            {
                deferral.Complete();
            }
        };
        dialog.Opened += async (_, _) =>
        {
            isOpen = true;
            Show();
            await editor.LoadAsync();
            if (!editor.IsReady) return;
            if (!ImportWorkspace.Current.IsDemo) field.FocusBox();
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-long") field.Enter(DemoImport.PastedTags);
            // A tag of the other language, beside the last one
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-typing") field.Enter(Loc.IsArabic ? "Fa" : "ال");
            else if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG") == "tags-tip")
            {
                await System.Threading.Tasks.Task.Delay(800);
                field.ShowTip();
            }
        };
        root.Changed += RootChanged;
        try
        {
            await AppDialogs.ShowAsync(_ => dialog, AlUmmahNow.ToolsCore.DialogKind.Question, root);
        }
        finally
        {
            root.Changed -= RootChanged;
        }
    }

    // ------------------------------------------------------------ Folder

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder, ViewMode = PickerViewMode.List };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.MainWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) ViewModel.FolderPath = folder.Path;
        }
        catch (Exception ex)
        {
            ViewModel.ScanMessage = Loc.GetWithDetail("Import_FolderFailed", ex.Message);
        }
    }

    // ------------------------------------------------------------ Queue rows

    /// <summary>Lines of text for a dialog, each in its own block and put in order for the popup layer (see <see cref="Loc.PopupLine"/>).</summary>
    private static StackPanel DialogText(params string[] lines)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var line in lines) panel.Children.Add(new TextBlock { Text = Loc.PopupLine(Loc.KeepLastWords(line)), TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private void Unfinished_Click(object sender, RoutedEventArgs e) => ViewModel.UnfinishedShown = !ViewModel.UnfinishedShown;

    private void AddUnfinished_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not UnfinishedRow row) return;
        ViewModel.AddUnfinished(row);
        // Its button went with the row
        if (ViewModel.HasUnfinished) UnfinishedButton.Focus(FocusState.Programmatic);
        else BrowseButton.Focus(FocusState.Programmatic);
    }

    private static QueueRow? RowOf(object sender) => (sender as FrameworkElement)?.Tag as QueueRow;

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.Pause(row);
        KeepRowFocus();
    }

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.Resume(row);
        KeepRowFocus();
    }

    private void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.Recheck(row);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.Retry(row);
        KeepRowFocus();
    }

    private void ResendThumbnail_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.ResendThumbnail(row);
        KeepRowFocus();
    }

    private void LeaveToServer_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.LeaveToServer(row);
    }

    /// <summary>Removing stops the file's work here; what already reached the channel stays there, so ask first.</summary>
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var remove = new ConfirmRequest(Loc.Get("Import_RemoveTitle"), [row.Title, Loc.Get("Import_RemoveBody")], Loc.Get("Import_RemoveConfirm"));
        if (!await ConfirmDialog.AskAsync(remove, XamlRoot)) return;
        ViewModel.Remove(row);
        // Its button went with the row
        AppDialogs.KeepFocus(() => ViewModel.QueueIsEmpty ? BrowseButton : QueueFocus);
    }

    private void SelectQueue_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectQueueCommand.Execute(null);
        AppDialogs.KeepFocus(ClearQueueSelectionButton);
    }

    private void ClearQueueSelection_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearQueueSelectionCommand.Execute(null);
        AppDialogs.KeepFocus(() => QueueFocus);
    }

    private void Import_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || !ViewModel.HasQueueSelection) return;
        e.Handled = true;
        ClearQueueSelection_Click(sender, e);
    }

    private async void RemoveSelected_Click(object sender, RoutedEventArgs e) =>
        await ConfirmQueueRemovalAsync(selectedOnly: true);

    private bool _removeAsked;

    private async Task ConfirmQueueRemovalAsync(bool selectedOnly)
    {
        if (_removeAsked || !ViewModel.HasQueue) return;
        _removeAsked = true;
        try
        {
            var (remove, files) = ViewModel.RemoveAllRequest(selectedOnly);
            if (files.Count == 0 || !await ConfirmDialog.AskAsync(remove, XamlRoot)) return;
            await ViewModel.RemoveAllAsync(files);
            AppDialogs.KeepFocus(() => ViewModel.QueueIsEmpty ? BrowseButton : QueueFocus);
        }
        finally
        {
            _removeAsked = false;
        }
    }

    /// <summary>Opens or closes the file's log under its row.</summary>
    private void Log_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.Logs.Toggle(row);
    }

    private void LogScroll_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer { Tag: QueueRow row, Content: ItemsControl entries } scroll) return;
        AutomationProperties.SetName(scroll, Loc.Get("Import_LogCurrent"));
        if (VisualTreeHelper.GetParent(scroll) is Grid viewport) AddLogEdgeFades(viewport, scroll, entries);
        const double endTolerance = 2;
        var following = true;
        var scheduled = false;
        var extent = scroll.ScrollableHeight;
        var offset = scroll.VerticalOffset;
        scroll.ViewChanged += ViewChanged;
        scroll.SizeChanged += LayoutChanged;
        entries.SizeChanged += LayoutChanged;
        row.PropertyChanged += RowChanged;
        scroll.Unloaded += Unloaded;
        FollowEnd();

        void ViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            var height = scroll.ScrollableHeight;
            var position = scroll.VerticalOffset;
            // Layout can change the end without moving the reader. A scroll within the same
            // extent changes whether to follow. Scrolling back to the end starts following again.
            if (Math.Abs(height - extent) < endTolerance && Math.Abs(position - offset) > 0.01)
                following = height - position <= endTolerance;
            extent = height;
            offset = position;
        }

        void LayoutChanged(object sender, SizeChangedEventArgs args) => FollowEnd();

        void RowChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(QueueRow.ShowLog) || !row.ShowLog) return;
            following = true;
            FollowEnd();
        }

        void FollowEnd()
        {
            if (scheduled || !following || !row.ShowLog) return;
            scheduled = scroll.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                scheduled = false;
                if (!scroll.IsLoaded || !row.ShowLog || !following) return;
                scroll.UpdateLayout();
                extent = scroll.ScrollableHeight;
                offset = scroll.VerticalOffset;
                if (extent - offset > 0.01) scroll.ChangeView(null, extent, null, true);
            });
        }

        void Unloaded(object sender, RoutedEventArgs args)
        {
            scroll.ViewChanged -= ViewChanged;
            scroll.SizeChanged -= LayoutChanged;
            entries.SizeChanged -= LayoutChanged;
            row.PropertyChanged -= RowChanged;
            scroll.Unloaded -= Unloaded;
        }
    }

    // Match the viewport's themed surface at the clip edge. The overlays leave scrolling and text selection to the viewer.
    private static void AddLogEdgeFades(Grid viewport, ScrollViewer scroll, FrameworkElement entries, Style? cueStyle = null)
    {
        // The same viewport can be loaded again when returning to the page.
        if (viewport.Children.Count != 1) return;
        const double fadeHeight = 16;
        var topBrush = FadeBrush(0.2);
        var bottomBrush = FadeBrush(0.8);
        var top = Edge(VerticalAlignment.Top, topBrush, "\uE70E");
        var bottom = Edge(VerticalAlignment.Bottom, bottomBrush, "\uE70D");
        viewport.Children.Add(top);
        viewport.Children.Add(bottom);

        var scheduled = false;
        viewport.RegisterPropertyChangedCallback(Panel.BackgroundProperty, (_, _) => UpdateColors());
        viewport.ActualThemeChanged += ThemeChanged;
        scroll.ViewChanged += ViewChanged;
        scroll.SizeChanged += SizeChanged;
        entries.SizeChanged += SizeChanged;
        UpdateColors();
        UpdateEdges();

        Border Edge(VerticalAlignment alignment, Brush brush, string glyph) => new()
        {
            Height = fadeHeight,
            VerticalAlignment = alignment,
            Background = brush,
            IsHitTestVisible = false,
            Child = cueStyle is null ? null : new FontIcon { Glyph = glyph, Style = cueStyle },
        };

        static LinearGradientBrush FadeBrush(double transition) => new()
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new GradientStop { Offset = 0 },
                new GradientStop { Offset = transition },
                new GradientStop { Offset = 1 },
            },
        };

        void UpdateColors()
        {
            if (viewport.Background is not SolidColorBrush surface) return;
            var color = surface.Color;
            var transparent = Windows.UI.Color.FromArgb(0, color.R, color.G, color.B);
            topBrush.GradientStops[0].Color = topBrush.GradientStops[1].Color = color;
            topBrush.GradientStops[2].Color = transparent;
            bottomBrush.GradientStops[0].Color = transparent;
            bottomBrush.GradientStops[1].Color = bottomBrush.GradientStops[2].Color = color;
        }

        void UpdateEdges()
        {
            var distance = scroll.ScrollableHeight;
            var offset = scroll.VerticalOffset;
            top.Visibility = offset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
            bottom.Visibility = distance - offset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        }

        void ViewChanged(object? sender, ScrollViewerViewChangedEventArgs args) => UpdateEdges();
        void ThemeChanged(FrameworkElement sender, object args) => UpdateColors();

        void SizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (scheduled) return;
            scheduled = scroll.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                scheduled = false;
                if (scroll.IsLoaded) UpdateEdges();
            });
        }
    }

    private async void EarlierAttempts_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ShowLogHistoryAsync(row);
    }

    private async System.Threading.Tasks.Task ShowLogHistoryAsync(QueueRow row)
    {
        var history = ViewModel.Logs.History(row);
        if (history.Count == 0 || XamlRoot is not { } root) return;

        var entries = new ItemsControl
        {
            ItemsSource = history,
            ItemTemplate = (DataTemplate)Resources["QueueLogEntryTemplate"],
            // The bar is beside the lines, inside the card
            Margin = new Thickness(0, 0, DialogScroll.Room, 0),
        };
        var file = new TextBlock
        {
            Text = row.FileName,
            Style = (Style)Application.Current.Resources["ToolsMuted"],
            FlowDirection = FlowDirection.LeftToRight,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextWrapping = TextWrapping.Wrap,
        };
        var scroll = new ScrollViewer
        {
            Content = entries,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsTabStop = true,
        };
        AutomationProperties.SetName(scroll, Loc.Get("Import_LogHistory"));
        var viewport = new Grid
        {
            Style = (Style)Resources["LogViewportStyle"],
            Padding = new Thickness(8, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
        };
        viewport.Children.Add(scroll);
        // The edge cue stays visible while the native scrollbar is idle.
        var cueStyle = (Style)Resources["LogScrollCueStyle"];
        scroll.Loaded += (_, _) => AddLogEdgeFades(viewport, scroll, entries, cueStyle);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(file);
        panel.Children.Add(viewport);

        void Fit()
        {
            panel.Width = Math.Clamp(root.Size.Width - 96, 180, 600);
            scroll.MaxHeight = Math.Clamp(root.Size.Height - 210, 100, 460);
        }
        void Resize(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();

        Fit();
        root.Changed += Resize;
        try
        {
            await AppDialogs.ShowAsync(at =>
            {
                var dialog = new ContentDialog
                {
                    Title = Loc.Get("Import_LogHistory"),
                    CloseButtonText = Loc.Get("Import_LogClose"),
                    DefaultButton = ContentDialogButton.Close,
                    Content = panel,
                    FlowDirection = FlowDirection,
                    XamlRoot = at,
                };
                dialog.Resources["ContentDialogMaxWidth"] = 680.0;
                if (Loc.IsArabic && ShellState.TextFontFor("ar") is { } font) dialog.FontFamily = font;
                DialogLook.Apply(dialog, scrolls: true);
                return dialog;
            }, AlUmmahNow.ToolsCore.DialogKind.Question, root);
        }
        finally
        {
            root.Changed -= Resize;
        }
    }

    /// <summary>A log entry's time beside its lines, or above them where they would be squeezed.</summary>
    private void LogEntry_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid { Children: { Count: 2 } parts } entry || parts[1] is not FrameworkElement lines) return;
        var narrow = e.NewSize.Width < 420;
        if (Grid.GetRow(lines) == (narrow ? 1 : 0)) return;
        entry.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 150);
        entry.ColumnSpacing = narrow ? 0 : 12;
        Grid.SetColumnSpan((FrameworkElement)parts[0], narrow ? 2 : 1);
        Grid.SetRow(lines, narrow ? 1 : 0);
    }

    private void CopyError_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var package = new DataPackage();
        package.SetText(BulkImportViewModel.ErrorTextFor(row));
        Clipboard.SetContent(package);
        row.ErrorCopied = true;
    }

    /// <summary>Copies the file's log for a bug report.</summary>
    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var package = new DataPackage();
        package.SetText(ViewModel.Logs.CopyText(row));
        Clipboard.SetContent(package);
        row.LogCopied = true;
    }

    /// <summary>Uploads a scrubbed diagnostic log for this file on demand and copies its reference.</summary>
    private async void SendLog_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var reference = await ViewModel.Logs.SendDiagnosticAsync(row);
        if (string.IsNullOrEmpty(reference)) return;
        try
        {
            var package = new DataPackage();
            package.SetText(reference);
            Clipboard.SetContent(package);
            row.DiagnosticStatus = Loc.Format("Import_LogSent", reference);
        }
        catch
        {
            // Clipboard unavailable (e.g. headless/remote session): keep "Sent ({ref})" status
        }
    }
}
