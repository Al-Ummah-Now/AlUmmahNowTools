using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace AlUmmahNow.VisualImporterUno.Services
{
    /// <summary>
    /// Manages the FileScanService lifecycle for the VisualImporter
    /// Starts and stops the scanner process owned by this application
    /// </summary>
    public class FileScanServiceManager : IAsyncDisposable, IDisposable
    {
        private readonly ILogger<FileScanServiceManager> _logger;
        private readonly string _serviceUrl;
        private readonly string? _serviceExecutablePath;
        private readonly HttpClient _httpClient;
        private readonly object _lockObject = new object();

        private Process? _serviceProcess;
        private DateTimeOffset _processStartedAt;
        private bool _processAnswered;
        /// <summary>The last lines the running scanner wrote to its error output, scrubbed (<see cref="ScrubErrorLine"/>)</summary>
        private readonly Queue<string> _errorTail = new();
        internal const int ErrorTailLines = 3;
        private bool _isDisposed = false;
        private bool _closed;
        private ServiceHealthStatus _currentStatus = ServiceHealthStatus.Unknown;

        public event EventHandler<ServiceStatusChangedEventArgs>? ServiceStatusChanged;

        public FileScanServiceManager(ILogger<FileScanServiceManager> logger, string serviceUrl = "http://localhost:5000", string? serviceExecutablePath = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _serviceUrl = serviceUrl.TrimEnd('/');
            _serviceExecutablePath = serviceExecutablePath;
            
            _httpClient = new HttpClient(CreateHttpHandler(_serviceUrl))
            {
                Timeout = TimeSpan.FromSeconds(10)
            };

            _logger.LogInformation("FileScanServiceManager initialized for URL: {ServiceUrl}, ExecutablePath: {ExecutablePath}", 
                _serviceUrl, _serviceExecutablePath ?? "auto-detect");
        }

        /// <summary>
        /// Gets the current service status
        /// </summary>
        public ServiceHealthStatus CurrentStatus => _currentStatus;

        /// <summary>
        /// Gets whether the service is being managed by this instance: one this manager started that is still running
        /// </summary>
        public bool IsServiceManaged => ManagedProcessId != null;

        /// <summary>
        /// How long a scanner this manager started may take to answer its first health check before it is
        /// considered stuck. It sets up its database before it listens, which can take minutes on a slow
        /// machine (a cold SQL Server LocalDB, a first run after an update).
        /// </summary>
        internal static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(5);

        /// <summary>True for a scanner this manager started that is still running, has not answered yet, and is inside its grace.</summary>
        public bool IsStartingUp
        {
            get
            {
                lock (_lockObject)
                    return StillStarting(_serviceProcess is { HasExited: false }, _processAnswered, DateTimeOffset.UtcNow - _processStartedAt);
            }
        }

        internal static SocketsHttpHandler CreateHttpHandler(string serviceUrl)
        {
            var bypassProxy = Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;
            return bypassProxy ? new SocketsHttpHandler { UseProxy = false } : new SocketsHttpHandler();
        }

        internal static bool StillStarting(bool alive, bool answered, TimeSpan age) => alive && !answered && age < StartupGrace;

        public int? ManagedProcessId
        {
            get
            {
                lock (_lockObject)
                    return _serviceProcess is { HasExited: false } process ? process.Id : null;
            }
        }

        /// <summary>
        /// Gets the service URL
        /// </summary>
        public string ServiceUrl => _serviceUrl;
        public bool StartAutomatically { get; init; } = true;

        /// <summary>The folder the open brand's scans are kept in; null: the scanner's own place, as before there were brands.</summary>
        public Func<string?> DataDirectory { get; init; } = () => null;
        private string? _startedIn;

        /// <summary>
        /// A scanner that answers has this brand's scans: the one started here for it, or, for Al Ummah Now, also one that was
        /// running already.
        /// </summary>
        private bool ServesOpenBrand
        {
            get { lock (_lockObject) return (_serviceProcess is { HasExited: false } ? _startedIn : null) == DataDirectory(); }
        }

        public string? FailureReason { get; private set; }
        public string? FailureDetail { get; private set; }

        /// <summary>Find a running scanner, or start one on the configured loopback port.</summary>
        public async Task<bool> EnsureServiceRunningAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lockObject)
            {
                if (_closed || _isDisposed) return false;
            }

            FailureReason = FailureDetail = null;
            try
            {
                if (await IsServiceRunningAsync(cancellationToken))
                {
                    if (!ServesOpenBrand) return Fail("Scanner_ReasonPort", "The scanner that is running belongs to another brand");
                    MarkAnswered();
                    UpdateServiceStatus(ServiceHealthStatus.Running);
                    return true;
                }

                if (!Uri.TryCreate(_serviceUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme != "http")
                {
                    return Fail("Scanner_ReasonAddress", "Scanner address is unavailable; a managed scanner requires loopback HTTP");
                }

                var command = FindServiceExecutable();
                if (command == null)
                {
                    return Fail("Scanner_ReasonMissing", "Scanner executable was not found", ServiceHealthStatus.NotFound);
                }

                UpdateServiceStatus(ServiceHealthStatus.Starting);
                Process? process = null;
                while (process == null)
                {
                    var replaceStuck = false;
                    lock (_lockObject)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_closed || _isDisposed) return false;
                        if (_serviceProcess is { HasExited: false } running)
                        {
                            if (StillStarting(alive: true, _processAnswered, DateTimeOffset.UtcNow - _processStartedAt) &&
                                _startedIn == DataDirectory())
                            {
                                process = running;
                            }
                            else
                            {
                                replaceStuck = true;
                            }
                        }
                        else
                        {
                            CleanupProcess();
                            process = StartProcess(command, uri);
                        }
                    }

                    if (replaceStuck)
                    {
                        _logger.LogWarning("Managed scanner process is unresponsive; stopping it before starting a replacement");
                        if (!await StopServiceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)))
                        {
                            return Fail("Scanner_ReasonStart", "Scanner process could not be stopped");
                        }
                    }
                }

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (process.HasExited)
                    {
                        // A concurrent launch may win the bind. Only adopt it if it is actually a scanner.
                        var code = process.ExitCode;
                        // Let its error output finish arriving: it says why it ended
                        try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); }
                        catch (TimeoutException) { }
                        if (code == 2 && ServesOpenBrand && await IsServiceRunningAsync(cancellationToken))
                        {
                            MarkAnswered();
                            UpdateServiceStatus(ServiceHealthStatus.Running);
                            return true;
                        }
                        return Fail(code switch
                        {
                            2 => "Scanner_ReasonPort",
                            4 => "Scanner_ReasonDatabase",
                            _ => "Scanner_ReasonExited"
                        }, ExitDetail(code, ErrorTail()));
                    }

                    if (await IsServiceRunningAsync(cancellationToken))
                    {
                        MarkAnswered();
                        UpdateServiceStatus(ServiceHealthStatus.Running);
                        return true;
                    }

                    await Task.Delay(500, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start FileScanService");
                return Fail("Scanner_ReasonStart", ex.Message);
            }
        }

        /// <summary>What the error report says about a scanner that ended: its exit code and its last error lines.</summary>
        internal static string ExitDetail(int code, IReadOnlyCollection<string> errorTail) =>
            errorTail.Count == 0
                ? $"Scanner process exited with code {code}"
                : $"Scanner process exited with code {code}; stderr: {string.Join(" | ", errorTail)}";

        private static readonly Regex PathLike = new(
            @"[A-Za-z]:[\\/][^\s'""]*|\\\\[^\s'""]+|~?(?<![\w.:])/[^\s'""]+",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex Quoted = new(@"'[^']*'|""[^""]*""", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>A scanner error line fit for an error report: no paths and no quoted names, at most 200 characters.</summary>
        internal static string ScrubErrorLine(string line)
        {
            var scrubbed = Quoted.Replace(PathLike.Replace(line.Trim(), "<path>"), "<text>");
            return scrubbed.Length <= 200 ? scrubbed : scrubbed[..200] + "…";
        }

        private string[] ErrorTail()
        {
            lock (_errorTail) return _errorTail.ToArray();
        }

        private void MarkAnswered()
        {
            lock (_lockObject) _processAnswered = true;
        }

        private Process StartProcess(string command, Uri uri)
        {
            var parts = command.Split('|');
            var start = new ProcessStartInfo(parts[0])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };

            if (start.FileName == BundledScannerExecutable())
                start.WorkingDirectory = Path.GetDirectoryName(start.FileName)!;

            foreach (var argument in parts.Skip(1)) start.ArgumentList.Add(argument);
            start.Environment["Kestrel__Endpoints__Http__Url"] = uri.GetLeftPart(UriPartial.Authority);
            start.Environment["TOOLS_SCANNER_MANAGED"] = "1";
            start.Environment["TOOLS_SCANNER_LOG_DIR"] =
                Path.Combine(Path.GetDirectoryName(AlUmmahNow.ToolsCore.ToolsPreferences.DefaultPath)!, "logs");

            _startedIn = DataDirectory();
            if (_startedIn is not null) start.Environment[AlUmmahNow.Data.Database.ImportDbConnection.DataDirectoryKey] = _startedIn;

            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += OnServiceOutputReceived;
            process.ErrorDataReceived += OnServiceErrorReceived;
            process.Exited += OnServiceExited;
            lock (_errorTail) _errorTail.Clear();
            try
            {
                process.Start();
                _serviceProcess = process;
                _processStartedAt = DateTimeOffset.UtcNow;
                _processAnswered = false;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (OperatingSystem.IsWindows())
                {
                    try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        _logger.LogDebug(ex, "Could not lower the background scanner's priority.");
                    }
                }
                _logger.LogInformation("Started scanner process {ProcessId} on port {Port}", process.Id, uri.Port);
                return process;
            }
            catch
            {
                if (_serviceProcess != process) process.Dispose();
                throw;
            }
        }

        private bool Fail(string reason, string detail, ServiceHealthStatus status = ServiceHealthStatus.Error)
        {
            FailureReason = reason;
            FailureDetail = detail;
            _logger.LogWarning("Scanner unavailable ({Reason}): {Detail}", reason, detail);
            UpdateServiceStatus(status);
            return false;
        }

        public async Task<bool> IsServiceRunningAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await _httpClient.GetAsync($"{_serviceUrl}/health", timeout.Token);
                if (!response.IsSuccessStatusCode) return false;
                var health = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
                return health.TryGetProperty("service", out var service) && service.GetString() == "FileScanService";
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Health check failed for FileScanService");
                return false;
            }
        }

        /// <summary>
        /// Stops the managed FileScanService if it's running
        /// </summary>
        /// <returns>True if service was stopped successfully, false otherwise</returns>
        /// <summary>The app is ending or this manager was disposed: no new scanner start or recovery error should be reported.</summary>
        internal bool IsClosed
        {
            get { lock (_lockObject) return _closed || _isDisposed; }
        }

        /// <summary>The app is ending: the service is not started any more.</summary>
        public void Close()
        {
            lock (_lockObject) _closed = true;
        }

        public Task<bool> StopServiceAsync() => StopServiceAsync(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

        /// <param name="asked">How long it may take to end once it is told to; then it is killed, with what it started</param>
        /// <param name="killed">How long the kill may take</param>
        public async Task<bool> StopServiceAsync(TimeSpan asked, TimeSpan killed)
        {
            Process process;
            lock (_lockObject)
            {
                // One that is still starting is stopped too
                if (_serviceProcess is not { } started)
                {
                    _logger.LogInformation("No managed FileScanService to stop");
                    return true;
                }

                if (started.HasExited)
                {
                    _logger.LogInformation("FileScanService process has already exited");
                    CleanupProcess();
                    return true;
                }
                process = started;
                // Its end is this stop's, which waits on the process: nothing disposes it meanwhile
                process.Exited -= OnServiceExited;
            }

            try
            {
                _logger.LogInformation("Stopping FileScanService...");
                UpdateServiceStatus(ServiceHealthStatus.Stopping);

                // Try graceful shutdown first
                try
                {
                    // Not on this thread: a process that does not read could block the write
                    await Task.Run(() =>
                    {
                        process.StandardInput.WriteLine("exit");
                        process.StandardInput.Close();
                    }).WaitAsync(asked);

                    if (await WaitForProcessExitAsync(process, asked))
                    {
                        _logger.LogInformation("FileScanService stopped gracefully");
                        UpdateServiceStatus(ServiceHealthStatus.Stopped);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Graceful shutdown failed, attempting force kill");
                }

                // Force kill if graceful shutdown failed
                try
                {
                    process.Kill(entireProcessTree: true);
                    if (await WaitForProcessExitAsync(process, killed))
                    {
                        _logger.LogInformation("FileScanService stopped forcefully");
                        UpdateServiceStatus(ServiceHealthStatus.Stopped);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to kill FileScanService process");
                }

                _logger.LogError("Failed to stop FileScanService");
                UpdateServiceStatus(ServiceHealthStatus.Error);
                return false;
            }
            finally
            {
                lock (_lockObject)
                {
                    if (process.HasExited) CleanupProcess();
                    else process.Exited += OnServiceExited;
                }
            }
        }

        /// <summary>
        /// Gets detailed service information including singleton status
        /// </summary>
        /// <returns>Service information object</returns>
        public async Task<ServiceInfo> GetServiceInfoAsync()
        {
            var isRunning = await IsServiceRunningAsync();
            ServiceSingletonInfo? singletonInfo = null;
            
            // Try to get singleton information from the service
            if (isRunning)
            {
                try
                {
                    var response = await _httpClient.GetAsync($"{_serviceUrl}/singleton");
                    if (response.IsSuccessStatusCode)
                    {
                        var content = await response.Content.ReadAsStringAsync();
                        var singletonData = System.Text.Json.JsonSerializer.Deserialize<ServiceSingletonResponse>(content, 
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        singletonInfo = singletonData?.LockInfo;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not retrieve singleton information from service");
                }
            }
            
            lock (_lockObject)
            {
                return new ServiceInfo
                {
                    Url = _serviceUrl,
                    Status = _currentStatus,
                    IsRunning = isRunning,
                    IsManaged = _serviceProcess is { HasExited: false },
                    ProcessId = _serviceProcess?.Id,
                    HasExited = _serviceProcess?.HasExited ?? true,
                    LastHealthCheck = DateTime.Now,
                    SingletonInfo = singletonInfo
                };
            }
        }

        private const string ScannerName = "AlUmmahNow.FileScanService";
        private static string ScannerExecutableName => OperatingSystem.IsWindows() ? ScannerName + ".exe" : ScannerName;

        private static string BundledScannerExecutable()
        {
            // Uno puts managed assemblies in Contents/Resources. The launcher and helper live in Contents/MacOS.
            var directory = OperatingSystem.IsMacOS()
                ? Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory
                : AppContext.BaseDirectory;
            return Path.Combine(directory, "scanner", ScannerExecutableName);
        }

        /// <summary>Search the installed scanner, then standalone and development builds.</summary>
        public static IEnumerable<string> ScannerCandidates(string? solutionDirectory)
        {
            yield return BundledScannerExecutable();
            var places = new List<string> { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
            foreach (var root in new[] { Path.Combine(Directory.GetCurrentDirectory(), ".."), solutionDirectory })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var configuration in new[] { "Release", "Debug" })
                    places.Add(Path.Combine(root, ScannerName, "bin", configuration, "net8.0"));
            }
            foreach (var place in places.Distinct())
            {
                yield return Path.Combine(place, ScannerExecutableName);
                yield return Path.Combine(place, ScannerName + ".dll");
            }
        }

        private static string QuoteArgument(string argument) =>
            argument.Contains(' ') && !argument.StartsWith('"') ? $"\"{argument}\"" : argument;

        /// <summary>
        /// Finds the FileScanService executable
        /// </summary>
        /// <returns>Path to executable or command to run with dotnet</returns>
        private string? FindServiceExecutable()
        {
#if UPDATE_TEST
            if (Environment.GetEnvironmentVariable("TOOLS_UPDATE_TEST_SCANNER") is { Length: > 0 } scanner) return scanner;
#endif
            // Use configured path if available
            if (!string.IsNullOrEmpty(_serviceExecutablePath))
            {
                if (File.Exists(_serviceExecutablePath))
                {
                    // Check if it's a .csproj file - if so, return dotnet run command
                    if (_serviceExecutablePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogDebug("Using configured FileScanService project: {Path}", _serviceExecutablePath);
                        return $"dotnet|run|--project|{Path.GetFullPath(_serviceExecutablePath)}";
                    }

                    _logger.LogDebug("Using configured FileScanService executable: {Path}", _serviceExecutablePath);
                    var full = Path.GetFullPath(_serviceExecutablePath);
                    return full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? $"dotnet|{full}" : full;
                }
                else
                {
                    _logger.LogWarning("Configured FileScanService executable not found: {Path}", _serviceExecutablePath);
                    // Continue with auto-detection as fallback
                }
            }

            foreach (var path in ScannerCandidates(FindSolutionDirectory()))
            {
                if (!File.Exists(path)) continue;
                _logger.LogDebug("Found FileScanService at: {Path}", path);
                var full = Path.GetFullPath(path);
                // A framework-dependent build ships only the .dll on some platforms; run it through dotnet
                return full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? $"dotnet|{full}" : full;
            }

            // Try to find project file for dotnet run
            var solutionDir = FindSolutionDirectory();
            if (!string.IsNullOrEmpty(solutionDir))
            {
                var projectPath = Path.Combine(solutionDir, "AlUmmahNow.FileScanService", "AlUmmahNow.FileScanService.csproj");
                if (File.Exists(projectPath))
                {
                    _logger.LogDebug("Found FileScanService project at: {Path}", projectPath);
                    return $"dotnet|run|--project|{projectPath}";
                }
            }

            _logger.LogError("FileScanService executable or project not found");
            return null;
        }

        /// <summary>
        /// Finds the solution directory by looking for .sln files
        /// </summary>
        /// <returns>Solution directory path or null</returns>
        private string? FindSolutionDirectory()
        {
            var currentDir = new DirectoryInfo(Directory.GetCurrentDirectory());

            while (currentDir != null)
            {
                if (currentDir.GetFiles("*.sln").Any())
                {
                    return currentDir.FullName;
                }
                currentDir = currentDir.Parent;
            }

            return null;
        }

        /// <summary>
        /// Waits for a process to exit with timeout
        /// </summary>
        private async Task<bool> WaitForProcessExitAsync(Process process, TimeSpan timeout)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                while (!process.HasExited && !cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(100, cts.Token);
                }
                return process.HasExited;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>
        /// Updates the service status and notifies listeners
        /// </summary>
        private void UpdateServiceStatus(ServiceHealthStatus newStatus)
        {
            if (_currentStatus == newStatus) return;

            var previousStatus = _currentStatus;
            _currentStatus = newStatus;

            _logger.LogInformation("FileScanService status changed: {PreviousStatus} -> {NewStatus}", 
                previousStatus, newStatus);

            ServiceStatusChanged?.Invoke(this, new ServiceStatusChangedEventArgs
            {
                PreviousStatus = previousStatus,
                CurrentStatus = newStatus,
                Timestamp = DateTime.Now
            });
        }

        /// <summary>
        /// Handles service process output
        /// </summary>
        private void OnServiceOutputReceived(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                _logger.LogDebug("FileScanService: {Output}", e.Data);
            }
        }

        /// <summary>
        /// Handles service process errors
        /// </summary>
        private void OnServiceErrorReceived(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                _logger.LogWarning("FileScanService Error: {Error}", e.Data);
                if (!ReferenceEquals(sender, Volatile.Read(ref _serviceProcess))) return;
                var line = ScrubErrorLine(e.Data);
                lock (_errorTail)
                {
                    if (_errorTail.Count == ErrorTailLines) _errorTail.Dequeue();
                    _errorTail.Enqueue(line);
                }
            }
        }

        /// <summary>
        /// Notes that the scanner process ended. .NET raises Exited while it holds the Process's own lock, and this
        /// class calls into the Process under _lockObject: HasExited can raise Exited itself, and Dispose waits for
        /// that lock. So this handler never waits for _lockObject: when it did, a scanner that died while recovery
        /// checked or replaced it deadlocked both threads, and recovery never finished.
        /// </summary>
        private void OnServiceExited(object? sender, EventArgs e)
        {
            if (sender is not Process process || !ReferenceEquals(process, Volatile.Read(ref _serviceProcess))) return;
            _logger.LogWarning("Scanner process {ProcessId} exited with code {ExitCode}", process.Id, process.ExitCode);
        }

        /// <summary>
        /// Cleans up process resources
        /// </summary>
        private void CleanupProcess()
        {
            lock (_lockObject)
            {
                if (_serviceProcess != null)
                {
                    try
                    {
                        _serviceProcess.OutputDataReceived -= OnServiceOutputReceived;
                        _serviceProcess.ErrorDataReceived -= OnServiceErrorReceived;
                        _serviceProcess.Exited -= OnServiceExited;
                        _serviceProcess.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Error disposing service process");
                    }
                    finally
                    {
                        _serviceProcess = null;
                    }
                }
            }
        }

        /// <summary>
        /// Disposes of resources asynchronously
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try
            {
                Close();
                await StopServiceAsync();

                CleanupProcess();
                _httpClient?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error disposing FileScanServiceManager");
            }

            _logger.LogInformation("FileScanServiceManager disposed");
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes of resources synchronously (calls async version)
        /// </summary>
        public void Dispose()
        {
            // Synchronous dispose - calls async version
            // This is a compromise for IDisposable compatibility
            try
            {
                DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in synchronous dispose");
            }
        }
    }

    /// <summary>
    /// Service health status enumeration
    /// </summary>
    public enum ServiceHealthStatus
    {
        Unknown,
        Starting,
        Running,
        Stopping,
        Stopped,
        Error,
        NotFound
    }

    /// <summary>
    /// Event arguments for service status changes
    /// </summary>
    public class ServiceStatusChangedEventArgs : EventArgs
    {
        public ServiceHealthStatus PreviousStatus { get; set; }
        public ServiceHealthStatus CurrentStatus { get; set; }
        public DateTime Timestamp { get; set; }
    }

    /// <summary>
    /// Service information class
    /// </summary>
    public class ServiceInfo
    {
        public string Url { get; set; } = string.Empty;
        public ServiceHealthStatus Status { get; set; }
        public bool IsRunning { get; set; }
        public bool IsManaged { get; set; }
        public int? ProcessId { get; set; }
        public bool HasExited { get; set; }
        public DateTime LastHealthCheck { get; set; }
        public ServiceSingletonInfo? SingletonInfo { get; set; }
    }

    /// <summary>
    /// Singleton information from the service
    /// </summary>
    public class ServiceSingletonInfo
    {
        public int Port { get; set; }
        public string MutexName { get; set; } = string.Empty;
        public string LockFilePath { get; set; } = string.Empty;
        public bool IsLockHeld { get; set; }
        public int CurrentProcessId { get; set; }
        public string CurrentProcessName { get; set; } = string.Empty;
        public int? LockHolderProcessId { get; set; }
        public string? LockHolderProcessName { get; set; }
        public DateTime? LockHolderStartTime { get; set; }
        public string? LockHolderMachineName { get; set; }
    }

    /// <summary>
    /// Response from the service's singleton endpoint
    /// </summary>
    public class ServiceSingletonResponse
    {
        public bool Singleton { get; set; }
        public ServiceSingletonInfo? LockInfo { get; set; }
        public string Service { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
    }
}