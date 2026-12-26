using AlUmmahNow.ToolsCore.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Below the minimum version, with an update to install (wiki AUN-APP-UPDATES §3.7, §12): the whole window, the app
/// icon, "This version is no longer supported", the admin's message, the running and required versions, Update (or
/// Download) and Quit. No close button. Once the update is ready it says which imports are running, and pauses them before it
/// restarts (<see cref="ForcedUpdateState"/>).
/// </summary>
public sealed partial class ForcedUpdateView : UserControl
{
    private readonly UpdateService _service;
    private readonly TextBlock _installedVersion = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBlock _requiredVersion = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 480 };
    private readonly Button _update = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _quit = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 480 };
    private readonly TextBlock _heading = new() { TextWrapping = TextWrapping.Wrap };
    private readonly (Grid Row, TextBlock Title, TextBlock Status)[] _files = Enumerable.Range(0, ForcedUpdateState.Shown).Select(_ => FileRow()).ToArray();
    private readonly TextBlock _more = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _running;
    // The queue tells of every percent of every file, and may start after this screen: looked at twice a second instead
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _queueLook;
    private PausedRestartResult? _last;

    public ForcedUpdateView(UpdateService service)
    {
        _service = service;
        _update.Style = (Style)Application.Current.Resources["ToolsPrimaryButton"];
        _quit.Style = (Style)Application.Current.Resources["ToolsSecondaryButton"];
        _quit.Content = Loc.Get("Update_Quit");
        _quit.Click += (_, _) => _ = AppQuit.RequestQuitAsync("forced update screen");
        _update.Click += async (_, _) =>
        {
            if (_service.View.Stage == UpdateStage.Ready)
            {
                // As the button says, even if the last import ends or one starts just now
                await RestartAsync(_pauses);
                return;
            }
            var url = await _service.UpdateNowAsync();
            if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps) await Windows.System.Launcher.LaunchUriAsync(uri);
        };
        var title = new TextBlock { Text = Loc.Get("Update_ForcedTitle"), Style = (Style)Application.Current.Resources["ToolsCardTitle"], TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        var icon = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new ImageBrush { ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/Images/staff_mark.png")), Stretch = Stretch.UniformToFill },
        };
        var buttons = new StackPanel { Spacing = 10, Width = 280, HorizontalAlignment = HorizontalAlignment.Center, Children = { _update, _quit } };
        var versions = new StackPanel { Spacing = 6, Children =
        {
            VersionLine("Update_SettingsVersionLabel", _installedVersion),
            VersionLine("Update_ForcedRequiredVersion", _requiredVersion),
        } };
        _status.Style = _more.Style = (Style)Application.Current.Resources["ToolsMuted"];
        _heading.Style = (Style)Application.Current.Resources["ToolsLabel"];
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        var list = new StackPanel { Spacing = 8, Children = { _heading } };
        foreach (var file in _files) list.Children.Add(file.Row);
        list.Children.Add(_more);
        _running = new Border { Style = (Style)Application.Current.Resources["ToolsInsetCard"], Width = 480, HorizontalAlignment = HorizontalAlignment.Center, Child = list };
        var panel = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24), Children = { icon, title, versions, _message, _running, _progress, _status, buttons } };
        // The page background through {ThemeResource}, so the screen follows Light and Dark
        var root = UpdateBar.Themed<Grid>("<Grid Background=\"{ThemeResource FanousBackgroundBrush}\" />");
        root.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        _queueLook = DispatcherQueue.CreateTimer();
        _queueLook.Interval = TimeSpan.FromMilliseconds(500);
        _queueLook.Tick += (_, _) => RenderWork();
        Unloaded += (_, _) => _queueLook.Stop();
        Loaded += (_, _) => Render(_service.View);
        _service.Changed += v => DispatcherQueue.TryEnqueue(() =>
        {
            _last = null;
            Render(v);
        });
        Visibility = Visibility.Collapsed;
        Render(_service.View);
    }

    private static StackPanel VersionLine(string label, TextBlock version) =>
        new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 4,
            Children = { new TextBlock { Text = Loc.Get(label) }, version },
        };

    private static (Grid, TextBlock, TextBlock) FileRow()
    {
        // A long title in full: this is where a person checks what stops
        var title = new TextBlock { Style = (Style)Application.Current.Resources["ToolsBody"], TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { Style = (Style)Application.Current.Resources["ToolsMuted"], TextWrapping = TextWrapping.NoWrap };
        Grid.SetColumn(status, 1);
        var row = new Grid { ColumnSpacing = 12, Children = { title, status } };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return (row, title, status);
    }

    private bool _pauses;

    private async Task RestartAsync(bool pause)
    {
        if (AppUpdates.Restart is not { } restart) return;
        _last = null;
        var run = restart.RunAsync(pause);
        RenderWork();
        var result = await run;
        _last = result;
        RenderWork();
        // It was off meanwhile, and the keyboard had left it
        if (result is not null and not PausedRestartResult.Restarting) _update.Focus(FocusState.Programmatic);
    }

    /// <summary>The imports that run and what the first button does: what changes while the screen is open.</summary>
    private void RenderWork()
    {
        var v = _service.View;
        var queue = ImportWorkspace.IfStarted?.Queue;
        var state = ForcedUpdateState.From(v, queue?.Items ?? [], AppUpdates.IsBusy(), queue?.AllPaused == true, AppUpdates.IsRestarting, _last);
        _pauses = state.Pauses;
        _update.Content = state.Action;
        _update.IsEnabled = state.ActionEnabled;
        _running.Visibility = state.Heading.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _heading.Text = state.Heading;
        for (var i = 0; i < _files.Length; i++)
        {
            var (row, title, status) = _files[i];
            row.Visibility = i < state.Files.Count ? Visibility.Visible : Visibility.Collapsed;
            (title.Text, status.Text) = i < state.Files.Count ? state.Files[i] : ("", "");
        }
        _more.Text = state.More;
        _more.Visibility = state.More.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The download has a measure; pausing has none, and the button and the line below it say so
        _progress.Visibility = v.Stage == UpdateStage.Downloading ? Visibility.Visible : Visibility.Collapsed;
        _status.Visibility = state.Status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_status.Text == state.Status) return;
        _status.Text = state.Status;
        if (state.Status.Length > 0) FrameworkElementAutomationPeer.FromElement(_status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Render(UpdateView v)
    {
        var forced = v.Stage == UpdateStage.Forced || (v.Required && v.Stage is UpdateStage.Downloading or UpdateStage.Ready);
        Visibility = forced ? Visibility.Visible : Visibility.Collapsed;
        if (!forced)
        {
            _queueLook.Stop();
            return;
        }
        FlowDirection = Loc.IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _installedVersion.Text = Loc.ExactVersion(_service.InstalledVersion);
        _requiredVersion.Text = Loc.ExactVersion(v.Version);
        var message = Loc.IsArabic ? v.MessageAr : v.MessageEn;
        _message.Text = message ?? string.Empty;
        _message.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        _progress.Value = (v.Progress ?? 0) * 100;
        RenderWork();
        if (IsLoaded) _queueLook.Start();
    }
}
