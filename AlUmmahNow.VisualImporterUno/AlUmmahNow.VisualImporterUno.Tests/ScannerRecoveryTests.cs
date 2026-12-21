using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using AlUmmahNow.Data.Models.FileScanning;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class ScannerRecoveryTests
{
    [Fact]
    public async Task Scanner_off_skips_connection_and_manual_import_can_run_then_toggle_on_and_off()
    {
        var state = new ScannerTestState();
        await using var host = ScannerTestHost.Build(state);
        await host.StartAsync();
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, host.Urls.Single())
        {
            StartAutomatically = false
        };
        var reports = new List<string>();
        await using var scanner = new FileScanSignalRClient(manager.ServiceUrl, manager, null, (kind, _) => reports.Add(kind));

        await scanner.StartWhenConfiguredAsync();
        Assert.False(scanner.IsEnabled);
        Assert.Equal(ServiceStatus.Stopped, scanner.GetServiceStatus());
        Assert.Empty(state.Connections);
        Assert.Equal(0, state.HealthChecks);
        Assert.Empty(reports);

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "video.mp4"), [1, 2, 3]);
            var video = Assert.Single(FolderScanner.Scan(dir.FullName, false, null).Videos);
            using var queue = new ImportQueue(Path.Combine(dir.FullName, "queue.json"), [new FinishImport()]);
            queue.Add([QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow)]);
            queue.Start();
            await UntilAsync(() => queue.Items.Single().CurrentStep == null);
        }
        finally
        {
            dir.Delete(recursive: true);
        }

        Assert.True(await scanner.EnableAsync());
        Assert.Equal(ServiceStatus.Connected, scanner.GetServiceStatus());
        Assert.Single(state.Connections);
        Assert.True(await scanner.DisableAsync());
        await UntilAsync(() => state.Connections.IsEmpty);
        Assert.Equal(ServiceStatus.Stopped, scanner.GetServiceStatus());
        Assert.Empty(reports);
    }

    [Fact]
    public async Task Transport_drop_reconnects_and_reads_the_same_scan_session()
    {
        var session = new ScanSessionDto { Id = Guid.NewGuid(), Status = "InProgress" };
        var state = new ScannerTestState { Sessions = [session] };
        await using var host = ScannerTestHost.Build(state);
        await host.StartAsync();
        await using var scanner = new FileScanSignalRClient(host.Urls.Single());
        Assert.True(await scanner.EnableAsync());
        Assert.Equal(session.Id, Assert.Single(await scanner.GetAllSessionsAsync()).Id);

        var reconnected = AfterReconnect(scanner);
        var original = Assert.Single(state.Connections);
        original.Value.Abort();
        session.Status = "Completed";

        await reconnected.WaitAsync(TimeSpan.FromSeconds(10));
        await UntilAsync(() => !state.Connections.ContainsKey(original.Key));
        Assert.NotEqual(original.Key, Assert.Single(state.Connections).Key);
        var completed = Assert.Single(await scanner.GetAllSessionsAsync());
        Assert.Equal(session.Id, completed.Id);
        Assert.Equal("Completed", completed.Status);
    }

    [Fact]
    public async Task Killed_managed_process_is_replaced_and_the_client_reconnects()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var testAssembly = typeof(ScannerTestHost).Assembly.Location;
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, $"http://127.0.0.1:{port}", testAssembly);
        await using var scanner = new FileScanSignalRClient(manager.ServiceUrl, manager, null, null);
        Assert.True(await scanner.EnableAsync());
        var reconnected = AfterReconnect(scanner);
        var initial = await manager.GetServiceInfoAsync();
        using var process = Process.GetProcessById(initial.ProcessId!.Value);
        process.Kill();
        await process.WaitForExitAsync();
        await reconnected.WaitAsync(TimeSpan.FromSeconds(15));
        var replacement = await manager.GetServiceInfoAsync();
        Assert.True(replacement.IsRunning);
        Assert.True(replacement.IsManaged);
        Assert.NotEqual(initial.ProcessId, replacement.ProcessId);
        Assert.Empty(await scanner.GetAllSessionsAsync());
    }

    /// <summary>
    /// Production reported only "Scanner process exited with code 4", which could not say why. A scanner that ends
    /// now has its exit code and its last error lines in the report, without paths or quoted names.
    /// </summary>
    [Fact]
    public async Task A_scanner_that_ends_at_startup_reports_its_exit_code_and_error_lines_without_paths()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            // Stands in for a scanner whose database setup failed: it writes to its error output and exits with 4
            string script;
            if (OperatingSystem.IsWindows())
            {
                script = Path.Combine(dir.FullName, "scanner.cmd");
                await File.WriteAllTextAsync(script,
                    "@echo off\r\n" +
                    "echo Could not open C:\\Users\\someone\\AppData\\Local\\AlUmmahNow\\Tools\\filescan.db 1>&2\r\n" +
                    "echo scanner-failure: database SqliteException 14/14 1>&2\r\n" +
                    "exit /b 4\r\n");
            }
            else
            {
                script = Path.Combine(dir.FullName, "scanner.sh");
                await File.WriteAllTextAsync(script,
                    "#!/bin/sh\n" +
                    "echo 'Could not open /Users/someone/Library/AlUmmahNow/Tools/filescan.db' >&2\n" +
                    "echo 'scanner-failure: database SqliteException 14/14' >&2\n" +
                    "exit 4\n");
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, $"http://127.0.0.1:{port}", script);
            // The stand-in ends at once; the budget is only headroom for a busy test machine
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            Assert.False(await manager.EnsureServiceRunningAsync(timeout.Token));

            Assert.Equal("Scanner_ReasonDatabase", manager.FailureReason);
            Assert.StartsWith("Scanner process exited with code 4; stderr: ", manager.FailureDetail);
            Assert.EndsWith("scanner-failure: database SqliteException 14/14", manager.FailureDetail);
            Assert.DoesNotContain("someone", manager.FailureDetail);
            Assert.DoesNotContain("filescan.db", manager.FailureDetail);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(@"Could not open C:\Users\someone\x.db now", "Could not open <path> now")]
    [InlineData("Could not open /home/someone/x.db now", "Could not open <path> now")]
    [InlineData(@"Share \\server\videos\a.mp4 failed", "Share <path> failed")]
    [InlineData("Login failed for user 'someone'.", "Login failed for user <text>.")]
    [InlineData("scanner-failure: database SqlException 2 <- Win32Exception", "scanner-failure: database SqlException 2 <- Win32Exception")]
    public void Scanner_error_lines_lose_paths_and_quoted_names(string line, string reported) =>
        Assert.Equal(reported, FileScanServiceManager.ScrubErrorLine(line));

    [Fact]
    public async Task The_exit_handler_returns_while_the_manager_holds_its_lock()
    {
        // .NET raises Process.Exited inside the Process's own lock, and the manager disposes a Process inside
        // its lock. An exit handler that waited for the manager's lock deadlocked recovery after a scanner died.
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, "http://127.0.0.1:9");
        var managerLock = typeof(FileScanServiceManager)
            .GetField("_lockObject", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        var onExited = typeof(FileScanServiceManager)
            .GetMethod("OnServiceExited", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            lock (managerLock)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });
        holder.Start();
        try
        {
            held.Wait();
            using var exited = Process.GetCurrentProcess();
            var handled = Task.Run(() => onExited.Invoke(manager, [exited, EventArgs.Empty]));
            var first = await Task.WhenAny(handled, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(first == handled, "The exit handler waited for the manager's lock");
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    [Fact]
    public async Task Recovery_timeout_reports_TimeoutException_never_TaskCanceledException()
    {
        // A TCP listener that accepts connections and never replies forces HubConnection.StartAsync to hit the attempt/recovery timeout.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopAccept = new CancellationTokenSource();
        var sockets = new List<Socket>();
        var acceptLoop = Task.Run(async () =>
        {
            while (!stopAccept.IsCancellationRequested)
            {
                try { sockets.Add(await listener.AcceptSocketAsync(stopAccept.Token)); }
                catch (OperationCanceledException) { break; }
            }
        });
        try
        {
            var reports = new List<(string Kind, Exception Error)>();
            await using var scanner = new FileScanSignalRClient(
                $"http://127.0.0.1:{port}",
                manager: null,
                logger: null,
                report: (kind, error) => reports.Add((kind, error)),
                recoveryTimeout: TimeSpan.FromMilliseconds(350),
                attemptTimeout: TimeSpan.FromMilliseconds(120),
                retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(50)]);

            Assert.False(await scanner.EnableAsync());
            var reported = Assert.Single(reports);
            Assert.Equal("scanner_recovery_failed", reported.Kind);
            Assert.IsType<TimeoutException>(reported.Error);
            Assert.DoesNotContain("A task was canceled", reported.Error.Message);
            Assert.Equal(ServiceStatus.NotAvailable, scanner.GetServiceStatus());
        }
        finally
        {
            stopAccept.Cancel();
            listener.Stop();
            foreach (var s in sockets) s.Dispose();
            await acceptLoop;
        }
    }

    [Fact]
    public async Task Backoff_timeout_preserves_prior_failure_instead_of_overwriting_with_TaskCanceledException()
    {
        // Grab an unused loopback port so attempt 1 fails immediately with a connection error,
        // then the recovery budget expires while waiting for retry delay 2.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var reports = new List<(string Kind, Exception Error)>();
        await using var scanner = new FileScanSignalRClient(
            $"http://127.0.0.1:{port}",
            manager: null,
            logger: null,
            report: (kind, error) => reports.Add((kind, error)),
            recoveryTimeout: TimeSpan.FromMilliseconds(250),
            attemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.Zero, TimeSpan.FromSeconds(10)]);

        Assert.False(await scanner.EnableAsync());
        var reported = Assert.Single(reports);
        Assert.Equal("scanner_recovery_failed", reported.Kind);
        Assert.IsNotType<TaskCanceledException>(reported.Error);
        Assert.IsNotType<OperationCanceledException>(reported.Error);
    }

    [Fact]
    public async Task Closing_manager_or_disabling_client_during_recovery_does_not_report_an_error()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var reports = new List<(string Kind, Exception Error)>();
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, $"http://127.0.0.1:{port}");
        await using var scanner = new FileScanSignalRClient(
            manager.ServiceUrl,
            manager,
            logger: null,
            report: (kind, error) => reports.Add((kind, error)),
            recoveryTimeout: TimeSpan.FromSeconds(10),
            attemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5)]);

        // App closing calls manager.Close() before scanner.DisposeAsync().
        manager.Close();
        Assert.False(await scanner.EnableAsync());
        Assert.Empty(reports);

        // Disabling while recovery is in backoff cancels silently with no error report.
        await using var scanner2 = new FileScanSignalRClient(
            $"http://127.0.0.1:{port}",
            manager: null,
            logger: null,
            report: (kind, error) => reports.Add((kind, error)),
            recoveryTimeout: TimeSpan.FromSeconds(10),
            attemptTimeout: TimeSpan.FromSeconds(5),
            retryDelays: [TimeSpan.Zero, TimeSpan.FromSeconds(5)]);

        var enableTask = scanner2.EnableAsync();
        await Task.Delay(100);
        await scanner2.DisableAsync(stopService: false);
        Assert.False(await enableTask);
        Assert.Empty(reports);
    }

    [Fact]
    public void A_scanner_that_has_not_answered_yet_is_waited_for_inside_its_grace_and_not_after()
    {
        var grace = FileScanServiceManager.StartupGrace;
        Assert.True(FileScanServiceManager.StillStarting(alive: true, answered: false, age: TimeSpan.FromSeconds(50)));
        Assert.True(FileScanServiceManager.StillStarting(alive: true, answered: false, age: grace - TimeSpan.FromSeconds(1)));
        Assert.False(FileScanServiceManager.StillStarting(alive: true, answered: false, age: grace));
        // One that answered before and hangs now is stuck, not starting; a dead one is not starting either
        Assert.False(FileScanServiceManager.StillStarting(alive: true, answered: true, age: TimeSpan.FromSeconds(50)));
        Assert.False(FileScanServiceManager.StillStarting(alive: false, answered: false, age: TimeSpan.FromSeconds(50)));
    }

    [Fact]
    public async Task A_manager_that_started_nothing_is_not_starting_up()
    {
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance);
        Assert.False(manager.IsStartingUp);
    }

    [Fact]
    public void Recovery_budget_covers_a_slow_scanner_start_over_all_four_attempts()
    {
        // A scanner's database setup has taken over a minute on a slow machine (recovery timeouts while starting it)
        Assert.True(FileScanSignalRClient.DefaultRecoveryTimeout >= TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task Hung_managed_process_is_stopped_and_replaced_during_recovery_instead_of_timing_out()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var testAssembly = typeof(ScannerTestHost).Assembly.Location;
        var reports = new List<(string Kind, Exception Error)>();
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, $"http://127.0.0.1:{port}", testAssembly);
        await using var scanner = new FileScanSignalRClient(
            manager.ServiceUrl,
            manager,
            logger: null,
            report: (kind, error) => reports.Add((kind, error)),
            recoveryTimeout: TimeSpan.FromSeconds(30),
            attemptTimeout: TimeSpan.FromSeconds(15),
            retryDelays: [TimeSpan.Zero, TimeSpan.FromMilliseconds(200)]);

        Assert.True(await scanner.EnableAsync());
        var initial = await manager.GetServiceInfoAsync();
        Assert.NotNull(initial.ProcessId);

        var reconnected = AfterReconnect(scanner);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var wedgeResponse = await http.PostAsync($"http://127.0.0.1:{port}/test/wedge", content: null);
        Assert.True(wedgeResponse.IsSuccessStatusCode);

        await reconnected.WaitAsync(TimeSpan.FromSeconds(25));
        var replacement = await manager.GetServiceInfoAsync();
        Assert.True(replacement.IsRunning);
        Assert.True(replacement.IsManaged);
        Assert.NotEqual(initial.ProcessId, replacement.ProcessId);
        Assert.DoesNotContain(reports, r => r.Kind == "scanner_recovery_failed");
        Assert.Empty(await scanner.GetAllSessionsAsync());
    }

    [Fact]
    public void Loopback_scanner_and_hub_bypass_http_and_websocket_proxies()
    {
        foreach (var loopback in new[] { "http://localhost:47923", "http://127.0.0.1:47923", "http://[::1]:47923" })
        {
            using var handler = FileScanServiceManager.CreateHttpHandler(loopback);
            Assert.False(handler.UseProxy);

            var options = new Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions();
            FileScanSignalRClient.ConfigureHubConnection(options, $"{loopback}/scanHub");
            Assert.NotNull(options.HttpMessageHandlerFactory);
            using var clientHandler = new HttpClientHandler { UseProxy = true };
            options.HttpMessageHandlerFactory!(clientHandler);
            Assert.False(clientHandler.UseProxy);
            using var socketsHandler = new SocketsHttpHandler { UseProxy = true };
            options.HttpMessageHandlerFactory!(socketsHandler);
            Assert.False(socketsHandler.UseProxy);

            Assert.NotNull(options.WebSocketConfiguration);
            using var ws = new System.Net.WebSockets.ClientWebSocket();
            ws.Options.Proxy = new WebProxy("http://127.0.0.1:8888");
            options.WebSocketConfiguration!(ws.Options);
            Assert.Null(ws.Options.Proxy);
        }

        using var remoteHandler = FileScanServiceManager.CreateHttpHandler("http://scanner.example.internal:47923");
        Assert.True(remoteHandler.UseProxy);

        var remoteOptions = new Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions();
        FileScanSignalRClient.ConfigureHubConnection(remoteOptions, "http://scanner.example.internal:47923/scanHub");
        Assert.Null(remoteOptions.HttpMessageHandlerFactory);
        Assert.Null(remoteOptions.WebSocketConfiguration);
    }

    [Fact]
    public async Task Slow_scanner_start_near_attempt_timeout_still_gets_a_full_hub_connection_budget()
    {
        // Service health check takes 750ms (out of a 1.1s attempt budget), then hub connect itself takes 550ms.
        // A shared attempt token (750ms + 550ms > 1.1s) would cancel mid-handshake; separate budgets succeed on attempt 1.
        var firstHealthCheck = 1;
        var state = new ScannerTestState
        {
            BeforeHealthAsync = async ct =>
            {
                if (Interlocked.Exchange(ref firstHealthCheck, 0) == 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(750), ct);
                return true;
            },
            ConnectDelay = TimeSpan.FromMilliseconds(550),
        };
        await using var host = ScannerTestHost.Build(state);
        await host.StartAsync();

        var reports = new List<(string Kind, Exception Error)>();
        await using var manager = new FileScanServiceManager(NullLogger<FileScanServiceManager>.Instance, host.Urls.Single());
        await using var scanner = new FileScanSignalRClient(
            manager.ServiceUrl,
            manager,
            logger: null,
            report: (kind, error) => reports.Add((kind, error)),
            recoveryTimeout: TimeSpan.FromSeconds(5),
            attemptTimeout: TimeSpan.FromMilliseconds(1100),
            retryDelays: [TimeSpan.Zero]);

        Assert.True(await scanner.EnableAsync());
        Assert.Equal(ServiceStatus.Connected, scanner.GetServiceStatus());
        Assert.Empty(reports);
    }

    private static Task AfterReconnect(FileScanSignalRClient scanner)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnecting = false;
        scanner.ServiceStatusChanged += (_, change) =>
        {
            if (change.Status == ServiceStatus.Reconnecting) reconnecting = true;
            if (change.Status == ServiceStatus.Connected && reconnecting) completion.TrySetResult();
        };
        return completion.Task;
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(25, timeout.Token);
    }

    private sealed class FinishImport : IImportStep
    {
        public ImportStepKind Kind => ImportStepKind.Hash;

        public Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct) =>
            Task.FromResult(StepResult.SkipRest);
    }
}
