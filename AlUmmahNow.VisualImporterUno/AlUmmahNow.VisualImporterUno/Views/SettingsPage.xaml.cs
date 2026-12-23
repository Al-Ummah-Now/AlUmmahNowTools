using AlUmmahNow.ToolsCore.Updates;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using AlUmmahNow.VisualImporterUno.Widgets;
using AlUmmahNow.ToolsCore.Widgets;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AlUmmahNow.VisualImporterUno.Views
{
    /// <summary>How Tools reaches the folder scanner, whether it starts it, and notifications.</summary>
    public sealed partial class SettingsPage : Page
    {
        public SettingsViewModel ViewModel { get; }

        public SettingsPage()
        {
            ViewModel = App.GetService<SettingsViewModel>();
            InitializeComponent();
            Loaded += (_, _) => ConnectUpdates();
            Loaded += (_, _) => ConnectWidgets();
            Unloaded += (_, _) => DisconnectWidgets();
            Loaded += (_, _) => OpenDemo();
            Unloaded += (_, _) => DisconnectUpdates();
            ShowDiagnostics();
            DemoDialogs.OnLoaded(this, "reset", ResetAsync);
        }

        private void ShowDiagnostics()
        {
            DiagnosticsAuto.Header = Loc.Get("Settings_DiagnosticsAuto");
            DiagnosticsAuto.IsOn = ShellState.Current.BrandPreferences.SendDiagnosticLogs;
            HardwareEncoding.Header = Loc.Get("Settings_HardwareEncoding");
            HardwareEncoding.IsOn = ShellState.Current.BrandPreferences.HardwareEncoding;
        }

        /// <summary>
        /// Review frames (<c>TOOLS_DEMO_SETTINGS=encoding|encoding-on|widgets|widgets-open</c>): the Encoding card at the top, its switch as saved or on
        /// (the demo saves nothing), or the card of the desktop widgets, its list closed or open.
        /// </summary>
        private void OpenDemo()
        {
            if (ShellState.Current.Demo is null) return;
            var open = Environment.GetEnvironmentVariable("TOOLS_DEMO_SETTINGS");
            if (open is not ("encoding" or "encoding-on" or "widgets" or "widgets-open")) return;
            if (open == "encoding-on") HardwareEncoding.IsOn = true;
            PageContent.Padding = new Thickness(PageContent.Padding.Left, PageContent.Padding.Top, PageContent.Padding.Right, 4000);
            // Again when the window is given its size for the picture
            PageScroll.SizeChanged += (_, _) => ToCard();
            ToCard();

            void ToCard() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var top = (open is "widgets" or "widgets-open" ? WidgetsCard : EncodingCard).TransformToVisual(PageContent).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                PageScroll.ChangeView(null, Math.Max(0, top - 8), null, true);
                if (open == "widgets-open") DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => WidgetsPace.IsDropDownOpen = true);
            });
        }

        // ---- Desktop widgets ----

        private bool _showingPace;

        private void ConnectWidgets()
        {
            if (!WidgetService.PageShown || WidgetService.Current is not { } widgets) return;
            WidgetsCard.Visibility = Visibility.Visible;
            WidgetsTitle.Text = Loc.Get("Widgets_PaceTitle");
            WidgetsHint.Text = Loc.KeepLastWords(Loc.Get("Widgets_PaceHint"));
            WidgetsLink.Content = Loc.Get("Widgets_PageLink");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WidgetsPace, WidgetsTitle.Text);
            _showingPace = true;
            // A list opens outside the page and doesn't take its direction from it (see SuggestionsUnderBox)
            var flow = Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            WidgetsPace.ItemsSource = Enum.GetValues<WidgetPace>().Select(p => new ComboBoxItem { Content = Loc.Get("Widgets_Pace_" + p), FlowDirection = flow }).ToList();
            _showingPace = false;
            widgets.Changed += WidgetsChanged;
            ShowPace();
        }

        private void DisconnectWidgets()
        {
            if (WidgetService.Current is { } widgets) widgets.Changed -= WidgetsChanged;
        }

        // Also changed from a widget's own menu and from the tray
        private void WidgetsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowPace);

        private void ShowPace()
        {
            if (WidgetService.Current is not { } widgets) return;
            var pace = widgets.Read(b => b.Pace);
            _showingPace = true;
            if (WidgetsPace.SelectedIndex != (int)pace) WidgetsPace.SelectedIndex = (int)pace;
            _showingPace = false;
            WidgetsPaceAbout.Text = Loc.KeepLastWords(Loc.Get("Widgets_PaceAbout_" + pace));
        }

        private void WidgetsPace_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_showingPace && WidgetsPace.SelectedIndex >= 0) WidgetService.Current?.SetPace((WidgetPace)WidgetsPace.SelectedIndex);
        }

        private void WidgetsLink_Click(object sender, RoutedEventArgs e) => WidgetService.Current?.OpenPage(widgets: true);

        private void HardwareEncoding_Toggled(object sender, RoutedEventArgs e)
        {
            if (ShellState.Current.BrandPreferences.HardwareEncoding != HardwareEncoding.IsOn)
                ShellState.Current.SetHardwareEncoding(HardwareEncoding.IsOn);
        }

        private void DiagnosticsAuto_Toggled(object sender, RoutedEventArgs e)
        {
            if (ShellState.Current.BrandPreferences.SendDiagnosticLogs != DiagnosticsAuto.IsOn)
                ShellState.Current.SetSendDiagnosticLogs(DiagnosticsAuto.IsOn);
        }

        private UpdateService? _updates;
        private AlUmmahNow.ToolsCore.Import.ImportQueue? _queue;
        private int _queueBusy;
        private bool _rendering;
        private bool _restarting;

        private void ConnectUpdates()
        {
            if (_updates is not null || AppUpdates.Service is not { } updates) return;
            _updates = updates;
            _updates.Changed += UpdateChanged;
            _queue = ImportWorkspace.IfStarted?.Queue;
            _queueBusy = AppUpdates.IsBusy() ? 1 : 0;
            if (_queue is not null) _queue.Changed += QueueChanged;
            RenderUpdates();
        }

        private void DisconnectUpdates()
        {
            if (_updates is not null) _updates.Changed -= UpdateChanged;
            if (_queue is not null) _queue.Changed -= QueueChanged;
            _updates = null;
            _queue = null;
        }

        private void UpdateChanged(UpdateView _) => DispatcherQueue.TryEnqueue(RenderUpdates);
        private void QueueChanged(string? _)
        {
            var busy = AppUpdates.IsBusy() ? 1 : 0;
            if (System.Threading.Interlocked.Exchange(ref _queueBusy, busy) != busy) DispatcherQueue.TryEnqueue(RenderUpdates);
        }

        private void RenderUpdates()
        {
            if (_updates is not { } updates) return;
            var view = updates.SettingsView;
            var busy = AppUpdates.IsBusy();
            var downloading = view.Stage == UpdateStage.Downloading;
            var ready = view.Stage == UpdateStage.Ready;
            var available = view.Stage == UpdateStage.Available;
            _rendering = true;
            UpdatesTitle.Text = Loc.Get("Update_SettingsTitle");
            UpdatesVersionLabel.Text = Loc.Get("Update_SettingsVersionLabel");
            UpdatesVersion.Text = Loc.ExactVersion(updates.InstalledVersion);
            if (updates.LastChecked is { } at)
            {
                var (date, time, period, zone, offset) = Loc.WhenPartsWithZone(at.LocalDateTime);
                UpdatesLastChecked.Text = Loc.Format("Update_SettingsLastChecked", date);
                UpdatesCheckTime.Text = time;
                UpdatesCheckPeriod.Text = period;
                UpdatesCheckZone.Text = zone;
                UpdatesCheckOffset.Text = offset;
            }
            else
            {
                UpdatesLastChecked.Text = Loc.Get("Update_SettingsNeverChecked");
                UpdatesCheckTime.Text = UpdatesCheckPeriod.Text = UpdatesCheckZone.Text = UpdatesCheckOffset.Text = string.Empty;
            }
            UpdatesCheckPeriod.Visibility = Visible(UpdatesCheckPeriod.Text.Length > 0);
            UpdatesCheckOffset.Visibility = Visible(UpdatesCheckOffset.Text.Length > 0);
            UpdatesAuto.Visibility = UpdatesAutoHint.Visibility = Visible(updates.CanSelfUpdate);
            UpdatesAuto.Header = Loc.Get("Update_SettingsAuto");
            UpdatesAuto.OnContent = Loc.Get("Update_SettingsOn");
            UpdatesAuto.OffContent = Loc.Get("Update_SettingsOff");
            UpdatesAuto.IsOn = updates.AutoInstall;
            UpdatesAutoHint.Text = Loc.Get("Update_SettingsAutoHint");
            UpdatesCheckNow.Content = Loc.Get(updates.Failure is null ? "Update_SettingsCheckNow" : "Update_SettingsRetry");
            UpdatesCheckNow.IsEnabled = !updates.IsChecking && !downloading && !_restarting;
            var status = updates.Failure is { } failure ? Loc.Get(failure switch
            {
                UpdateFailure.Disabled => "Update_SettingsDisabled",
                UpdateFailure.Offline => "Update_SettingsOffline",
                UpdateFailure.Verification => "Update_SettingsVerification",
                UpdateFailure.Storage => "Update_SettingsStorage",
                _ => "Update_SettingsServer",
            }) : view.Stage switch
            {
                UpdateStage.Downloading => Loc.Get("Update_SettingsDownloading").Replace("{1}", Loc.Percent((view.Progress ?? 0) * 100)),
                _ when updates.IsChecking => Loc.Get("Update_SettingsChecking"),
                UpdateStage.Available or UpdateStage.Forced => Loc.Get("Update_SettingsAvailable"),
                UpdateStage.Ready when busy => Loc.Get("Update_SettingsBusy"),
                UpdateStage.Ready when updates.OtherCopyRunning => Loc.Get("Update_ReadyOtherCopy"),
                UpdateStage.Ready => Loc.Get("Update_SettingsReady"),
                UpdateStage.RequiredSoon => Loc.Get("Update_RequiredSoon"),
                _ when updates.IsUpToDate => Loc.Get("Update_SettingsUpToDate"),
                _ when updates.CheckedSuccessfully => Loc.Get("Update_SettingsNoOffer"),
                _ => string.Empty,
            };
            var parts = status.Split("{0}", 2, StringSplitOptions.TrimEntries);
            var hasVersion = parts.Length == 2;
            UpdatesStatus.Text = parts[0];
            Grid.SetColumnSpan(UpdatesStatus, hasVersion ? 1 : 3);
            UpdatesStatusVersion.Text = hasVersion ? Loc.ExactVersion(view.Version ?? updates.InstalledVersion) : string.Empty;
            UpdatesStatusDetail.Text = hasVersion ? parts[1] : string.Empty;
            UpdatesAction.Content = Loc.Get(ready ? "Update_RestartNow" : view.DownloadOnly ? "Update_Download" : "Update_SettingsUpdateNow");
            UpdatesAction.Visibility = Visible(!updates.IsChecking && (available || ready));
            UpdatesAction.IsEnabled = !_restarting && (!ready || (!busy && !updates.OtherCopyRunning));
            UpdatesPauseRestart.Content = Loc.Get("Update_SettingsPauseRestart");
            UpdatesPauseRestart.Visibility = Visible(ready && busy);
            UpdatesPauseRestart.IsEnabled = ready && busy && !_restarting && !updates.IsChecking && !updates.OtherCopyRunning;
            UpdatesNotes.Content = Loc.Get("Update_WhatsNew");
            UpdatesNotes.Visibility = Visible(available && (Loc.IsArabic ? view.NotesAr : view.NotesEn) is { Length: > 0 });
            _rendering = false;
        }

        private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

        private void UpdatesAuto_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_rendering && _updates is { } updates && updates.AutoInstall != UpdatesAuto.IsOn)
                updates.AutoInstall = UpdatesAuto.IsOn;
        }

        private async void UpdatesCheckNow_Click(object sender, RoutedEventArgs e)
        {
            if (_updates is { } updates) await updates.CheckNowAsync();
        }

        private async void UpdatesAction_Click(object sender, RoutedEventArgs e)
        {
            if (_updates is not { } updates) return;
            if (updates.SettingsView.Stage == UpdateStage.Ready) await RestartAsync(pause: false);
            else if (await updates.UpdateNowAsync() is { } url)
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
        }

        private async void UpdatesPauseRestart_Click(object sender, RoutedEventArgs e) => await RestartAsync(pause: true);

        private async System.Threading.Tasks.Task RestartAsync(bool pause)
        {
            if (_updates is not { } updates || _restarting) return;
            _restarting = true;
            RenderUpdates();
            try
            {
                if (pause && ImportWorkspace.IfStarted is { } workspace)
                {
                    workspace.Queue.PauseAll();
                    var until = System.Diagnostics.Stopwatch.StartNew();
                    while (AppUpdates.IsBusy() && until.Elapsed < AlUmmahNow.ToolsCore.Import.ImportQueue.StepStopGrace)
                        await System.Threading.Tasks.Task.Delay(100);
                }
                await updates.RestartNowAsync();
            }
            finally
            {
                _restarting = false;
                RenderUpdates();
            }
        }

        private async void UpdatesNotes_Click(object sender, RoutedEventArgs e)
        {
            if (_updates is { } updates) await UpdateBar.ShowNotesAsync(updates.SettingsView, XamlRoot);
        }

        private async void TestConnectionButton_Click(object sender, RoutedEventArgs e) => await ViewModel.TestConnectionAsync();

        private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ShowStatus(await ViewModel.SaveSettingsAsync() ? Loc.Get("Settings_Saved") : Loc.Get("Settings_SaveFailed"));
            }
            catch (Exception ex)
            {
                ShowStatus(Loc.GetWithDetail("Settings_SaveFailed", ex.Message));
            }
        }

        private async void ResetDefaultsButton_Click(object sender, RoutedEventArgs e) => await ResetAsync();

        internal async System.Threading.Tasks.Task ResetAsync()
        {
            if (!await ConfirmDialog.AskAsync(new ConfirmRequest(Loc.Get("Settings_ResetTitle"), [Loc.Get("Settings_ResetBody"), Loc.Get("Settings_ResetBody2")], Loc.Get("Settings_ResetConfirm")), XamlRoot)) return;
            ViewModel.ResetToDefaults();
            ShowStatus(Loc.Get("Settings_ResetDone"));
        }

        private async void BrowseServiceButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker { ViewMode = PickerViewMode.List, SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add(OperatingSystem.IsWindows() ? ".exe" : "*");
                if (App.Current.MainWindow is not { } window) return;
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
                var file = await picker.PickSingleFileAsync();
                if (file != null) ViewModel.ServiceExecutablePath = file.Path;
            }
            catch (Exception ex)
            {
                ShowStatus(Loc.GetWithDetail("Settings_BrowseFailed", ex.Message));
            }
        }

        private void ShowStatus(string text)
        {
            SaveStatus.Text = text;
            SaveStatus.Visibility = Visibility.Visible;
        }
    }
}
