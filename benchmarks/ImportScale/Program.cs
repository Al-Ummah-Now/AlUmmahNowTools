using System.Diagnostics;
using AlUmmahNow.ToolsCore.Import;
using ImportScale;

if (args is ["fixture", var destination, var fixtureCount])
{
    ImportFixture.Create(destination, int.Parse(fixtureCount));
    return;
}

if (args is ["scan", var folder])
{
    using var memory = new MemorySample();
    var clock = Stopwatch.StartNew();
    var result = FolderScanner.Scan(folder, true, "en");
    memory.Print($"scan {result.Videos.Count} videos", clock.Elapsed);
    Console.WriteLine($"retained managed with scan results: {GC.GetTotalMemory(forceFullCollection: true) / 1048576d:F1} MiB");
    GC.KeepAlive(result);
    return;
}

if (args is ["upload", var source])
{
    const int queued = 1200, active = 64;
    var videos = FolderScanner.Scan(source, true, "en").Videos;
    var path = Path.Combine(Path.GetTempPath(), "import-scale-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    try
    {
        using var queue = new ImportQueue(Path.Combine(path, "queue.json"), [new MockUpload()]);
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(0, queued).Select(index =>
        {
            var item = QueueItem.For(videos[index % videos.Count], "fixture", "fixture", now.AddMilliseconds(index));
            foreach (var step in item.Steps.Where(step => index >= active || step.Kind != ImportStepKind.Upload))
                step.Status = StepStatus.Skipped;
            item.Paused = index >= active;
            if (item.Paused) item.Steps.First(step => step.Kind == ImportStepKind.Upload).Status = StepStatus.Pending;
            return item;
        }).ToArray();
        using var memory = new MemorySample();
        var clock = Stopwatch.StartNew();
        queue.Add(items);
        memory.Print($"enqueue {queued} videos", clock.Elapsed);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = 0;
        var events = 0;
        var observed = new HashSet<string>();
        var activeIds = items.Take(active).ToDictionary(item => item.Id);
        queue.Changed += id =>
        {
            Interlocked.Increment(ref events);
            if (id is null || !activeIds.TryGetValue(id, out var item) || item.Phase != ItemPhase.Done) return;
            lock (observed)
                if (observed.Add(id) && ++finished == active) done.SetResult();
        };
        clock.Restart();
        queue.Start();
        await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
        memory.Print($"mock upload {active} videos, {events} notifications, {active / clock.Elapsed.TotalSeconds:F1} videos/s", clock.Elapsed);
    }
    finally
    {
        Directory.Delete(path, recursive: true);
    }
    return;
}

throw new ArgumentException("Use fixture <folder> <count>, scan <folder>, or upload <folder>.");

sealed class MockUpload : IImportStep
{
    public ImportStepKind Kind => ImportStepKind.Upload;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        // Deterministic simulated network delay, with the two checkpoints made by each TUS patch.
        for (var chunk = 1; chunk <= 8; chunk++)
        {
            context.Save();
            await Task.Delay(2, ct);
            item.UploadOffset = chunk * 1024 * 1024;
            context.Save();
            context.Progress(chunk / 8d);
        }
        return StepResult.Done;
    }
}

sealed class MemorySample : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly System.Threading.Timer _timer;
    private long _workingSet;
    private long _managed;
    private readonly object _gate = new();

    public MemorySample() => _timer = new(_ => Sample(), null, 0, 10);

    private void Sample()
    {
        lock (_gate)
        {
            _process.Refresh();
            _workingSet = Math.Max(_workingSet, _process.WorkingSet64);
            _managed = Math.Max(_managed, GC.GetTotalMemory(forceFullCollection: false));
        }
    }

    public void Print(string label, TimeSpan elapsed)
    {
        Sample();
        lock (_gate)
            Console.WriteLine($"{label}: {elapsed.TotalSeconds:F3} s, peak RSS {_workingSet / 1048576d:F1} MiB, peak managed {_managed / 1048576d:F1} MiB");
    }

    public void Dispose()
    {
        using var stopped = new ManualResetEvent(false);
        _timer.Dispose(stopped);
        stopped.WaitOne();
        _process.Dispose();
    }
}
