using AlUmmahNow.VisualImporterUno.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace AlUmmahNow.VisualImporterUno.Shell
{
    /// <summary>The app's pages behind the navigation, shown by the shell once the account is staff.</summary>
    public sealed partial class WorkspaceView : UserControl, IDisposable
    {
        public enum ViewState
        {
            Dashboard,
            Import,
            Queue,
            ChannelFolders,
            SocialSources,
            Widgets,
            Settings,
            FFmpegSettings,
            Guide
        }

        /// <summary>Each page by its key in links, and where the guide explains it.</summary>
        internal static readonly (ViewState View, Type Page, string Key, string? Help)[] Pages =
        {
            (ViewState.Dashboard, typeof(DashboardView), "Dashboard", "dashboard"),
            (ViewState.Import, typeof(ImportView), "Import", "import"),
            (ViewState.Queue, typeof(QueueView), "Queue", "queue"),
            (ViewState.ChannelFolders, typeof(ChannelFoldersPage), "ChannelFolders", "channel-folders"),
            (ViewState.SocialSources, typeof(SocialSourcesPage), "SocialSources", "social-sources"),
            (ViewState.Widgets, typeof(WidgetsPage), "Widgets", "widgets"),
            (ViewState.Settings, typeof(SettingsPage), "Settings", "in:settings"),
            (ViewState.FFmpegSettings, typeof(FFmpegSettingsPage), "FFmpegSettings", "video-tools"),
            (ViewState.Guide, typeof(GuidePage), AppLink.Guide, null),
        };

        private ViewState _currentView = ViewState.Dashboard;
        private bool _isClosing;
        private bool _settingPane;
        private long? _paneChanged;

        public WorkspaceView(string? startPage = null)
        {
            InitializeComponent();
            NavView.SizeChanged += (_, e) =>
            {
                if (_narrow == (e.NewSize.Width < NarrowWidth)) return;
                _narrow = !_narrow;
                ApplyPane(ShellState.Current.Preferences.NavigationCollapsed);
            };
            ApplyPane(ShellState.Current.Preferences.NavigationCollapsed);
            NavView.Loaded += (_, _) =>
            {
                // NavigationView may close its pane while it applies the template and initial selection.
                ApplyPane(ShellState.Current.Preferences.NavigationCollapsed);
                _paneChanged ??= NavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, PaneChanged);
                // A review frame of the menu open over the page of a narrow window
                if (Environment.GetEnvironmentVariable("TOOLS_DEMO") == "1" && Environment.GetEnvironmentVariable("TOOLS_DEMO_NAV") == "open")
                    _ = OpenForFrameAsync();
            };
            foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
                AutomationProperties.SetName(item, item.Content?.ToString() ?? "");
            FollowStopped();
            // Social sources are managed by super admins only (wiki TOOLS-ADMIN TA-13): nobody else sees the page in the menu
            SocialSourcesItem.Visibility = ShellState.Current?.Session.Profile?.Can(ViewModels.SocialSourcesViewModel.Permission) == true ? Visibility.Visible : Visibility.Collapsed;
            WidgetsItem.Visibility = Widgets.WidgetService.PageShown ? Visibility.Visible : Visibility.Collapsed;
            var start = Pages.FirstOrDefault(p => string.Equals(p.Key, startPage, StringComparison.OrdinalIgnoreCase));
            Select(start.Page == null ? ViewState.Dashboard : start.View);
            // Frames of one part of a page (TOOLS_DEMO_PART=EncodingCard), as a link shows it
            if (ShellState.Current.Demo is not null && Environment.GetEnvironmentVariable("TOOLS_DEMO_PART") is { Length: > 0 } part)
                Open(new AppLink(Pages.First(p => p.View == _currentView).Key, part));
            DemoSuggest.Start(ContentFrame, DispatcherQueue);
            DemoDropDown.Start(ContentFrame);
            DemoFocus.Start(this);
            DemoAway.Start(this, ContentFrame, Select);
        }

        private readonly ImportWorkspace _workspace = ImportWorkspace.Current;
        private readonly TextBlock _stoppedCount = new() { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        private ViewModels.Follower<int>? _stopped;
        private Border? _stoppedPill;
        private string _queueName = "";
        private int _stoppedNow;

        /// <summary>How many videos stopped, beside Queue in the menu, whatever page is open.</summary>
        private void FollowStopped()
        {
            _queueName = QueueItem.Content?.ToString() ?? "";
            _stoppedPill = new Border { Style = (Style)Application.Current.Resources["ToolsPill"], Padding = new Thickness(8, 1, 8, 1), Child = _stoppedCount, VerticalAlignment = VerticalAlignment.Center };
            QueueItem.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new TextBlock { Text = _queueName, VerticalAlignment = VerticalAlignment.Center }, _stoppedPill } };
            ActualThemeChanged += (_, _) => ShowStopped(_stoppedNow);
            _stopped = new(() => StoppedIn(_workspace.Queue), ShowStopped, show => DispatcherQueue.TryEnqueue(() => show()));
            _workspace.Queue.Changed += QueueChanged;
            ShowStopped(StoppedIn(_workspace.Queue));
        }

        private void QueueChanged(string? id) => _stopped?.Changed();

        internal static int StoppedIn(AlUmmahNow.ToolsCore.Import.ImportQueue queue) =>
            queue.Items.Count(i => i.Phase is AlUmmahNow.ToolsCore.Import.ItemPhase.Failed or AlUmmahNow.ToolsCore.Import.ItemPhase.NoVideo);

        private void ShowStopped(int stopped)
        {
            if (_isClosing || _stoppedPill is null) return;
            _stoppedNow = stopped;
            var alarm = (Brush)Application.Current.Resources["FanousErrorTextBrush"];
            (_stoppedCount.Text, _stoppedCount.Foreground, _stoppedPill.BorderBrush) = (Loc.Number(stopped), alarm, alarm);
            _stoppedPill.Visibility = stopped > 0 ? Visibility.Visible : Visibility.Collapsed;
            // All that is left of the entry in the narrow menu
            if (stopped > 0) QueueIcon.Foreground = alarm;
            else QueueIcon.ClearValue(IconElement.ForegroundProperty);
            AutomationProperties.SetName(QueueItem, QueueLabel);
            ShowPaneState();
        }

        private string QueueLabel => _stoppedNow == 0 ? _queueName : _queueName + ". " + Loc.Format("Queue_NeedsYouBadge", _stoppedNow);

        public ViewState CurrentView => _currentView;

        public void NavigateToImportView() => Select(ViewState.Import);
        public void NavigateToQueueView() => Select(ViewState.Queue);
        public void NavigateToDashboardView() => Select(ViewState.Dashboard);
        public void NavigateToSettingsView() => Select(ViewState.Settings);
        public void NavigateToChannelFoldersView() => Select(ViewState.ChannelFolders);
        public void NavigateToWidgets() => Select(ViewState.Widgets);

        /// <summary>The page, at the part the link names; false when this account or this computer doesn't have the page.</summary>
        internal bool Open(AppLink link)
        {
            if (_isClosing || !Has(link.Page)) return false;
            var asked = Pages.First(p => p.Key == link.Page);
            // To the part, not where the page was left
            if (link.Part is not null) ImportWorkspace.Current.Pages.SetPlace(asked.Page, 0);
            Select(asked.View);
            if (link.Part is not { } part) return true;
            if (ContentFrame.Content is Page page && page.GetType() == asked.Page) ShowPart(page, part);
            else ContentFrame.Navigated += OnNavigated;
            return true;

            void OnNavigated(object sender, NavigationEventArgs e)
            {
                ContentFrame.Navigated -= OnNavigated;
                if (e.Content is Page opened && opened.GetType() == asked.Page) ShowPart(opened, part);
            }
        }

        /// <summary>In the guide a part is a topic, on the other pages a card.</summary>
        private static void ShowPart(Page page, string part)
        {
            if (page is GuidePage guide) guide.Open(part);
            else PagePart.Show(page, part);
        }

        /// <summary>In the menu for this account and this computer.</summary>
        internal bool Has(string key) => NavView.MenuItems.OfType<NavigationViewItem>().Any(i => (string?)i.Tag == key && i.Visibility == Visibility.Visible);

        private void Select(ViewState view)
        {
            if (_isClosing) return;
            var key = Pages.First(p => p.View == view).Key;
            var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string?)i.Tag == key);
            if (item == null) return;
            if (ReferenceEquals(NavView.SelectedItem, item)) Show(view);
            else NavView.SelectedItem = item;
        }

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (_isClosing || args.SelectedItem is not NavigationViewItem item) return;
            var page = Pages.FirstOrDefault(p => p.Key == (string?)item.Tag);
            if (page.Page != null) Show(page.View);
        }

        private void Show(ViewState view)
        {
            var page = Pages.First(p => p.View == view);
            _currentView = view;
            PageTitle.Text = Loc.Get($"Page_{page.Key}_Title");
            PageSubtitle.Text = Loc.Get($"Page_{page.Key}_Subtitle");
            PageHelp.Visibility = page.Help is null ? Visibility.Collapsed : Visibility.Visible;
            if (page.Help is { } help) PageHelp.Topic = help;
            if (ContentFrame.CurrentSourcePageType == page.Page) return;
            try
            {
                ContentFrame.Navigate(page.Page);
                // A page that opens with a text box first would otherwise open mid-edit, caret blinking, and one with a help button with its tip out.
                // A paused upload's Resume goes when it is pressed, and would hand the keyboard, tip and all, to whatever is next;
                // focus stays with the menu item that opened it
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (XamlRoot != null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox or PasswordBox or HelpButton or HyperlinkButton { Tag: ViewModels.QueuePause })
                        QuietFocus.On(NavView.SelectedItem as NavigationViewItem);
                });
            }
            catch (Exception ex)
            {
                // A page that can't be built must not leave the workspace blank: the dashboard opens instead
                Serilog.Log.Error(ex, "Couldn't open the {Page} page", page.Key);
                if (view != ViewState.Dashboard) Select(ViewState.Dashboard);
            }
        }

        /// <summary>
        /// Under this width the open menu beside the page would leave the page too little: it opens over the page and closes
        /// once a page is chosen, and the choice made for a wide window is kept.
        /// </summary>
        internal const double NarrowWidth = 720;

        private bool _narrow;

        /// <summary>How the menu is shown: beside the page or over it, and whether it is open before anyone opens it.</summary>
        internal static (NavigationViewPaneDisplayMode Mode, bool Open) PaneFor(bool collapsed, bool narrow) =>
            collapsed || narrow ? (NavigationViewPaneDisplayMode.LeftCompact, false) : (NavigationViewPaneDisplayMode.Left, true);

        private async Task OpenForFrameAsync()
        {
            await Task.Delay(1500);
            NavView.IsPaneOpen = true;
        }

        private void PaneChanged(DependencyObject sender, DependencyProperty property)
        {
            if (_settingPane || _isClosing) return;
            if (_narrow)
            {
                ShowPaneState();
                return;
            }
            var collapsed = !NavView.IsPaneOpen;
            ApplyPane(collapsed);
            ShellState.Current.SetNavigationCollapsed(collapsed);
        }

        private void ApplyPane(bool collapsed)
        {
            _settingPane = true;
            try
            {
                (NavView.PaneDisplayMode, NavView.IsPaneOpen) = PaneFor(collapsed, _narrow);
            }
            finally
            {
                _settingPane = false;
            }
            ShowPaneState();
        }

        private void ShowPaneState()
        {
            var collapsed = !NavView.IsPaneOpen;
            foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            {
                ToolTipService.SetToolTip(item, collapsed && (ReferenceEquals(item, QueueItem) ? QueueLabel : item.Content as string) is { } label
                    ? new ToolTip { Content = Loc.PopupLine(label), FlowDirection = FlowDirection.LeftToRight }
                    : null);
            }
            UpdatePaneToggle();
        }

        private void UpdatePaneToggle()
        {
            if (FindPart<Button>(NavView, "TogglePaneButton") is not { } toggle) return;
            var (glyph, label) = PaneToggleAppearance(NavView.IsPaneOpen, Loc.IsArabic);
            // NavigationView supplies its animated hamburger inside the button template, separately from Content.
            if (FindPart<FontIcon>(toggle, "PaneDirectionIcon") is { } icon)
                icon.Glyph = glyph;
            else if (FindPart<AnimatedIcon>(toggle, "Icon") is { } animated &&
                     VisualTreeHelper.GetParent(animated) is Border iconSlot)
                iconSlot.Child = new FontIcon
                {
                    Name = "PaneDirectionIcon",
                    Glyph = glyph,
                    FontSize = 16,
                    FlowDirection = FlowDirection.LeftToRight,
                };
            AutomationProperties.SetName(toggle, label);
            ToolTipService.SetToolTip(toggle, new ToolTip { Content = Loc.PopupLine(label), FlowDirection = FlowDirection.LeftToRight });
        }

        private static T? FindPart<T>(DependencyObject element, string name) where T : FrameworkElement
        {
            if (element is T part && part.Name == name) return part;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                if (FindPart<T>(VisualTreeHelper.GetChild(element, index), name) is { } found) return found;
            return null;
        }

        internal static (string Glyph, string Label) PaneToggleAppearance(bool open, bool rightToLeft) =>
            (open != rightToLeft ? "\uE76B" : "\uE76C", Loc.Get(open ? "Nav_Collapse" : "Nav_Expand"));

        private void ContentFrame_NavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            System.Diagnostics.Debug.WriteLine($"Navigation failed: {e.Exception?.Message}");
            e.Handled = true;
            if (!_isClosing && PageOf(ViewState.Dashboard) != e.SourcePageType) Select(ViewState.Dashboard);
        }

        private static Type PageOf(ViewState state) => Pages.First(p => p.View == state).Page;

        public void Dispose()
        {
            _isClosing = true;
            _workspace.Queue.Changed -= QueueChanged;
            if (_paneChanged is { } callback) NavView.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, callback);
        }
    }
}
