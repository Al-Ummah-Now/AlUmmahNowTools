using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using AlUmmahNow.Data.Models.FileScanning;

namespace AlUmmahNow.VisualImporterUno.Services;

/// <summary>
/// SignalR client for real-time communication with FileScanService
/// </summary>
public class FileScanSignalRClient : IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly string _hubUrl;
    private static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    // A scanner sets up its database before it listens; on a slow machine that takes well over 45 seconds.
    // The budget covers four 30 second attempts and the waits between them.
    internal static readonly TimeSpan DefaultRecoveryTimeout = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeSpan[] _retryDelays;
    private readonly TimeSpan _recoveryTimeout;
    private readonly TimeSpan _attemptTimeout;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _intentLock = new();
    private CancellationTokenSource? _enabled;
    private bool _disposed;
    private readonly FileScanServiceManager? _manager;
    private readonly ILogger<FileScanSignalRClient>? _logger;
    private readonly Action<string, Exception>? _report;
    private volatile ServiceStatus _status = ServiceStatus.Stopped;
    private volatile string? _failureReason;

    // Scan Events
    public event EventHandler<ServiceStatusEventArgs>? ServiceStatusChanged;
    public event EventHandler<FileScanProgressEventArgs>? ScanProgressReceived;
    public event EventHandler<Guid>? ScanCompleted;
    public event EventHandler<(Guid sessionId, string error)>? ScanFailed;
    public event EventHandler<Guid>? ScanStarted;
    public event EventHandler<Guid>? ScanCancelled;

    // Watch Events
    public event EventHandler<FileDetectedEventArgs>? FileDetected;
    public event EventHandler<WatchStatusChangedEventArgs>? WatchStatusChanged;
    public event EventHandler<Guid>? WatchStopped;
    public event EventHandler<Guid>? WatchUpdated;
    public event EventHandler<Guid>? WatchDeleted;

    // Approval Events
    public event EventHandler<NewFileForApprovalEventArgs>? NewFileForApproval;
    public event EventHandler<ApprovalStatusChangedEventArgs>? ApprovalStatusChanged;
    public event EventHandler<ApprovalDecisionRequest>? ApprovalDecisionProcessed;
    public event EventHandler<BulkApprovalProcessedEventArgs>? BulkApprovalProcessed;

    // General Error Event
    public event EventHandler<string>? ErrorOccurred;

    /// <summary>Lets a stand-in client report its connection like the real one</summary>
    protected void RaiseServiceStatus(ServiceStatus status) => PublishServiceStatus(status);

    protected void PublishServiceStatus(ServiceStatus status, string? reason = null)
    {
        _failureReason = reason;
        _status = status;
        ServiceStatusChanged?.Invoke(this, new ServiceStatusEventArgs { Status = status, Message = reason ?? status.ToString() });
    }

    public virtual bool IsEnabled
    {
        get { lock (_intentLock) return _enabled != null; }
    }

    public string? FailureReason => _failureReason;

    public FileScanSignalRClient(string serviceUrl)
        : this(serviceUrl, null, null, null)
    {
    }

    internal FileScanSignalRClient(string serviceUrl, FileScanServiceManager? manager,
        ILogger<FileScanSignalRClient>? logger, Action<string, Exception>? report,
        TimeSpan? recoveryTimeout = null, TimeSpan? attemptTimeout = null, TimeSpan[]? retryDelays = null)
    {
        _manager = manager;
        _logger = logger;
        _report = report;
        _recoveryTimeout = recoveryTimeout ?? DefaultRecoveryTimeout;
        _attemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        _hubUrl = $"{serviceUrl.TrimEnd('/')}/scanHub";

        _connection = new HubConnectionBuilder()
            .WithUrl(_hubUrl, options => ConfigureHubConnection(options, _hubUrl))
            .Build();
        _connection.HandshakeTimeout = _attemptTimeout;

        SetupEventHandlers();
    }

    internal static void ConfigureHubConnection(HttpConnectionOptions options, string hubUrl)
    {
        if (!Uri.TryCreate(hubUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback) return;
        options.HttpMessageHandlerFactory = handler =>
        {
            if (handler is HttpClientHandler clientHandler)
                clientHandler.UseProxy = false;
            else if (handler is SocketsHttpHandler socketsHandler)
                socketsHandler.UseProxy = false;
            return handler;
        };
        options.WebSocketConfiguration = ws => ws.Proxy = null;
    }

    private void SetupEventHandlers()
    {
        // Scan Events
        SetupScanEventHandlers();

        // Watch Events
        SetupWatchEventHandlers();

        // Approval Events
        SetupApprovalEventHandlers();

        // Connection Events
        SetupConnectionEventHandlers();
    }

    private void SetupScanEventHandlers()
    {
        _connection.On<Guid, string>("ScanStarted", (sessionId, path) =>
        {
            System.Diagnostics.Debug.WriteLine($"Scan started for session {sessionId}");
            ScanStarted?.Invoke(this, sessionId);
        });

        _connection.On<Guid, ScanProgressData>("ScanProgress", (sessionId, progress) =>
        {
            ScanProgressReceived?.Invoke(this, new FileScanProgressEventArgs
            {
                SessionId = sessionId,
                FilesScanned = progress.FilesScanned,
                CurrentFile = progress.CurrentFile ?? "",
                ProgressPercentage = progress.ProgressPercentage,
                CurrentOperation = progress.CurrentOperation
            });
        });

        _connection.On<Guid, int>("ScanCompleted", (sessionId, fileCount) =>
        {
            System.Diagnostics.Debug.WriteLine($"Scan completed: {sessionId} ({fileCount} files found)");
            ScanCompleted?.Invoke(this, sessionId);
        });

        _connection.On<Guid, string>("ScanFailed", (sessionId, error) =>
        {
            System.Diagnostics.Debug.WriteLine($"Scan failed: {sessionId} - {error}");
            ScanFailed?.Invoke(this, (sessionId, error));
            ErrorOccurred?.Invoke(this, $"Scan {sessionId} failed: {error}");
        });

        _connection.On<Guid>("ScanCancelled", (sessionId) =>
        {
            System.Diagnostics.Debug.WriteLine($"Scan cancelled: {sessionId}");
            ScanCancelled?.Invoke(this, sessionId);
        });
    }

    private void SetupWatchEventHandlers()
    {
        _connection.On<Guid, string, string, string, long>("FileDetected",
            (watchId, channelName, fileName, filePath, fileSize) =>
        {
            System.Diagnostics.Debug.WriteLine($"File detected in watch {watchId}: {fileName} ({fileSize} bytes)");
            FileDetected?.Invoke(this, new FileDetectedEventArgs
            {
                WatchId = watchId,
                ChannelName = channelName,
                FileName = fileName,
                FilePath = filePath,
                FileSize = fileSize
            });
        });

        _connection.On<Guid, string, bool, string>("WatchStatusChanged",
            (watchId, channelName, isActive, statusMessage) =>
        {
            System.Diagnostics.Debug.WriteLine($"Watch status changed for {watchId}: {statusMessage}");
            WatchStatusChanged?.Invoke(this, new WatchStatusChangedEventArgs
            {
                WatchId = watchId,
                ChannelName = channelName,
                IsActive = isActive,
                StatusMessage = statusMessage
            });
        });

        _connection.On<Guid>("WatchStopped", (watchId) =>
        {
            System.Diagnostics.Debug.WriteLine($"Watch stopped: {watchId}");
            WatchStopped?.Invoke(this, watchId);
        });

        _connection.On<Guid>("WatchUpdated", (watchId) =>
        {
            System.Diagnostics.Debug.WriteLine($"Watch updated: {watchId}");
            WatchUpdated?.Invoke(this, watchId);
        });

        _connection.On<Guid>("WatchDeleted", (watchId) =>
        {
            System.Diagnostics.Debug.WriteLine($"Watch deleted: {watchId}");
            WatchDeleted?.Invoke(this, watchId);
        });
    }

    private void SetupApprovalEventHandlers()
    {
        _connection.On<Guid, string, string, string, long>("NewFileForApproval",
            (watchId, channelName, fileName, filePath, fileSize) =>
        {
            System.Diagnostics.Debug.WriteLine($"New file for approval: {fileName} from channel {channelName}");
            NewFileForApproval?.Invoke(this, new NewFileForApprovalEventArgs
            {
                WatchId = watchId,
                ChannelName = channelName,
                FileName = fileName,
                FilePath = filePath,
                FileSize = fileSize
            });
        });

        _connection.On<Guid, string, string, ApprovalStatus, ApprovalStatus, string>("ApprovalStatusChanged",
            (approvalId, channelName, fileName, oldStatus, newStatus, approvedBy) =>
        {
            System.Diagnostics.Debug.WriteLine($"Approval status changed: {fileName} from {oldStatus} to {newStatus}");
            ApprovalStatusChanged?.Invoke(this, new ApprovalStatusChangedEventArgs
            {
                ApprovalId = approvalId,
                ChannelName = channelName,
                FileName = fileName,
                OldStatus = oldStatus,
                NewStatus = newStatus,
                ApprovedBy = approvedBy
            });
        });

        _connection.On<ApprovalDecisionRequest>("ApprovalDecisionProcessed", (request) =>
        {
            System.Diagnostics.Debug.WriteLine($"Approval decision processed: {request.ApprovalIds.Count} files");
            ApprovalDecisionProcessed?.Invoke(this, request);
        });

        _connection.On<BulkApprovalRequest, int>("BulkApprovalProcessed", (request, processedCount) =>
        {
            System.Diagnostics.Debug.WriteLine($"Bulk approval processed: {processedCount} files");
            BulkApprovalProcessed?.Invoke(this, new BulkApprovalProcessedEventArgs
            {
                Request = request,
                ProcessedCount = processedCount
            });
        });
    }

    private void SetupConnectionEventHandlers()
    {
        _connection.Closed += RecoverAsync;
    }

    private async Task RecoverAsync(Exception? error)
    {
        var intent = GetIntent();
        if (intent == null || IsStopping(intent) || _status != ServiceStatus.Connected) return;

        await _lifecycle.WaitAsync();
        try
        {
            if (IsStopping(intent) || _status != ServiceStatus.Connected ||
                _connection.State != HubConnectionState.Disconnected) return;

            PublishServiceStatus(ServiceStatus.Reconnecting);
            RecordFailure("scanner_connection_dropped", error ?? new InvalidOperationException("Scanner closed the connection"));
            await ConnectWithBackoffAsync(intent);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private CancellationTokenSource? GetIntent()
    {
        lock (_intentLock) return _enabled;
    }

    private bool IsCurrent(CancellationTokenSource intent) => ReferenceEquals(GetIntent(), intent);

    /// <summary>Expected cancellation: scanner was turned off, disposed, or the app is closing.</summary>
    private bool IsStopping(CancellationTokenSource intent) =>
        !IsCurrent(intent) || intent.IsCancellationRequested || _manager?.IsClosed == true;

    internal Task StartWhenConfiguredAsync() =>
        _manager?.StartAutomatically == true ? EnableAsync() : Task.CompletedTask;

    /// <summary>Turns on the scanner for this session, or restarts it after recovery has failed.</summary>
    public virtual async Task<bool> EnableAsync()
    {
        CancellationTokenSource intent;
        Task turn;
        lock (_intentLock)
        {
            if (_disposed) return false;
            intent = _enabled ??= new CancellationTokenSource();
            turn = _lifecycle.WaitAsync();
        }

        await turn;
        try
        {
            if (IsStopping(intent) || IsConnected) return IsConnected;
            var retry = _status == ServiceStatus.NotAvailable;
            PublishServiceStatus(retry ? ServiceStatus.Reconnecting : ServiceStatus.Starting);
            // A scanner that is still starting after the last wait is waited for again, not killed: ending it
            // would restart its database setup from the beginning, so a slow start could never finish.
            if (retry && _manager is { IsStartingUp: false } manager &&
                !await manager.StopServiceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)))
            {
                if (!IsStopping(intent))
                {
                    RecordFailure("scanner_recovery_failed", new InvalidOperationException("Scanner process could not be stopped"), "Scanner_ReasonStart");
                    PublishServiceStatus(ServiceStatus.NotAvailable, "Scanner_ReasonStart");
                }
                return false;
            }
            return await ConnectWithBackoffAsync(intent);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<bool> ConnectWithBackoffAsync(CancellationTokenSource intent)
    {
        Exception? failure = null;
        var reason = "Scanner_ReasonConnection";
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(intent.Token);
        recovery.CancelAfter(_recoveryTimeout);
        foreach (var delay in _retryDelays)
        {
            if (IsStopping(intent)) return false;
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, recovery.Token);
                }
                catch (OperationCanceledException) when (IsStopping(intent))
                {
                    return false;
                }
                catch (OperationCanceledException ex)
                {
                    // Recovery budget expired during backoff: keep an earlier concrete failure if we have one.
                    failure ??= new TimeoutException("Timed out waiting to retry folder scanner recovery", ex);
                    break;
                }
            }

            try
            {
                if (_manager != null)
                {
                    reason = "Scanner_ReasonStart";
                    using var startAttempt = CancellationTokenSource.CreateLinkedTokenSource(recovery.Token);
                    // The child process can need time to initialize its database and open the port.
                    startAttempt.CancelAfter(_attemptTimeout);
                    if (!await _manager.EnsureServiceRunningAsync(startAttempt.Token))
                    {
                        if (IsStopping(intent)) return false;
                        reason = _manager.FailureReason ?? reason;
                        throw new InvalidOperationException(_manager.FailureDetail ?? "Scanner did not become ready");
                    }
                }

                reason = "Scanner_ReasonConnection";
                using var connectAttempt = CancellationTokenSource.CreateLinkedTokenSource(recovery.Token);
                connectAttempt.CancelAfter(_attemptTimeout);
                await _connection.StartAsync(connectAttempt.Token);
                try
                {
                    await _connection.InvokeAsync("JoinApprovalsGroup", connectAttempt.Token);
                }
                catch (Exception error)
                {
                    _logger?.LogDebug(error, "Could not subscribe to scanner approval notifications");
                }
                if (IsStopping(intent)) return false;
                if (!IsConnected)
                    throw new InvalidOperationException("Scanner closed the connection during startup");
                PublishServiceStatus(ServiceStatus.Connected);
                if (IsConnected) return true;
            }
            catch (OperationCanceledException) when (IsStopping(intent))
            {
                return false;
            }
            catch (OperationCanceledException ex)
            {
                var stage = reason == "Scanner_ReasonStart"
                    ? "starting the folder scanner service"
                    : "connecting to the folder scanner hub";
                var budget = recovery.IsCancellationRequested ? "recovery timeout" : "attempt timeout";
                failure = new TimeoutException($"Timed out while {stage} ({budget})", ex);
                _logger?.LogDebug(ex, "Scanner connection attempt timed out ({Reason}, {Budget})", reason, budget);
                if (recovery.IsCancellationRequested) break;
            }
            catch (Exception ex)
            {
                if (IsStopping(intent)) return false;
                failure = ex;
                _logger?.LogDebug(ex, "Scanner connection attempt failed ({Reason})", reason);
                if (recovery.IsCancellationRequested) break;
            }
        }

        if (!IsStopping(intent))
        {
            RecordFailure("scanner_recovery_failed", failure ?? new TimeoutException("Scanner recovery expired"), reason);
            PublishServiceStatus(ServiceStatus.NotAvailable, reason);
        }
        return false;
    }

    private void RecordFailure(string kind, Exception error, string? reason = null)
    {
        _logger?.LogWarning(error, "Scanner event {Event} ({Reason})", kind, reason ?? _manager?.FailureReason);
        try { _report?.Invoke(kind, error); }
        catch (Exception reportError) { _logger?.LogDebug(reportError, "Could not report scanner event {Event}", kind); }
    }

    private void ReportOperationError(string error)
    {
        if (IsConnected) ErrorOccurred?.Invoke(this, error);
    }

    public virtual bool IsConnected => IsEnabled && _connection.State == HubConnectionState.Connected;

    public ServiceStatus GetServiceStatus() => IsEnabled ? _status : ServiceStatus.Stopped;

    #region Scan Operations

    /// <summary>
    /// Start a new scan
    /// </summary>
    public async Task<Guid> StartScanAsync(string folderPath, bool includeSubdirectories = true)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<Guid>(
                "StartScan",
                folderPath,
                includeSubdirectories);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to start scan: {ex.Message}");
            throw new InvalidOperationException($"Failed to start scan: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get status of a scan session
    /// </summary>
    public async Task<ScanStatusDto> GetStatusAsync(Guid sessionId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<ScanStatusDto>("GetScanStatus", sessionId);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get scan status: {ex.Message}");
            throw new InvalidOperationException($"Failed to get scan status: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get all scan sessions
    /// </summary>
    public virtual async Task<List<ScanSessionDto>> GetAllSessionsAsync()
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<List<ScanSessionDto>>("GetAllSessions");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get sessions: {ex.Message}");
            throw new InvalidOperationException($"Failed to get sessions: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Cancel a scan
    /// </summary>
    public async Task CancelScanAsync(Guid sessionId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            await _connection.InvokeAsync("CancelScan", sessionId);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to cancel scan: {ex.Message}");
            throw new InvalidOperationException($"Failed to cancel scan: {ex.Message}", ex);
        }
    }

    #endregion

    #region Watch Operations

    /// <summary>
    /// Start a new channel watch
    /// </summary>
    public async Task<Guid> StartWatchAsync(CreateWatchRequest request)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var watchId = await _connection.InvokeAsync<Guid>("StartWatch", request);
            System.Diagnostics.Debug.WriteLine($"Watch started: {watchId} for channel {request.ChannelName}");
            return watchId;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to start watch: {ex.Message}");
            throw new InvalidOperationException($"Failed to start watch: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Stop a channel watch
    /// </summary>
    public virtual async Task<bool> StopWatchAsync(Guid watchId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var result = await _connection.InvokeAsync<bool>("StopWatch", watchId);
            System.Diagnostics.Debug.WriteLine($"Watch stop requested: {watchId}, result: {result}");
            return result;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to stop watch: {ex.Message}");
            throw new InvalidOperationException($"Failed to stop watch: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Start watching a stopped watch's folder again, keeping its history
    /// </summary>
    public virtual async Task<bool> ResumeWatchAsync(Guid watchId)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException(AlUmmahNow.VisualImporterUno.Shell.Loc.Get("Watch_NotConnected"));
        }
        return await _connection!.InvokeAsync<bool>("ResumeWatch", watchId);
    }

    /// <summary>
    /// Get all active watches
    /// </summary>
    public virtual async Task<List<WatchStatusDto>> GetActiveWatchesAsync()
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<List<WatchStatusDto>>("GetActiveWatches");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get active watches: {ex.Message}");
            throw new InvalidOperationException($"Failed to get active watches: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get status of a specific watch
    /// </summary>
    public async Task<WatchStatusDto?> GetWatchStatusAsync(Guid watchId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<WatchStatusDto?>("GetWatchStatus", watchId);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get watch status: {ex.Message}");
            throw new InvalidOperationException($"Failed to get watch status: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Update a watch configuration
    /// </summary>
    public async Task<bool> UpdateWatchAsync(Guid watchId, CreateWatchRequest request)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var result = await _connection.InvokeAsync<bool>("UpdateWatch", watchId, request);
            System.Diagnostics.Debug.WriteLine($"Watch update requested: {watchId}, result: {result}");
            return result;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to update watch: {ex.Message}");
            throw new InvalidOperationException($"Failed to update watch: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Delete a watch
    /// </summary>
    public async Task<bool> DeleteWatchAsync(Guid watchId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var result = await _connection.InvokeAsync<bool>("DeleteWatch", watchId);
            System.Diagnostics.Debug.WriteLine($"Watch delete requested: {watchId}, result: {result}");
            return result;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to delete watch: {ex.Message}");
            throw new InvalidOperationException($"Failed to delete watch: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Join a watch group to receive real-time updates
    /// </summary>
    public async Task JoinWatchGroupAsync(Guid watchId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            await _connection.InvokeAsync("JoinWatchGroup", watchId);
            System.Diagnostics.Debug.WriteLine($"Joined watch group: {watchId}");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to join watch group: {ex.Message}");
            throw new InvalidOperationException($"Failed to join watch group: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Leave a watch group
    /// </summary>
    public async Task LeaveWatchGroupAsync(Guid watchId)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            await _connection.InvokeAsync("LeaveWatchGroup", watchId);
            System.Diagnostics.Debug.WriteLine($"Left watch group: {watchId}");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to leave watch group: {ex.Message}");
            throw new InvalidOperationException($"Failed to leave watch group: {ex.Message}", ex);
        }
    }

    #endregion

    #region Approval Operations

    /// <summary>
    /// Get all pending approvals
    /// </summary>
    public virtual async Task<List<PendingApprovalDto>> GetPendingApprovalsAsync()
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<List<PendingApprovalDto>>("GetPendingApprovals");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get pending approvals: {ex.Message}");
            throw new InvalidOperationException($"Failed to get pending approvals: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get pending approvals for a specific channel
    /// </summary>
    public async Task<List<PendingApprovalDto>> GetPendingApprovalsByChannelAsync(string channelName)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<List<PendingApprovalDto>>("GetPendingApprovalsByChannel", channelName);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get pending approvals by channel: {ex.Message}");
            throw new InvalidOperationException($"Failed to get pending approvals by channel: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Process an approval decision (approve/reject files)
    /// </summary>
    public virtual async Task<bool> ProcessApprovalDecisionAsync(ApprovalDecisionRequest request)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var result = await _connection.InvokeAsync<bool>("ProcessApprovalDecision", request);
            System.Diagnostics.Debug.WriteLine($"Approval decision processed: {request.ApprovalIds.Count} files, result: {result}");
            return result;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to process approval decision: {ex.Message}");
            throw new InvalidOperationException($"Failed to process approval decision: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Process bulk approvals based on criteria
    /// </summary>
    public virtual async Task<int> ProcessBulkApprovalAsync(BulkApprovalRequest request)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            var count = await _connection.InvokeAsync<int>("ProcessBulkApproval", request);
            System.Diagnostics.Debug.WriteLine($"Bulk approval processed: {count} files");
            return count;
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to process bulk approval: {ex.Message}");
            throw new InvalidOperationException($"Failed to process bulk approval: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get approval statistics
    /// </summary>
    public virtual async Task<ApprovalStatistics> GetApprovalStatisticsAsync(Guid? channelWatchId = null)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            return await _connection.InvokeAsync<ApprovalStatistics>("GetApprovalStatistics", channelWatchId);
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to get approval statistics: {ex.Message}");
            throw new InvalidOperationException($"Failed to get approval statistics: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Join an approval group to receive real-time updates
    /// </summary>
    public async Task JoinApprovalGroupAsync(string channelName)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            await _connection.InvokeAsync("JoinApprovalGroup", channelName);
            System.Diagnostics.Debug.WriteLine($"Joined approval group: {channelName}");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to join approval group: {ex.Message}");
            throw new InvalidOperationException($"Failed to join approval group: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Leave an approval group
    /// </summary>
    public async Task LeaveApprovalGroupAsync(string channelName)
    {
        try
        {
            if (!IsConnected)
            {
                throw new InvalidOperationException("Not connected to FileScan service");
            }

            await _connection.InvokeAsync("LeaveApprovalGroup", channelName);
            System.Diagnostics.Debug.WriteLine($"Left approval group: {channelName}");
        }
        catch (Exception ex)
        {
            ReportOperationError($"Failed to leave approval group: {ex.Message}");
            throw new InvalidOperationException($"Failed to leave approval group: {ex.Message}", ex);
        }
    }

    #endregion

    public virtual async Task<bool> DisableAsync(bool stopService = true)
    {
        CancellationTokenSource? intent;
        Task cancellation;
        Task turn;
        lock (_intentLock)
        {
            intent = _enabled;
            _enabled = null;
            cancellation = intent?.CancelAsync() ?? Task.CompletedTask;
            turn = _lifecycle.WaitAsync();
        }
        PublishServiceStatus(ServiceStatus.Stopped);

        await turn;
        try
        {
            await cancellation;
            await _connection.StopAsync();
            return !stopService || _manager == null || await _manager.StopServiceAsync();
        }
        finally
        {
            intent?.Dispose();
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_intentLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await DisableAsync(stopService: false);
        await _connection.DisposeAsync();
    }
}

#region Event Arguments Classes

/// <summary>
/// Event arguments for scan progress updates from FileScan service
/// </summary>
public class FileScanProgressEventArgs : EventArgs
{
    public Guid SessionId { get; set; }
    public int FilesScanned { get; set; }
    public string CurrentFile { get; set; } = string.Empty;
    public double ProgressPercentage { get; set; }
    public string CurrentOperation { get; set; } = string.Empty;
}

/// <summary>
/// Event arguments for service status changes
/// </summary>
public class ServiceStatusEventArgs : EventArgs
{
    public ServiceStatus Status { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Event arguments for file detected events
/// </summary>
public class FileDetectedEventArgs : EventArgs
{
    public Guid WatchId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long FileSize { get; set; }
}

/// <summary>
/// Event arguments for watch status changed events
/// </summary>
public class WatchStatusChangedEventArgs : EventArgs
{
    public Guid WatchId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
}

/// <summary>
/// Event arguments for new file for approval events
/// </summary>
public class NewFileForApprovalEventArgs : EventArgs
{
    public Guid WatchId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long FileSize { get; set; }
}

/// <summary>
/// Event arguments for approval status changed events
/// </summary>
public class ApprovalStatusChangedEventArgs : EventArgs
{
    public Guid ApprovalId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public ApprovalStatus OldStatus { get; set; }
    public ApprovalStatus NewStatus { get; set; }
    public string ApprovedBy { get; set; } = string.Empty;
}

/// <summary>
/// Event arguments for bulk approval processed events
/// </summary>
public class BulkApprovalProcessedEventArgs : EventArgs
{
    public BulkApprovalRequest Request { get; set; } = new BulkApprovalRequest();
    public int ProcessedCount { get; set; }
}

#endregion

/// <summary>
/// Service connection status
/// </summary>
public enum ServiceStatus
{
    Starting,
    NotAvailable,
    Disconnected,
    Reconnecting,
    Connected,
    Stopped
}

/// <summary>
/// Approval statistics DTO
/// </summary>
public class ApprovalStatistics
{
    public int TotalPending { get; set; }
    public int TotalApproved { get; set; }
    public int TotalRejected { get; set; }
    public int TotalAutoApproved { get; set; }
    public int TotalExpired { get; set; }
    public int TotalImported { get; set; }
    public int TotalFailed { get; set; }
    public DateTime? OldestPending { get; set; }
    public DateTime? NewestPending { get; set; }
    public long TotalSizePending { get; set; }
    public long TotalSizeApproved { get; set; }

    public string TotalSizePendingFormatted => FormatFileSize(TotalSizePending);
    public string TotalSizeApprovedFormatted => FormatFileSize(TotalSizeApproved);

    private static string FormatFileSize(long bytes)
    {
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int counter = 0;
        decimal number = bytes;
        while (Math.Round(number / 1024) >= 1)
        {
            number /= 1024;
            counter++;
        }
        return $"{number:n1} {suffixes[counter]}";
    }
}
