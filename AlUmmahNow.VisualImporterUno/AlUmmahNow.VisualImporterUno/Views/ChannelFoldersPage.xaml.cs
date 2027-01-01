using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Views;

/// <summary>Folders whose videos go to a channel by themselves (wiki TOOLS-FOLDERS).</summary>
public sealed partial class ChannelFoldersPage : Page
{
    public ChannelFoldersViewModel ViewModel { get; }

    /// <summary>What the app's settings do with every folder's videos</summary>
    public AppChoices Choices { get; } = new(ShellState.Current, ImportWorkspace.Current);

    private string Notifications => Loc.Get(App.GetService<Services.INotificationService>().IsEnabled ? "Choice_NotifyOn" : "Choice_NotifyOff");

    public ChannelFoldersPage()
    {
        ViewModel = App.GetService<ChannelFoldersViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            IsOpen = true;
            ViewModel.Attach();
            _ = OpenDemoAsync();
        };
        Unloaded += (_, _) =>
        {
            IsOpen = false;
        };
        PageVisit.Follow(this, PageScroll, Bindings.Update, Bindings.StopTracking, ViewModel.Detach);
    }

    /// <summary>It is on screen: what it shows is not said a second time.</summary>
    internal static volatile bool IsOpen;

    private static MainWindow? Window => App.Current.MainWindow as MainWindow;
    private static FolderPairRow? RowOf(object sender) => (sender as FrameworkElement)?.Tag as FolderPairRow;

    // ------------------------------------------------------------ All of them

    private async void Add_Click(object sender, RoutedEventArgs e) => await EditAsync(ViewModel.NewForm());

    private async void SetUp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WatchedBeforeRow row) return;
        if (await EditAsync(ViewModel.NewForm(before: row.Watched))) ViewModel.ReadBefore();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WatchedBeforeRow row) return;
        ViewModel.Dismiss(row);
        AppDialogs.KeepFocus(AddButton);
    }

    private void AllMenu_Opening(object? sender, object e)
    {
        AllMenu.Items.Clear();
        AllMenu.Items.Add(Item("Folders_RecheckAll", "\uE72C", () => _ = ViewModel.FullRecheckAllAsync(), ViewModel.CanCheckAll));
    }

    // ------------------------------------------------------------ One of them

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.CheckAsync(row);
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.PauseAsync(row);
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.ResumeAsync(row);
    }

    private async void Fix_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (row.FixIsChannel) await EditAsync(ViewModel.NewForm(row));
        else await ViewModel.CheckAsync(row);
    }

    private void Queue_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ShowInQueue(row, QueueGroup.All);
    }

    private void Failed_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ShowInQueue(row, QueueGroup.NeedsYou);
    }

    private static void ShowInQueue(FolderPairRow row, QueueGroup group) => QueueView.Open(null, row.Id, group);

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row && sender is FrameworkElement at) MenuOf(row).ShowAt(at);
    }

    private MenuFlyout MenuOf(FolderPairRow row)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
        menu.Items.Add(Item("Folders_ActionRecheck", "\uE72C", () => _ = ViewModel.FullRecheckAsync(row), !row.IsPaused));
        menu.Items.Add(Item("Folders_ActionTitles", "\uE8AC", () => CheckTitles(row), row.CanCheckTitles));
        menu.Items.Add(Item("Folders_ActionEdit", "\uE70F", () => _ = EditAsync(ViewModel.NewForm(row))));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Folders_ActionRemove", "\uE74D", () => _ = RemoveAsync(row)));
        return menu;
    }

    private static MenuFlyoutItem Item(string key, string glyph, Action act, bool enabled = true)
    {
        // A menu opens in its own popup, which doesn't take the page's direction: without this its icons stay on the left in Arabic
        var item = new MenuFlyoutItem
        {
            Text = Loc.PopupLine(Loc.Get(key)), Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled,
            FlowDirection = Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        item.Click += (_, _) => act();
        return item;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FailedVideo video) await ViewModel.RetryAsync(video);
        AppDialogs.KeepFocus(AddButton);
    }

    private async void RetryAll_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) await ViewModel.RetryAllAsync(row);
        AppDialogs.KeepFocus(AddButton);
    }

    private void Files_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) ViewModel.ToggleFiles(row);
    }

    // ------------------------------------------------------------ Answers

    private void Yes_Click(object sender, RoutedEventArgs e) => AnswerFile(sender, true);
    private void No_Click(object sender, RoutedEventArgs e) => AnswerFile(sender, false);
    private void YesAll_Click(object sender, RoutedEventArgs e) => AnswerAll(sender, true);
    private void NoAll_Click(object sender, RoutedEventArgs e) => AnswerAll(sender, false);

    private async void AnswerFile(object sender, bool upload)
    {
        if ((sender as FrameworkElement)?.Tag is FolderFileRow file) await (file.AsksAgain ? ViewModel.AskCaptionsAgainAsync(file.Row, [file.Path]) : ViewModel.DecideAsync(file.Row, [file.Path], upload));
        AppDialogs.KeepFocus(AddButton);
    }

    private async void AnswerAll(object sender, bool upload)
    {
        if ((sender as FrameworkElement)?.Tag is FolderFileGroup group) await (group.AsksAgain ? ViewModel.AskCaptionsAgainAsync(group.Row, group.Paths.ToList()) : ViewModel.DecideAsync(group.Row, group.Paths.ToList(), upload));
        AppDialogs.KeepFocus(AddButton);
    }

    private void ShowMore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FolderFileGroup group) group.ShowMore();
    }

    // ------------------------------------------------------------ Titles and caption languages

    private static FolderAskList? AsksOf(object sender) => (sender as FrameworkElement)?.Tag as FolderAskList;

    private void Asks_Click(object sender, RoutedEventArgs e)
    {
        if (AsksOf(sender) is { } asks) ViewModel.ToggleAsks(asks.Row);
    }

    private void AskMore_Click(object sender, RoutedEventArgs e)
    {
        if (AsksOf(sender) is not { } asks) return;
        var next = asks.Rows.Count;
        asks.ShowMore();
        KeepAt(asks, next);
    }

    private async void AskUseAll_Click(object sender, RoutedEventArgs e)
    {
        if (AsksOf(sender) is not { } asks) return;
        await asks.UseSuggestedAsync();
        KeepAt(asks, 0);
    }

    private async void AskUploadAll_Click(object sender, RoutedEventArgs e)
    {
        if (AsksOf(sender) is not { } asks) return;
        var asked = asks.TitleKeys;
        if (!await ConfirmDialog.AskAsync(ChannelFoldersViewModel.UploadAllRequest(asks), XamlRoot)) return;
        await asks.UploadAllAsync(asked);
        KeepAt(asks, 0);
    }

    private void AskSend_Click(object sender, RoutedEventArgs e) => AnswerAsk(sender, (asks, row) => asks.SendAsync(row));
    private void AskAsItIs_Click(object sender, RoutedEventArgs e) => AnswerAsk(sender, (asks, row) => asks.SendAsItIsAsync(row));
    private void AskLeave_Click(object sender, RoutedEventArgs e) => AnswerAsk(sender, (asks, row) => asks.LeaveOutAsync(row));

    private async void AnswerAsk(object sender, Func<FolderAskList, FolderAskRow, Task> answer)
    {
        if ((sender as FrameworkElement)?.Tag is not FolderAskRow row) return;
        var at = row.List.Rows.IndexOf(row);
        await answer(row.List, row);
        KeepAt(row.List, at);
    }

    /// <summary>The list may be far from the menu it was asked for in: the keyboard, and with it the page, goes there.</summary>
    private void CheckTitles(FolderPairRow row)
    {
        _ = ViewModel.CheckTitlesAsync(row);
        AppDialogs.KeepFocus(() => ControlOf(this, row.Fixes) ?? AddButton);
    }

    private void TitlesClose_Click(object sender, RoutedEventArgs e)
    {
        if (AsksOf(sender) is not { } fixes) return;
        ViewModel.CloseTitles(fixes.Row);
        AppDialogs.KeepFocus(AddButton);
    }

    private async void AskTags_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ReviewRow video && ViewModel.Rows.FirstOrDefault(r => r.Asks.Rows.Any(a => a.Video == video)) is { } row)
            await TagsDialog.ShowAsync(this, ViewModel.EditTags(row, video));
    }

    /// <summary>A keyboard goes on with the video that took the answered one's place, then with the list's own link.</summary>
    private void KeepAt(FolderAskList asks, int index) => AppDialogs.KeepFocus(() =>
        (asks.Rows.Count > 0 ? ControlOf(this, asks.Rows[Math.Clamp(index, 0, asks.Rows.Count - 1)]) : null) ?? ControlOf(this, asks) ?? AddButton);

    private static Control? ControlOf(DependencyObject from, object tag)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++)
        {
            var child = VisualTreeHelper.GetChild(from, i);
            if (child is UIElement { Visibility: Visibility.Collapsed }) continue;
            if (child is ButtonBase { IsEnabled: true } button && ReferenceEquals(button.Tag, tag)) return button;
            if (ControlOf(child, tag) is { } found) return found;
        }
        return null;
    }

    // ------------------------------------------------------------ Dialogs

    /// <returns>It was saved</returns>
    private async Task<bool> EditAsync(FolderPairForm form)
    {
        var saved = false;
        await AppDialogs.ShowAsync(root =>
        {
            var field = new FolderPairField(form, root);
            var dialog = new ContentDialog
            {
                Title = Loc.PopupLine(Loc.Get(form.IsNew ? "Folders_AddTitle" : "Folders_EditTitle")),
                Content = field.Scroller,
                PrimaryButtonText = Loc.PopupLine(Loc.Get(form.IsNew ? "Folders_AddStart" : "Folders_EditSave")),
                CloseButtonText = Loc.PopupLine(Loc.Get("Import_Cancel")),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = form.CanSave,
                FlowDirection = Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                XamlRoot = root,
            };
            dialog.Resources["ContentDialogMaxWidth"] = 660.0;
            DialogLook.Apply(dialog);
            var saving = false;
            void Enable() => dialog.IsPrimaryButtonEnabled = form.CanSave && !saving;
            form.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(form.CanSave)) Enable(); };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                // It stays open until the folder is saved, and says why when it is not
                args.Cancel = true;
                if (saving) return;
                saving = true;
                Enable();
                saved = await form.SaveAsync();
                saving = false;
                Enable();
                if (saved) dialog.Hide();
            };
            return dialog;
        }, DialogKind.Question, XamlRoot);
        if (saved) ViewModel.Refresh();
        return saved;
    }

    /// <summary>Removing it only ends the uploads; what waits in the queue is asked about, and taken out unless said otherwise.</summary>
    private async Task RemoveAsync(FolderPairRow row)
    {
        var waiting = ViewModel.InQueue(row);
        var finish = new RadioButton { Content = Line("Folders_RemoveFinish"), GroupName = "folder-remove" };
        var answer = await AppDialogs.ShowAsync(root =>
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new RightToLeftText { Text = row.Channel, TextStyle = (Style)Application.Current.Resources["ToolsLabel"] });
            panel.Children.Add(new PathText { Path = row.Folder });
            panel.Children.Add(Line("Folders_RemoveStays"));
            if (waiting > 0)
            {
                var label = new TextBlock { Text = Loc.PopupLine(Loc.Format("Folders_RemoveQueueLabel", waiting)), Style = (Style)Application.Current.Resources["ToolsLabel"], Margin = new Thickness(0, 8, 0, 0) };
                panel.Children.Add(label);
                var takeOut = new RadioButton { Content = Line("Folders_RemoveTakeOut"), GroupName = "folder-remove", IsChecked = true };
                AutomationProperties.SetName(takeOut, Loc.Get("Folders_RemoveTakeOut"));
                AutomationProperties.SetName(finish, Loc.Get("Folders_RemoveFinish"));
                panel.Children.Add(takeOut);
                panel.Children.Add(finish);
            }
            var dialog = new ContentDialog
            {
                Title = Loc.PopupLine(Loc.Get("Folders_RemoveTitle")),
                Content = panel,
                PrimaryButtonText = Loc.PopupLine(Loc.Get("Folders_RemoveConfirm")),
                CloseButtonText = Loc.PopupLine(Loc.Get("Import_Cancel")),
                DefaultButton = ContentDialogButton.Close,
                FlowDirection = Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                XamlRoot = root,
            };
            DialogLook.Apply(dialog, danger: true);
            return dialog;
        }, DialogKind.Question, XamlRoot);
        if (answer != ContentDialogResult.Primary) return;
        await ViewModel.RemoveAsync(row, finish.IsChecked == true);
        AppDialogs.KeepFocus(AddButton);

        static TextBlock Line(string key) => new() { Text = Loc.PopupLine(Loc.KeepLastWords(Loc.Get(key))), TextWrapping = TextWrapping.Wrap };
    }

    // ------------------------------------------------------------ Review frames

    /// <summary>Frames (<c>TOOLS_DEMO_FOLDERS_OPEN=add|add-filled|add-overlap|edit|remove|menu|files|asks|asks-all|titles|end</c>) of what is opened from the page; demo only.</summary>
    private async Task OpenDemoAsync()
    {
        if (!ImportWorkspace.Current.IsDemo || Environment.GetEnvironmentVariable("TOOLS_DEMO_FOLDERS_OPEN") is not { Length: > 0 } open) return;
        await Task.Delay(1000);
        var row = ViewModel.Rows.FirstOrDefault();
        switch (open)
        {
            case "add": await EditAsync(ViewModel.NewForm()); break;
            case "add-filled" or "add-overlap":
                var form = ViewModel.NewForm();
                form.Channel = DemoImport.Channels[1];
                form.Folder = open == "add-filled" ? DemoFolders.NewFolder : DemoFolders.FolderInside;
                await EditAsync(form);
                break;
            case "edit" when row is not null:
                var edit = ViewModel.NewForm(row);
                edit.Channel = DemoImport.Channels[2];
                await EditAsync(edit);
                break;
            case "remove" when row is not null: await RemoveAsync(row); break;
            case "menu" when row is not null: MenuOf(row).ShowAt(MoreOf(this) ?? AllMoreButton); break;
            case "files" when row is not null: ViewModel.ToggleFiles(row); break;
            case "asks" when row is not null:
                ViewModel.ToggleAsks(row);
                await Task.Delay(800);
                if (ControlOf(this, row.Asks) is { } link) PageScroll.ChangeView(null, link.TransformToVisual(PageContent).TransformPoint(default).Y - 90, null, true);
                break;
            case "titles" when row is not null:
                await ViewModel.CheckTitlesAsync(row);
                await Task.Delay(1500);
                if (ControlOf(this, row.Fixes) is { } close) PageScroll.ChangeView(null, close.TransformToVisual(PageContent).TransformPoint(default).Y - 130, null, true);
                break;
            case "asks-all" when row is not null:
                ViewModel.ToggleAsks(row);
                await Task.Delay(800);
                await ConfirmDialog.AskAsync(ChannelFoldersViewModel.UploadAllRequest(row.Asks), XamlRoot);
                break;
            case "end": PageScroll.ChangeView(null, PageScroll.ScrollableHeight, null, true); break;
        }

        static FrameworkElement? MoreOf(DependencyObject from)
        {
            if (from is HyperlinkButton { Name: "MoreButton" } more) return more;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++)
                if (MoreOf(VisualTreeHelper.GetChild(from, i)) is { } found) return found;
            return null;
        }
    }
}
