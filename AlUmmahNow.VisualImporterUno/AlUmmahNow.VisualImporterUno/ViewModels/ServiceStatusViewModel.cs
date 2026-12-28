using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using AlUmmahNow.VisualImporterUno.Services;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.Data.Models.FileScanning;
using Microsoft.UI.Dispatching;
using Microsoft.Extensions.Logging;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>What the folder scanner (the local FileScan service) is doing, in the words staff see.</summary>
public enum ScannerState
{
    Off,
    Starting,
    Reconnecting,
    On,
    Failed,
}

/// <summary>
/// The local folder scanner: its state, the scans it is running, its activity and its problems. One instance serves the
/// dashboard, the Service status page and the workspace, so every view shows the same numbers. Every change to a bound
/// property or collection happens on the UI thread.
/// </summary>
public partial class ServiceStatusViewModel : ObservableObject, IDisposable
{
    private const int ActivityLimit = 200;

    public bool SpinnerMovesHere => BulkImportViewModel.SpinnersMove;

    private readonly FileScanSignalRClient _signalRClient;
    private readonly FileScanServiceManager _serviceManager;
    private readonly ILogger<ServiceStatusViewModel>? _logger;
    private readonly DispatcherQueue? _dispatcherQueue;
    private readonly System.Threading.Timer _metricsTimer;
    private bool _disposed;

    [ObservableProperty] private ServiceStatus _serviceStatus = ServiceStatus.NotAvailable;
    [ObservableProperty] private bool _isServiceManaged;

    [ObservableProperty] private ScannerState _scannerState = ScannerState.Off;
    [ObservableProperty] private string _scannerTitle = Loc.Get("Scanner_OffTitle");
    [ObservableProperty] private string _scannerDetail = Loc.Get("Scanner_OffDetail");
    [ObservableProperty] private string _scannerActionText = Loc.Get("Scanner_ActionTurnOn");
    [ObservableProperty] private bool _canRunScannerAction;
    /// <summary>A scanner Tools didn't start can't be turned off from here, so its card has no button.</summary>
    [ObservableProperty] private bool _showScannerAction = true;
    [ObservableProperty] private bool _isScannerBusy;
    [ObservableProperty] private bool _isScannerConnected;
    [ObservableProperty] private string _scannerStatusColor = "#FF8BA3AE";


    [ObservableProperty] private string _connectionText = Loc.Get("Scanner_ConnectionNone");
    [ObservableProperty] private string _processText = "–";
    [ObservableProperty] private string _uptimeText = "–";
    [ObservableProperty] private string _memoryText = "–";
    [ObservableProperty] private string _threadsText = "–";
    [ObservableProperty] private string _cpuText = "–";

    [ObservableProperty] private int _filesScanned;
    [ObservableProperty] private string _filesScannedText = Loc.Number(0);
    [ObservableProperty] private bool _hasActiveOperation;
    [ObservableProperty] private string _activeOperationsText = Loc.Number(0);
    [ObservableProperty] private int _problemCount;
    [ObservableProperty] private string _problemCountText = Loc.Number(0);
    [ObservableProperty] private bool _hasProblems;
    [ObservableProperty] private bool _hasActivity;

    /// <summary>Everything the scanner reported, newest first.</summary>
    public ObservableCollection<ActivityEntry> Activity { get; } = new();

    /// <summary>The problems among <see cref="Activity"/>, newest first.</summary>
    public ObservableCollection<ActivityEntry> Problems { get; } = new();

    /// <summary>The scans running now.</summary>
    public ObservableCollection<OperationInfo> OngoingOperations { get; } = new();

    public ServiceStatusViewModel(FileScanSignalRClient signalRClient, FileScanServiceManager serviceManager,
        ILogger<ServiceStatusViewModel>? logger = null)
    {
        _logger = logger;
        _signalRClient = signalRClient ?? throw new ArgumentNullException(nameof(signalRClient));
        _serviceManager = serviceManager ?? throw new ArgumentNullException(nameof(serviceManager));

        try
        {
            _dispatcherQueue = App.Current?.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"No dispatcher for the scanner view model: {ex.Message}");
        }

        _metricsTimer = new System.Threading.Timer(_ => UpdateMetrics(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        SubscribeToEvents();
        ApplyConnection();
        if (_signalRClient.IsConnected) _ = ReloadScansAsync();
    }

    private void SubscribeToEvents()
    {
        _signalRClient.ServiceStatusChanged += OnConnectionChanged;
        _signalRClient.ScanProgressReceived += OnScanProgress;
        _signalRClient.ScanStarted += OnScanStarted;
        _signalRClient.ScanCompleted += OnScanCompleted;
        _signalRClient.ScanFailed += OnScanFailed;
        _signalRClient.ScanCancelled += OnScanCancelled;
        _signalRClient.ErrorOccurred += OnConnectionError;
    }

    /// <summary>The scanner card's one button: turn on, turn off, or try again after a problem.</summary>
    [RelayCommand]
    private async Task ScannerActionAsync()
    {
        if (ScannerState is ScannerState.On or ScannerState.Reconnecting)
        {
            // Nothing is lost but the scans that run now
            if (OngoingOperations.Count > 0 && !await AskToStopAsync(OngoingOperations.Count)) return;
            await StopAsync();
        }
        else await StartAsync();
    }

    internal static Task<bool> AskToStopAsync(int scans) => ConfirmDialog.AskAsync(new ConfirmRequest(
        Loc.Get("Scanner_StopTitle"), [Loc.Format("Scanner_StopScans", scans), Loc.Get("Scanner_StopBody")], Loc.Get("Scanner_ActionTurnOff")));

    [RelayCommand]
    private Task RefreshStatusAsync() => ReloadScansAsync();

    private async Task ReloadScansAsync()
    {
        if (!_signalRClient.IsConnected) return;
        try
        {
            var sessions = await _signalRClient.GetAllSessionsAsync();
            OnUi(() =>
            {
                if (!_signalRClient.IsConnected) return;
                OngoingOperations.Clear();
                foreach (var scan in sessions.Where(s => s.Status is "InProgress" or "Pending"))
                {
                    OngoingOperations.Add(new OperationInfo { SessionId = scan.Id, ItemsProcessed = scan.FilesScanned, StartTime = scan.CreatedAt });
                }
                UpdateOperationCounts();
            });
        }
        catch (Exception ex)
        {
            if (_signalRClient.IsConnected) Problem("Problem_Refresh", ex.Message);
        }
    }

    [RelayCommand]
    private void ClearActivity() => OnUi(() =>
    {
        Activity.Clear();
        Problems.Clear();
        UpdateProblemCounts();
    });

    private Task StartAsync() => _signalRClient.EnableAsync();

    private async Task StopAsync()
    {
        if (await _signalRClient.DisableAsync()) Log(ActivityKind.Info, "Activity_ScannerStopped");
        else Problem("Problem_ScannerStop", null);
    }

    private void OnConnectionChanged(object? sender, ServiceStatusEventArgs e)
    {
        OnUi(ApplyConnection);
        if (e.Status == ServiceStatus.Connected) _ = ReloadScansAsync();
    }

    private void ApplyConnection()
    {
        ServiceStatus = _signalRClient.GetServiceStatus();
        IsScannerConnected = ServiceStatus == ServiceStatus.Connected;
        IsServiceManaged = _serviceManager.IsServiceManaged;
        ConnectionText = Loc.Get(ServiceStatus switch
        {
            ServiceStatus.Connected => "Scanner_ConnectionConnected",
            ServiceStatus.Reconnecting => "Scanner_ConnectionReconnecting",
            _ => "Scanner_ConnectionNone",
        });
        if (ServiceStatus == ServiceStatus.Stopped)
        {
            OngoingOperations.Clear();
            UpdateOperationCounts();
            ProcessText = UptimeText = MemoryText = ThreadsText = CpuText = "–";
        }
        UpdateScanner();
    }

    private void OnConnectionError(object? sender, string error)
    {
        if (_signalRClient.IsConnected) Problem("Problem_ScannerOperation", error);
    }

    private void OnScanProgress(object? sender, FileScanProgressEventArgs e)
    {
        OnUi(() =>
        {
            FilesScanned = e.FilesScanned;
            FilesScannedText = Loc.Number(e.FilesScanned);
            var operation = OngoingOperations.FirstOrDefault(o => o.SessionId == e.SessionId);
            if (operation == null) return;
            operation.Progress = e.ProgressPercentage;
            operation.ItemsProcessed = e.FilesScanned;
        });
    }

    private void OnScanStarted(object? sender, Guid sessionId)
    {
        OnUi(() =>
        {
            if (!_signalRClient.IsConnected || OngoingOperations.Any(o => o.SessionId == sessionId)) return;
            OngoingOperations.Add(new OperationInfo { SessionId = sessionId, StartTime = DateTime.Now });
            UpdateOperationCounts();
        });
        Log(ActivityKind.Info, "Activity_ScanStarted");
    }

    private void OnScanCompleted(object? sender, Guid sessionId)
    {
        OnUi(() =>
        {
            var operation = OngoingOperations.FirstOrDefault(o => o.SessionId == sessionId);
            if (operation != null) OngoingOperations.Remove(operation);
            UpdateOperationCounts();
        });
        Log(ActivityKind.Success, "Activity_ScanCompleted");
    }

    private void OnScanFailed(object? sender, (Guid sessionId, string error) args)
    {
        OnUi(() =>
        {
            var operation = OngoingOperations.FirstOrDefault(o => o.SessionId == args.sessionId);
            if (operation != null) OngoingOperations.Remove(operation);
            UpdateOperationCounts();
        });
        Problem("Problem_ScanFailed", args.error);
    }

    private void OnScanCancelled(object? sender, Guid sessionId)
    {
        OnUi(() =>
        {
            var operation = OngoingOperations.FirstOrDefault(o => o.SessionId == sessionId);
            if (operation != null) OngoingOperations.Remove(operation);
            UpdateOperationCounts();
        });
        Log(ActivityKind.Info, "Activity_ScanCancelled");
    }

    private void UpdateScanner()
    {
        var state = ServiceStatus switch
        {
            ServiceStatus.Connected => ScannerState.On,
            ServiceStatus.Starting => ScannerState.Starting,
            ServiceStatus.Reconnecting => ScannerState.Reconnecting,
            ServiceStatus.NotAvailable => ScannerState.Failed,
            _ => ScannerState.Off,
        };
        ScannerState = state;
        (ScannerTitle, ScannerDetail, ScannerActionText) = state switch
        {
            ScannerState.On => (Loc.Get("Scanner_OnTitle"), Loc.Get(IsServiceManaged ? "Scanner_OnDetail" : "Scanner_OnExternalDetail"), Loc.Get("Scanner_ActionTurnOff")),
            ScannerState.Starting => (Loc.Get("Scanner_StartingTitle"), Loc.Get("Scanner_StartingDetail"), Loc.Get("Scanner_ActionTurnOn")),
            ScannerState.Reconnecting => (Loc.Get("Scanner_ConnectionReconnecting"), "", Loc.Get("Scanner_ActionTurnOff")),
            ScannerState.Failed => (Loc.Get("Scanner_FailedTitle"), Loc.Get(_signalRClient.FailureReason ?? "Scanner_ReasonConnection"), Loc.Get("Scanner_ActionTryAgain")),
            _ => (Loc.Get("Scanner_OffTitle"), Loc.Get("Scanner_OffDetail"), Loc.Get("Scanner_ActionTurnOn")),
        };
        IsScannerBusy = state is ScannerState.Starting or ScannerState.Reconnecting;
        CanRunScannerAction = state != ScannerState.Starting && (state != ScannerState.On || IsServiceManaged);
        ShowScannerAction = state switch
        {
            ScannerState.On => IsServiceManaged,
            ScannerState.Failed => _signalRClient.FailureReason != "Scanner_ReasonMissing",
            _ => true,
        };
        ScannerStatusColor = state switch
        {
            ScannerState.On => "#FF2FA866",
            ScannerState.Failed => "#FFE0605A",
            ScannerState.Off or ScannerState.Reconnecting => "#FF7F97A3",
            _ => "#FFE0962A",
        };
    }

    private void UpdateOperationCounts()
    {
        HasActiveOperation = OngoingOperations.Count > 0;
        ActiveOperationsText = Loc.Number(OngoingOperations.Count);
    }

    private void UpdateProblemCounts()
    {
        ProblemCount = Problems.Count;
        ProblemCountText = Loc.Number(Problems.Count);
        HasProblems = Problems.Count > 0;
        HasActivity = Activity.Count > 0;
    }

    private void Log(ActivityKind kind, string titleKey, string? detail = null)
    {
        var entry = new ActivityEntry(kind, Loc.Get(titleKey), detail, DateTime.Now);
        OnUi(() =>
        {
            Activity.Insert(0, entry);
            while (Activity.Count > ActivityLimit) Activity.RemoveAt(Activity.Count - 1);
            if (kind == ActivityKind.Problem)
            {
                Problems.Insert(0, entry);
                while (Problems.Count > ActivityLimit) Problems.RemoveAt(Problems.Count - 1);
            }
            UpdateProblemCounts();
        });
    }

    /// <summary>
    /// A problem staff can act on: a plain title and a plain reason. The technical text goes to Tools' log only, and a
    /// dropped connection is not listed: the scanner card shows it, and Tools reconnects by itself.
    /// </summary>
    private void Problem(string titleKey, string? technical)
    {
        if (technical is not null) _logger?.LogWarning("Folder scanner: {Problem}: {Detail}", titleKey, technical);
        if (ScannerProblem.IsLostConnection(technical)) return;
        Log(ActivityKind.Problem, titleKey, ScannerProblem.Reason(technical));
    }

    private void UpdateMetrics()
    {
        if (_disposed || !_signalRClient.IsConnected || _serviceManager.ManagedProcessId is not int pid) return;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.HasExited) return;

            var uptime = DateTime.Now - process.StartTime;
            var memory = process.WorkingSet64;
            var threads = process.Threads.Count;
            OnUi(() =>
            {
                if (!_signalRClient.IsConnected) return;
                ProcessText = Loc.IsArabic ? Loc.ToArabicDigits(pid.ToString(System.Globalization.CultureInfo.InvariantCulture)) : pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
                UptimeText = Loc.Duration(uptime);
                MemoryText = Loc.Bytes(memory);
                ThreadsText = Loc.Number(threads);
                CpuText = "–";
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Scanner metrics: {ex.Message}");
        }
    }

    private void OnUi(Action action)
    {
        if (_dispatcherQueue == null || _dispatcherQueue.HasThreadAccess) action();
        else _dispatcherQueue.TryEnqueue(() => action());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _metricsTimer.Dispose();
        _signalRClient.ServiceStatusChanged -= OnConnectionChanged;
        _signalRClient.ScanProgressReceived -= OnScanProgress;
        _signalRClient.ScanStarted -= OnScanStarted;
        _signalRClient.ScanCompleted -= OnScanCompleted;
        _signalRClient.ScanFailed -= OnScanFailed;
        _signalRClient.ScanCancelled -= OnScanCancelled;
        _signalRClient.ErrorOccurred -= OnConnectionError;
    }
}

/// <summary>A scan the scanner is running.</summary>
public partial class OperationInfo : ObservableObject
{
    [ObservableProperty] private Guid _sessionId;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProgressText))] private double _progress;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ItemsText))] private int _itemsProcessed;
    [ObservableProperty] private DateTime _startTime;

    public string Title => Loc.Get("Operation_Scan");
    public string ProgressText => Loc.Percent(Progress);
    public string ItemsText => Loc.Format("Operation_FilesFound", ItemsProcessed);
    public string StartedText => Loc.Format("Operation_Started", Loc.Time(StartTime));
}

public enum ActivityKind
{
    Info,
    Success,
    Problem,
}

/// <summary>One line of scanner activity: a plain title, an optional technical detail, and when it happened.</summary>
public sealed record ActivityEntry(ActivityKind Kind, string Title, string? Detail, DateTime Time)
{
    public string TimeText => Loc.Time(Time);
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public string Glyph => Kind switch
    {
        ActivityKind.Problem => "",
        ActivityKind.Success => "",
        _ => "",
    };
    public string GlyphColor => Kind switch
    {
        ActivityKind.Problem => "#FFE0605A",
        ActivityKind.Success => "#FF2FA866",
        _ => "#FF7F97A3",
    };
}
