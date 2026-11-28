using AlUmmahNow.VisualImporterUno.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Shown in place of a page's content while the folder scanner isn't reachable, with the way to turn it on.
/// Pages bind their content to <see cref="IsConnected"/> and refresh on <see cref="Connected"/>.
/// </summary>
public sealed partial class ScannerOfflineCard : UserControl
{
    public static readonly DependencyProperty IsConnectedProperty =
        DependencyProperty.Register(nameof(IsConnected), typeof(bool), typeof(ScannerOfflineCard), new PropertyMetadata(false));

    private readonly FileScanSignalRClient _client;
    private readonly DispatcherQueue _dispatcher;

    public ScannerOfflineCard()
    {
        InitializeComponent();
        _client = App.GetService<FileScanSignalRClient>();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Loaded += OnLoaded;
        Unloaded += (_, _) => _client.ServiceStatusChanged -= OnStatusChanged;
        Apply();
    }

    /// <summary>The scanner is reachable; the card hides itself</summary>
    public bool IsConnected
    {
        get => (bool)GetValue(IsConnectedProperty);
        private set => SetValue(IsConnectedProperty, value);
    }

    /// <summary>The scanner became reachable after the page opened</summary>
    public event EventHandler? Connected;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _client.ServiceStatusChanged += OnStatusChanged;
        Apply();
    }

    private void OnStatusChanged(object? sender, ServiceStatusEventArgs e) =>
        _dispatcher.TryEnqueue(Apply);

    private void Apply()
    {
        var wasConnected = IsConnected;
        IsConnected = _client.IsConnected;
        Visibility = IsConnected ? Visibility.Collapsed : Visibility.Visible;
        if (IsConnected)
        {
            if (!wasConnected) Connected?.Invoke(this, EventArgs.Empty);
            return;
        }

        var status = _client.GetServiceStatus();
        var (title, detail, glyph, brushKey) = status switch
        {
            ServiceStatus.Starting => ("Scanner_StartingTitle", "Scanner_StartingDetail", "\uE895", "FanousAccentBrush"),
            ServiceStatus.Reconnecting => ("Scanner_ConnectionReconnecting", null, "\uE895", "FanousAccentBrush"),
            ServiceStatus.NotAvailable => ("Scanner_FailedTitle", _client.FailureReason ?? "Scanner_ReasonConnection", "\uE7BA", "FanousErrorTextBrush"),
            _ => ("Scanner_OffTitle", "Offline_Detail", "\uE7E8", "FanousTextSecondaryBrush"),
        };
        var tone = (Brush)Application.Current.Resources[brushKey];
        StatusIcon.Glyph = glyph;
        StatusIcon.Foreground = tone;
        var failed = status == ServiceStatus.NotAvailable;
        if (failed)
        {
            Card.BorderBrush = tone;
            Title.Foreground = tone;
        }
        else
        {
            Card.ClearValue(Border.BorderBrushProperty);
            Title.ClearValue(TextBlock.ForegroundProperty);
        }
        Title.Text = Loc.Get(title);
        Detail.Text = detail is null ? "" : Loc.Get(detail);
        if (status == ServiceStatus.Reconnecting && Loc.IsArabic && DemoDialogs.Name == "scanner-arabic-marks")
            Detail.Text = "جارٍ التَّحَقُّق، ثوانٍ، مُتَوَقَّع، مُتَوَقِّع، تلقائيًا، فَحْصٌ مُكْتَمِلٌ";
        Detail.Visibility = Detail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var off = status == ServiceStatus.Stopped;
        var retry = failed && detail != "Scanner_ReasonMissing";
        OpenButton.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = off || retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await _client.EnableAsync();

    private void OpenScanner_Click(object sender, RoutedEventArgs e) =>
        (App.Current.MainWindow as MainWindow)?.NavigateToServiceStatusView();
}
