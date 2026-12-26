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
            SocialSources,
            WatchManagement,
            ApprovalWorkflow,
            Analytics,
            Widgets,
            ServiceStatus,
            Settings,
            FFmpegSettings
        }

        private static readonly (ViewState View, Type Page, string Key)[] Pages =
        {
            (ViewState.Dashboard, typeof(DashboardView), "Dashboard"),
            (ViewState.Import, typeof(ImportView), "Import"),
            (ViewState.SocialSources, typeof(SocialSourcesPage), "SocialSources"),
            (ViewState.WatchManagement, typeof(WatchManagementPage), "WatchManagement"),
            (ViewState.ApprovalWorkflow, typeof(ApprovalWorkflowPage), "ApprovalWorkflow"),
            (ViewState.Analytics, typeof(AnalyticsDashboardPage), "Analytics"),
            (ViewState.Widgets, typeof(WidgetsPage), "Widgets"),
            (ViewState.ServiceStatus, typeof(ServiceStatusPage), "ServiceStatus"),
            (ViewState.Settings, typeof(SettingsPage), "Settings"),
            (ViewState.FFmpegSettings, typeof(FFmpegSettingsPage), "FFmpegSettings"),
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
            // Social sources are managed by super admins only (wiki TOOLS-ADMIN TA-13): nobody else sees the page in the menu
            SocialSourcesItem.Visibility = ShellState.Current?.Session.Profile?.Can(ViewModels.SocialSourcesViewModel.Permission) == true ? Visibility.Visible : Visibility.Collapsed;
            WidgetsItem.Visibility = Widgets.WidgetService.PageShown ? Visibility.Visible : Visibility.Collapsed;
            var start = Pages.FirstOrDefault(p => string.Equals(p.Key, startPage, StringComparison.OrdinalIgnoreCase));
            Select(start.Page == null ? ViewState.Dashboard : start.View);
            DemoSuggest.Start(ContentFrame, DispatcherQueue);
            DemoFocus.Start(this);
        }

        public ViewState CurrentView => _currentView;

        public void NavigateToImportView() => Select(ViewState.Import);
        public void NavigateToDashboardView() => Select(ViewState.Dashboard);
        public void NavigateToSettingsView() => Select(ViewState.Settings);
        public void NavigateToWatchManagementView() => Select(ViewState.WatchManagement);
        public void NavigateToApprovalWorkflowView() => Select(ViewState.ApprovalWorkflow);
        public void NavigateToAnalyticsView() => Select(ViewState.Analytics);
        public void NavigateToWidgets() => Select(ViewState.Widgets);
        public void NavigateToServiceStatusView() => Select(ViewState.ServiceStatus);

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
            if (ContentFrame.CurrentSourcePageType == page.Page) return;
            try
            {
                ContentFrame.Navigate(page.Page);
                // A page that opens with a text box first (Settings) would otherwise open mid-edit, caret blinking;
                // focus stays with the menu item that opened it
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (XamlRoot != null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox or PasswordBox)
                        (NavView.SelectedItem as NavigationViewItem)?.Focus(FocusState.Programmatic);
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
                ToolTipService.SetToolTip(item, collapsed && item.Content is string label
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

        /// <summary>Shows a scan's progress in the strip under the pages.</summary>
        public void UpdateScanProgress(double progressPercentage, string currentOperation, int processedFiles, int totalFiles, int filesFound) =>
            ShowProgress(progressPercentage, Loc.Format("Progress_Scanning", processedFiles, totalFiles, filesFound));

        /// <summary>Shows an import's progress in the strip under the pages.</summary>
        public void UpdateOperationProgress(double globalProgress, double localProgress, string operation, int processedFiles, int totalFiles, string currentItem) =>
            ShowProgress(globalProgress, string.IsNullOrEmpty(currentItem)
                ? Loc.Format("Progress_Importing", processedFiles, totalFiles)
                : Loc.Format("Progress_ImportingItem", processedFiles, totalFiles, currentItem));

        private void ShowProgress(double percent, string text)
        {
            if (_isClosing) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                var running = percent < 100;
                ProgressStrip.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                ProgressText.Text = text;
                ProgressValue.Value = percent;
            });
        }

        public void Dispose()
        {
            _isClosing = true;
            if (_paneChanged is { } callback) NavView.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, callback);
        }
    }
}
