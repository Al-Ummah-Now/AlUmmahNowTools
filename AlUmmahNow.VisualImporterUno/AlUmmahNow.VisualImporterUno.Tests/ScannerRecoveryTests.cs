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
