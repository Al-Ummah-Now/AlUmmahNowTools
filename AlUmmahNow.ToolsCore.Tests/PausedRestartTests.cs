using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Pause all and restart (Settings, the forced update screen): the work stops and is saved before the app goes, and nothing done is lost.</summary>
public sealed class PausedRestartTests : IDisposable
{
    private readonly string _path = Path.Combine(Temp.Folder(), "queue.json");
    private ImportQueue? _queue;

    public void Dispose() => _queue?.Dispose();

    private static ScannedVideo Video(string name) =>
        new(Path.Combine(Path.GetTempPath(), name), 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = name }, Array.Empty<ScanNote>());

    /// <summary>A queue with a finished file, one whose upload has sent 4 of its bytes and still runs, and one that waits.</summary>
    private async Task<(ImportQueue Queue, ScriptedStep Upload, QueueItem Done, QueueItem Uploading, QueueItem Waiting)> Running(Func<CancellationToken, Task>? stop = null)
    {
        var upload = new ScriptedStep(ImportStepKind.Upload, async (item, context, ct) =>
        {
            item.UploadOffset = 4;
            context.Save();
            await (stop is null ? Task.Delay(Timeout.Infinite, ct) : stop(ct));
            return StepResult.Done;
        });
        var queue = _queue = Open(upload);
        queue.SetParallel(ImportStepKind.Upload, 1);
        QueueItem File(string name, bool done)
        {
            var item = QueueItem.For(Video(name), "b1", "ch1", DateTimeOffset.UtcNow);
            foreach (var step in item.Steps.Where(s => s.Status == StepStatus.Pending && (done || s.Kind < ImportStepKind.Upload))) step.Status = StepStatus.Done;
            return item;
        }
        var (first, second, third) = (File("a.mp4", true), File("b.mp4", false), File("c.mp4", false));
        queue.Add([first, second, third]);
        await Temp.WaitUntil(() => { queue.Pump(); return upload.Running == 1; });
        return (queue, upload, first, second, third);
    }

    private ImportQueue Open(ScriptedStep step) => new(_path, ImportQueueTests.All(step), time: TimeProvider.System);

    [Fact]
    public async Task It_restarts_once_every_step_has_stopped_and_what_was_done_is_there_after_it()
    {
        var (queue, upload, done, uploading, waiting) = await Running();
        var runningAtRestart = -1;
        var restart = new PausedRestart(() => queue, () => queue.HasRunningSteps, () => false, () =>
        {
            runningAtRestart = upload.Running;
            return Task.FromResult(true);
        });

        Assert.Equal(PausedRestartResult.Restarting, await restart.RunAsync(pause: true));

        Assert.Equal(0, runningAtRestart);
        Assert.False(restart.Working);
        queue.Dispose();
        // The new version opens the same queue
        var again = new ScriptedStep(ImportStepKind.Upload, (item, _, _) => { Assert.Equal(4, item.UploadOffset); return Task.FromResult(StepResult.Done); });
        using var reopened = Open(again);
        Assert.True(reopened.AllPaused);
        Assert.Equal(ItemPhase.Done, reopened.Find(done.Id)!.Phase);
        Assert.Equal((ItemPhase.Paused, ImportStepKind.Upload, 4L), (reopened.Find(uploading.Id)!.Phase, reopened.Find(uploading.Id)!.CurrentStep!.Kind, reopened.Find(uploading.Id)!.UploadOffset));
        Assert.Equal(ItemPhase.Paused, reopened.Find(waiting.Id)!.Phase);
        Assert.Equal(0, reopened.Pump());
        reopened.ResumeAll();
        await Temp.WaitUntil(() => { reopened.Pump(); return reopened.Find(uploading.Id)!.Phase == ItemPhase.Done; });
        Assert.DoesNotContain(reopened.Find(uploading.Id)!.Steps, s => s.Status == StepStatus.Failed);
    }

    [Fact]
    public async Task A_step_that_finishes_while_it_is_being_paused_keeps_its_result()
    {
        var sent = new TaskCompletionSource();
        var (queue, _, _, uploading, _) = await Running(_ => sent.Task);
        var restart = new PausedRestart(() => queue, () => queue.HasRunningSteps, () => false, () => Task.FromResult(!queue.HasRunningSteps));

        var run = restart.RunAsync(pause: true);
        await Temp.WaitUntil(() => queue.AllPaused);
        Assert.True(restart.Working);
        sent.SetResult();

        Assert.Equal(PausedRestartResult.Restarting, await run);
        Assert.Equal(StepStatus.Done, uploading.Steps.Single(s => s.Kind == ImportStepKind.Upload).Status);
    }

    [Fact]
    public async Task A_step_that_does_not_stop_in_time_keeps_the_app_open()
    {
        var stuck = new TaskCompletionSource();
        var (queue, _, _, _, _) = await Running(_ => stuck.Task);
        var restart = new PausedRestart(() => queue, () => queue.HasRunningSteps, () => false, () => Task.FromResult(!queue.HasRunningSteps), TimeSpan.FromMilliseconds(200));

        Assert.Equal(PausedRestartResult.StillRunning, await restart.RunAsync(pause: true));

        // And it can be asked for again once it has
        stuck.SetResult();
        Assert.Equal(PausedRestartResult.Restarting, await restart.RunAsync(pause: true));
    }

    [Fact]
    public async Task Another_open_copy_refuses_it_before_anything_is_paused()
    {
        var (queue, upload, _, _, _) = await Running();
        var asked = 0;
        var restart = new PausedRestart(() => queue, () => queue.HasRunningSteps, () => true, () => { asked++; return Task.FromResult(false); });

        Assert.Equal(PausedRestartResult.OtherCopy, await restart.RunAsync(pause: true));

        Assert.Equal((0, false, 1), (asked, queue.AllPaused, upload.Running));
    }

    [Fact]
    public async Task A_second_press_while_one_is_under_way_does_nothing()
    {
        var going = new TaskCompletionSource<bool>();
        var asked = 0;
        var changes = new List<bool>();
        PausedRestart restart = null!;
        restart = new PausedRestart(() => null, () => false, () => false, () => { asked++; return going.Task; });
        restart.Changed += () => changes.Add(restart.Working);

        var first = restart.RunAsync(pause: false);
        Assert.Null(await restart.RunAsync(pause: true));
        going.SetResult(false);

        Assert.Equal(PausedRestartResult.Refused, await first);
        Assert.Equal(1, asked);
        Assert.Equal([true, false], changes);
    }
}
