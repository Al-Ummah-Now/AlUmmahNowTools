using AlUmmahNow.Data.Database;
using AlUmmahNow.Data.Models.FileScanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.SignalR;
using AlUmmahNow.FileScanService.Hubs;

namespace AlUmmahNow.FileScanService.Services
{
    /// <summary>
    /// Main worker service that monitors for scan requests and processes them
    /// </summary>
    public class FileScanWorker : BackgroundService
    {
        private readonly ILogger<FileScanWorker> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly IHubContext<FileScanHub> _hubContext;
        private readonly TimeSpan _scanInterval = TimeSpan.FromSeconds(10);

        public FileScanWorker(
            ILogger<FileScanWorker> logger, 
            IServiceProvider serviceProvider,
            IHubContext<FileScanHub> hubContext)
        {
            _logger = logger;
            _serviceProvider = serviceProvider;
            _hubContext = hubContext;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            _logger.LogInformation("File Scan Worker started");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessPendingScans(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Expected when cancellation is requested
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in FileScanWorker main loop");

                }
                try { await Task.Delay(_scanInterval, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }

            _logger.LogInformation("File Scan Worker stopped");
        }

        internal async Task ProcessPendingScans(CancellationToken cancellationToken)
        {
            List<Guid> pendingIds;
            using (var queryScope = _serviceProvider.CreateScope())
            {
                var db = queryScope.ServiceProvider.GetRequiredService<ImportDbContext>();
                pendingIds = await db.ScanSessions
                    .Where(s => s.Status == ScanStatus.Pending || s.Status == ScanStatus.InProgress)
                    .OrderBy(s => s.CreatedAt)
                    .Select(s => s.Id)
                    .ToListAsync(cancellationToken);
            }

            foreach (var id in pendingIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
                var scanSession = await dbContext.ScanSessions.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
                if (scanSession?.Status is not (ScanStatus.Pending or ScanStatus.InProgress)) continue;

                try
                {
                    var scanEngine = scope.ServiceProvider.GetRequiredService<IFileScanEngine>();
                    _logger.LogInformation("Processing scan session {ScanId} for path {Path}", 
                        scanSession.Id, scanSession.RootPath);

                    // Update status to in progress
                    if (scanSession.Status == ScanStatus.Pending)
                    {
                        scanSession.Status = ScanStatus.InProgress;
                        scanSession.StartedAt = DateTime.UtcNow;
                        scanSession.LastUpdated = DateTime.UtcNow;
                        await dbContext.SaveChangesAsync(cancellationToken);

                        // Notify clients via SignalR that scan started
                        await NotifyAsync("ScanStarted", cancellationToken, scanSession.Id, scanSession.RootPath);
                    }

                    // Subscribe to scan engine progress events
                    // Store handler in variable to allow proper unsubscription and prevent memory leak.
                    // The handler only forwards to SignalR. The engine has already saved these fields on the scoped
                    // ImportDbContext before raising the event and carries straight on with its next query, so the
                    // handler must neither touch that context nor modify the tracked scanSession (TOOLS-7).
                    EventHandler<ScanProgressEventArgs> progressHandler = async (sender, progress) =>
                    {
                        try
                        {
                            // Notify clients via SignalR
                            await _hubContext.Clients.All.SendAsync(
                                "ScanProgress",
                                scanSession.Id,
                                new
                                {
                                    FilesScanned = progress.FilesFound,
                                    CurrentFile = progress.CurrentFile ?? "",
                                    ProgressPercentage = progress.ProgressPercentage,
                                    CurrentOperation = progress.CurrentOperation
                                },
                                cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Error broadcasting scan progress");
                        }
                    };

                    scanEngine.ProgressChanged += progressHandler;

                    try
                    {
                        // Process the scan
                        await scanEngine.ProcessScanAsync(scanSession, cancellationToken);
                    }
                    finally
                    {
                        // Always unsubscribe to prevent memory leak
                        scanEngine.ProgressChanged -= progressHandler;
                    }
                    
                    // Update completion status
                    scanSession.Status = ScanStatus.Completed;
                    scanSession.CompletedAt = DateTime.UtcNow;
                    scanSession.ProgressPercentage = 100;
                    scanSession.CurrentOperation = "Scan completed";
                    scanSession.LastUpdated = DateTime.UtcNow;
                    await dbContext.SaveChangesAsync(cancellationToken);

                    // Notify clients via SignalR that scan completed
                    await NotifyAsync("ScanCompleted", cancellationToken, scanSession.Id, scanSession.FilesFound);

                    _logger.LogInformation("Completed scan session {ScanId}", scanSession.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Leave the persisted session in progress so the next process can resume it.
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing scan session {ScanId}", id);
                    try
                    {
                        using var failedScope = _serviceProvider.CreateScope();
                        var db = failedScope.ServiceProvider.GetRequiredService<ImportDbContext>();
                        var failed = await db.ScanSessions.SingleAsync(s => s.Id == id, cancellationToken);
                        if (failed.Status is not (ScanStatus.InProgress or ScanStatus.Pending)) continue;
                        failed.Status = ScanStatus.Failed;
                        failed.ErrorMessage = ex.Message;
                        failed.LastUpdated = DateTime.UtcNow;
                        await db.SaveChangesAsync(cancellationToken);
                        await NotifyAsync("ScanFailed", cancellationToken, id, ex.Message);
                    }
                    catch (Exception recordingError)
                    {
                        _logger.LogError(recordingError, "Could not record failure for scan session {ScanId}", id);
                    }
                }
            }
        }

        private async Task NotifyAsync(string method, CancellationToken cancellationToken, params object?[] arguments)
        {
            try
            {
                await _hubContext.Clients.All.SendCoreAsync(method, arguments, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not broadcast {Method}", method);
            }
        }
    }
}
