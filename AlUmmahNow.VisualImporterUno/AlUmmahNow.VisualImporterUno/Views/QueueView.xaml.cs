using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.ComponentModel;
using Windows.ApplicationModel.DataTransfer;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>The Queue page (wiki TOOLS-ADMIN TA-11): every file on its way to a channel, from the Import page and from channel folders.</summary>
public sealed partial class QueueView : Page
{
    public QueueViewModel ViewModel { get; }

    public QueueView()
    {
        ViewModel = App.GetService<QueueViewModel>();
        InitializeComponent();
        // A radio button takes every arrow key for itself, also when it goes nowhere with it
        QueueFilters.AddHandler(KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler(QueueFilters_KeyDown), true);
        DataContext = ViewModel;
        AutomationProperties.SetName(RemoveSelectedButton, Loc.Get("Import_RemoveSelectedName"));
        Loaded += (_, _) =>
        {
            var clock = ImportWorkspace.Current.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FIXTURE") is { Length: > 0 } ? System.Diagnostics.Stopwatch.StartNew() : null;
            ViewModel.Attach();
            ViewModel.PropertyChanged += ViewModelChanged;
            ShowQueueFilter();
            ShowWhatWasAskedFor();
            FitQueueBarSoon();
            // For scripts/import-resize-check.ps1
            if (clock is not null) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                UpdateLayout();
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                Console.WriteLine($"import UI first layout: {clock.Elapsed.TotalMilliseconds:F0} ms, RSS {process.WorkingSet64 / 1048576d:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576d:F1} MiB, queue={ViewModel.QueueRows.Count}");
            });
            ImportView.KeepLastWords(PageContent);
            ShowForFrame();
        };
        Unloaded += (_, _) => ViewModel.PropertyChanged -= ViewModelChanged;
        PageVisit.Follow(this, PageScroll, Bindings.Update, Bindings.StopTracking, ViewModel.Detach, () => !_askedFor);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Bindings.Update();
    }

    // ------------------------------------------------------------ The bar under the page

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.QueueFilter)) ShowQueueFilter();
        else if (e.PropertyName is nameof(ViewModel.HasQueue) or nameof(ViewModel.CanPauseAll) or nameof(ViewModel.CanResumeAll) or nameof(ViewModel.CanRecheckAll) or nameof(ViewModel.HasFinished)
            or nameof(ViewModel.NewPaused) or nameof(ViewModel.ScopeName) or nameof(ViewModel.ScopeCount) or nameof(ViewModel.RetryAllFailedText) or nameof(ViewModel.ResendThumbnailsText) or nameof(ViewModel.HasQueueSelection) or nameof(ViewModel.NothingShown) or nameof(ViewModel.NeedsYouButtonText)) FitQueueBarSoon();
    }

    /// <summary>Only what stopped, from its first row; pressed again, the whole queue.</summary>
    private void NeedsYou_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.QueueFilter = ViewModel.OnlyNeedsYou ? QueueGroup.All : QueueGroup.NeedsYou;
        PageScroll.ChangeView(null, 0, null, true);
        AppDialogs.KeepFocus(() => QueueFocus);
    }

    /// <summary>The queue's buttons that go in the More menu when the bar is too narrow, in their order.</summary>
    private (Button Button, bool Offered, string Label, Action Do)[] QueueExtras() =>
    [
        (ResendThumbnailsButton, ViewModel.HasThumbnailsToResend, ViewModel.ResendThumbnailsText, () => ViewModel.ResendThumbnailsCommand.Execute(null)),
        (PauseNewButton, !ViewModel.NewPaused, ViewModel.NewUploadsText, () => ViewModel.ToggleNewUploadsCommand.Execute(null)),
        (RecheckAllButton, ViewModel.CanRecheckAll, ViewModel.RecheckText, () => ViewModel.RecheckAllCommand.Execute(null)),
        (ClearFinishedButton, ViewModel.HasFinished, ViewModel.ClearText, () => ViewModel.ClearFinishedCommand.Execute(null)),
        (SelectQueueButton, !ViewModel.NothingShown, ViewModel.SelectText, () => SelectQueue_Click(this, new RoutedEventArgs())),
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
    /// bar, on the same button when that was only off while it worked.
    /// </summary>
    private void Bar_LostFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control left && !Usable(left)) AppDialogs.KeepFocus(() => Usable(left) ? left : ViewModel.HasQueue ? QueueFocus : null);

        static bool Usable(Control button) => button.IsEnabled && AppDialogs.IsShown(button);
    }

    /// <summary>What the page opens on, for what sends here: files of a channel, of a channel folder (empty: added by hand), or of both, of one group.</summary>
    private static (string? Channel, string? Pair, QueueGroup Group)? OpenOn { get; set; }

    /// <summary>The page, as it was left.</summary>
    public static void Open() => (App.Current.MainWindow as MainWindow)?.NavigateToQueueView();

    /// <summary>The page, on these files alone.</summary>
    public static void Open(string? channel, string? pair, QueueGroup group)
    {
        OpenOn = (channel, pair, group);
        Open();
    }

    /// <summary>It opened on what another page asked for, not where it was left.</summary>
    private bool _askedFor;

    private void ShowWhatWasAskedFor()
    {
        _askedFor = OpenOn is not null;
        if (OpenOn is not { } asked) return;
        OpenOn = null;
        ViewModel.Show(asked.Channel, asked.Pair);
        ViewModel.QueueFilter = asked.Group;
    }

    private void ChannelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Null while its list is filled again
        if (ChannelBox.SelectedItem is QueueChannel channel) ViewModel.QueueChannel = channel;
    }

    private void SourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SourceBox.SelectedItem is QueueSource source) ViewModel.QueueSource = source;
    }

    /// <summary>The entry goes with its pause, and the keyboard was on it: it goes on at the next one, or at the channel.</summary>
    private async void ResumePause_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not QueuePause pause) return;
        await ViewModel.ResumeAsync(pause);
        AppDialogs.KeepFocus(() => NextPause() ?? (ViewModel.HasQueue ? ViewModel.HasQueueSources ? ChannelBox : QueueFocus : null));
    }

    private Control? NextPause()
    {
        if (!ViewModel.HasPauses) return null;
        return First(ViewModel.HasQueue ? PausedCard : EmptyPauses);

        static HyperlinkButton? First(DependencyObject element)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                if ((child as HyperlinkButton ?? First(child)) is { } found) return found;
            }
            return null;
        }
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

    private async void Tags_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await TagsDialog.ShowAsync(this, ViewModel.EditTags(row));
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
        AppDialogs.KeepFocus(() => ViewModel.QueueIsEmpty ? null : QueueFocus);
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

    private void Queue_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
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
            AppDialogs.KeepFocus(() => ViewModel.QueueIsEmpty ? null : QueueFocus);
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

    // ------------------------------------------------------------ Frames

    /// <summary>
    /// Frames of the queue, demo only: its filter (<c>TOOLS_DEMO_IMPORT_FILTER=NeedsYou|InProgress|Finished</c>, <c>TOOLS_DEMO_IMPORT_FROM=folder</c>),
    /// a place in it (<c>TOOLS_DEMO_IMPORT_SCROLL=row5|log</c>), its dialogs (<c>TOOLS_DEMO_IMPORT_DIALOG=log|log-history|remove|remove-all|tags|tags-tip|tags-typing|tags-long|tags-error</c>)
    /// and what is pressed first (<c>TOOLS_DEMO_IMPORT_PRESS=more|tick</c>).
    /// </summary>
    private async void ShowForFrame()
    {
        if (!ImportWorkspace.Current.IsDemo) return;
        static string? Asked(string name) => Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_" + name);
        if (int.TryParse(Environment.GetEnvironmentVariable("TOOLS_DEMO_QUEUE_CHANNEL"), out var ofChannel)) ViewModel.ShowChannel(DemoImport.Channels[ofChannel].Id);
        if (Asked("FROM") == "hand") ViewModel.Show(Environment.GetEnvironmentVariable("TOOLS_DEMO_QUEUE_CHANNEL") is { Length: > 0 } ? ViewModel.QueueChannel?.ChannelId : null, QueueHold.ByHand);
        if (Asked("FROM") == "folder") ViewModel.ShowFrom(DemoFolders.QueuePairs[0].Id);
        if (Enum.TryParse<QueueGroup>(Asked("FILTER"), out var shown)) ViewModel.QueueFilter = shown;
        if (DemoImport.State is "bulk-retry-selected" or "bulk-retry-running")
        {
            foreach (var at in new[] { 4, 5, 6 }) ViewModel.QueueRows[at].IsSelected = true;
            if (DemoImport.State == "bulk-retry-running") await ViewModel.RetrySelectedCommand.ExecuteAsync(null);
        }
        var place = DemoImport.BulkRetry ? 420 : Asked("SCROLL") switch { "row5" => 620, "log" => 260, _ => 0 };
        if (place > 0)
        {
            // Room below, so the row can be at the top however short the queue is
            PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => PageScroll.ChangeView(null, place, null, true));
        }
        var (press, dialog) = (Asked("PRESS"), Asked("DIALOG") ?? (DemoImport.State == "remove-all" ? "remove-all" : null));
        if (press is null && dialog is null) return;
        // The window has its size by then, and the XamlRoot a dialog needs
        await Task.Delay(1500);
        if (press == "more" && QueueMoreButton.Visibility == Visibility.Visible) QueueMoreMenu.ShowAt(QueueMoreButton);
        if (press == "resume" && NextPause() is { } resume) ResumePause_Click(resume, new RoutedEventArgs());
        if (press == "channels") ChannelBox.IsDropDownOpen = true;
        if (press == "sources") SourceBox.IsDropDownOpen = true;
        if (press == "remove")
        {
            ViewModel.SelectQueueCommand.Execute(null);
            await ConfirmQueueRemovalAsync(selectedOnly: true);
        }
        if (press == "tick") foreach (var ticked in ViewModel.QueueRows.Take(2)) ticked.IsSelected = true;
        // TOOLS_DEMO_IMPORT_ROW picks the row (the transcribed one is 10); the upload retry otherwise
        var row = ViewModel.QueueRows.Skip(int.TryParse(Asked("ROW"), out var index) ? index : 3).FirstOrDefault();
        switch (dialog)
        {
            case "log" when row is not null:
                ViewModel.Logs.Toggle(row);
                if (DemoImport.State != "tag-shortened") break;
                // The first file's open log, in view above the bar
                PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
                for (var i = 0; i < 4; i++)
                {
                    await Task.Delay(150);
                    PageScroll.ChangeView(null, 132, null, true);
                }
                break;
            case "log-history" when row is not null:
                ViewModel.Logs.Toggle(row);
                await ShowLogHistoryAsync(row);
                break;
            case "remove" when row is not null: Remove_Click(new Border { Tag = row }, new RoutedEventArgs()); break;
            case "remove-all": await ConfirmQueueRemovalAsync(selectedOnly: false); break;
            // A file's tags, a pasted list with a tag that is too long, and tags that could not be read
            case "tags" or "tags-tip" or "tags-typing" or "tags-long" or "tags-error" when row is not null: await TagsDialog.ShowAsync(this, ViewModel.EditTags(row)); break;
        }
    }
}
