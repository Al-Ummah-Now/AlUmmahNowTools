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

/// <summary>The Import page (wiki TOOLS-ADMIN TA-11): channel, folder and review; what is chosen goes to the queue, on its own page.</summary>
public sealed partial class ImportView : Page
{
    private const double NarrowWidth = 640;

    public BulkImportViewModel ViewModel { get; }

    public ImportView()
    {
        ViewModel = App.GetService<BulkImportViewModel>();
        InitializeComponent();
        DataContext = ViewModel;
        if (ViewModel.SelectedChannel is { } channel) ChannelBox.Text = channel.LocalizedName;
        SuggestionsUnderBox.Attach(ChannelBox);
        SuggestionBoxes.Attach(ChannelBox, ViewModel.ChannelSearch, channel => ViewModel.SelectedChannel = channel);
        Loaded += (_, _) =>
        {
            var fixture = ImportWorkspace.Current.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_FIXTURE") is { Length: > 0 };
            var clock = fixture ? System.Diagnostics.Stopwatch.StartNew() : null;
            ViewModel.Attach();
            ViewModel.PropertyChanged += ViewModelChanged;
            ViewModel.Added += VideosAdded;
            UpdateBars();
            if (clock is not null)
            {
                Console.WriteLine($"import UI attach: {clock.Elapsed.TotalMilliseconds:F0} ms");
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    UpdateLayout();
                    using var process = System.Diagnostics.Process.GetCurrentProcess();
                    Console.WriteLine($"import UI first layout: {clock.Elapsed.TotalMilliseconds:F0} ms, RSS {process.WorkingSet64 / 1048576d:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576d:F1} MiB, review={ViewModel.ReviewRows.Count}");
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
        };
        PageVisit.Follow(this, PageScroll, Bindings.Update, Bindings.StopTracking, ViewModel.Detach);
    }

    // ------------------------------------------------------------ The bars under the page

    private DispatcherTimer? _saySelected;

    private void ViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.HasReview) or nameof(ViewModel.HasChannel) or nameof(ViewModel.AddStatus)) UpdateBars();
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

    private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The bar of the videos found stays as long as there are any. The way to the queue is in it once some of them went there.</summary>
    private void UpdateBars()
    {
        ReviewBar.Visibility = Shown(ViewModel.HasReview);
        GoToQueueLink.Visibility = Shown(ViewModel.AddStatus.Length > 0);
    }

    /// <summary>On what was just sent, also when the queue was left on another channel or group.</summary>
    private void GoToQueue_Click(object sender, RoutedEventArgs e) => QueueView.Open(ViewModel.SentTo, QueueHold.ByHand, QueueGroup.All);

    /// <summary>With every video sent the page is ready for the next import and shows what went; with some left that is in the bar.</summary>
    private void VideosAdded()
    {
        if (ViewModel.HasReview)
        {
            AppDialogs.KeepFocus(GoToQueueLink);
            return;
        }
        // From the top of the page, as far down as it takes to see it whole
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            UpdateLayout();
            var end = SentCard.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, SentCard.ActualHeight)).Y + PageContent.Padding.Bottom;
            PageScroll.ChangeView(null, Math.Max(0, end - PageScroll.ViewportHeight), null, true);
        });
        AppDialogs.KeepFocus(SentQueueLink);
    }

    /// <summary>
    /// A button goes while the keyboard is on it: once pressed, or with its whole bar. The keyboard stays in the bar, on the same
    /// button when that was only off while it worked.
    /// </summary>
    private void Bar_LostFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Control left && !Usable(left)) AppDialogs.KeepFocus(() => Usable(left) ? left : BarFocus);

        static bool Usable(Control button) => button.IsEnabled && AppDialogs.IsShown(button);
    }

    private Control? BarFocus => ReviewBar.Visibility == Visibility.Collapsed ? null
        : AddButton.IsEnabled ? AddButton
        : GoToQueueLink.Visibility == Visibility.Visible ? GoToQueueLink : null;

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
    /// Screenshots of the page's dialogs and the channel suggestions (<c>TOOLS_DEMO_IMPORT_DIALOG=channel|tags-review|suggest|suggest-searching|suggest-none</c>)
    /// and of a part of it (<c>TOOLS_DEMO_IMPORT_SCROLL=encode|speech|review</c>), demo only.
    /// </summary>
    private async void OpenDemoDialog()
    {
        if (!ImportWorkspace.Current.IsDemo) return;
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") is "encode" or "speech" or "review")
        {
            FrameworkElement part = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_SCROLL") switch
            {
                "review" => ReviewCard,
                "speech" => SpeechCard,
                _ => EncodeCard,
            };
            PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                PageScroll.ChangeView(null, Math.Max(0, part.TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - 8), null, true));
        }
        var dialog = Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_DIALOG");
        // No caret in a frame unless it shows typing: focus rests on a button, without its keyboard ring
        if (!DemoSuggest.OwnsFocus && dialog?.StartsWith("suggest", StringComparison.Ordinal) != true) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => BrowseButton.Focus(FocusState.Programmatic));
        if (await PressForFrameAsync() || dialog is null) return;
        // A dialog needs the window's XamlRoot, which is ready a moment after the page loads
        await System.Threading.Tasks.Task.Delay(1000);
        switch (dialog)
        {
            case "channel": NewChannel_Click(this, new RoutedEventArgs()); break;
            case "tags-review" when ViewModel.ReviewRows.FirstOrDefault() is { } found: await TagsDialog.ShowAsync(this, ViewModel.EditTags(found)); break;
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
    /// first (<c>TOOLS_DEMO_IMPORT_PRESS=titles|none|add|add-some|channel</c>). Demo only; false when neither is asked for.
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
            case "add" or "add-some":
                for (var i = 14; press == "add-some" && i < ViewModel.ReviewRows.Count; i++) ViewModel.ReviewRows[i].IsSelected = false;
                _ = ViewModel.AddToQueueCommand.ExecuteAsync(null);
                break;
        }
        await Task.Delay(500);
        Console.WriteLine($"import review: {ViewModel.ReviewRows.Count} videos, {Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(ReviewList)} rows made, page {PageScroll.ViewportWidth:F0}x{PageRoot.ActualHeight:F0}, bar {ReviewBar.ActualHeight:F0}, at {PageScroll.VerticalOffset:F0} of {PageScroll.ScrollableHeight:F0}");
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
    internal static void KeepLastWords(DependencyObject parent)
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

    /// <summary>Narrow windows stack each field's button under it.</summary>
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
        if ((sender as FrameworkElement)?.Tag is ReviewRow row) await TagsDialog.ShowAsync(this, ViewModel.EditTags(row));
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
}
