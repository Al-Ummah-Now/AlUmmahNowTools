using AlUmmahNow.VisualImporterUno.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
        var (title, detail) = status switch
        {
            ServiceStatus.Starting => ("Scanner_StartingTitle", "Scanner_StartingDetail"),
            ServiceStatus.Reconnecting => ("Scanner_ConnectionReconnecting", null),
            ServiceStatus.NotAvailable => ("Scanner_FailedTitle", _client.FailureReason ?? "Scanner_ReasonConnection"),
            _ => ("Offline_Title", "Offline_Detail"),
        };
        Title.Text = Loc.Get(title);
        Detail.Text = detail is null ? "" : Loc.Get(detail);
        Detail.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        OpenButton.Visibility = status == ServiceStatus.Stopped ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = status == ServiceStatus.NotAvailable ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = status is ServiceStatus.Stopped or ServiceStatus.NotAvailable ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await _client.EnableAsync();

    private void OpenScanner_Click(object sender, RoutedEventArgs e) =>
        (App.Current.MainWindow as MainWindow)?.NavigateToServiceStatusView();
}
