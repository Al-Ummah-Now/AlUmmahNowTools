using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Pause new uploads (also "stop after the current files"): what runs finishes, nothing that has not started starts, and
/// Resume uploads goes on from there. It is kept over a restart and sits beside Pause all.
/// </summary>
public class PauseNewTests
{
    private static ScannedVideo Video(string name) =>
        new(Path.Combine(Path.GetTempPath(), name), 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = name }, Array.Empty<ScanNote>());

    /// <summary>A queue whose hash step waits on a gate per file, one hash at a time; every other step is done at once.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly string Path = System.IO.Path.Combine(Temp.Folder(), "queue.json");
        public readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        public readonly Dictionary<string, TaskCompletionSource> Gates = new();
        public ScriptedStep Hash = null!;
        public ImportQueue Queue;

        public Rig() => Queue = Open();

        public ImportQueue Open()
        {
            Hash = new ScriptedStep(ImportStepKind.Hash, async (item, _, ct) =>
            {
                TaskCompletionSource gate;
                lock (Gates)
                {
                    if (!Gates.TryGetValue(item.Video.FileName, out gate!)) Gates[item.Video.FileName] = gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                await gate.Task.WaitAsync(ct);
                return StepResult.Done;
            });
            var queue = new ImportQueue(Path, ImportQueueTests.All(Hash));
            queue.SetParallel(ImportStepKind.Hash, 1);
            return queue;
        }

        public QueueItem File(string name, int order = 0) => QueueItem.For(Video(name), "b1", "ch1", Now.AddSeconds(order));

        public void Release(string name)
        {
            lock (Gates)
            {
                if (!Gates.TryGetValue(name, out var gate)) Gates[name] = gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                gate.TrySetResult();
            }
        }

        public void ReleaseAll(params string[] names)
        {
            foreach (var name in names) Release(name);
        }

        public Task Until(Func<bool> done) => Temp.WaitUntil(() =>
        {
            Queue.Pump();
            return done();
        });

        public void Dispose() => Queue.Dispose();
    }

    private static void AssertHeld(QueueItem item)
    {
        Assert.Equal(ItemPhase.Held, item.Phase);
        Assert.False(item.Started);
        // Held is no failure and no pause: the row offers Pause and nothing else
        Assert.Equal((true, false, false), (item.CanPause, item.CanResume, item.CanRetry));
        Assert.All(item.Steps, s => Assert.Equal(0, s.Attempts));
    }

    [Fact]
    public async Task The_running_file_finishes_and_the_queued_ones_wait_until_resume()
    {
        using var rig = new Rig();
        var (a, b, c) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1), rig.File("c.mp4", 2));
        rig.Queue.Add(new[] { a, b, c });
        await rig.Until(() => rig.Hash.Running == 1);
        Assert.Equal(ItemPhase.Running, a.Phase);

        rig.Queue.PauseNew();
        rig.Queue.PauseNew();
        Assert.True(rig.Queue.NewPaused);
        // The running step is not stopped
        Assert.Equal(ItemPhase.Running, a.Phase);
        AssertHeld(b);
        AssertHeld(c);
        // Not removed, not failed
        Assert.Equal(3, rig.Queue.Count);

        // It finishes every step of its own, not only the one it was on
        rig.Release("a.mp4");
        await rig.Until(() => a.Phase == ItemPhase.Done);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(1, rig.Hash.Runs);
        AssertHeld(b);
        AssertHeld(c);

        rig.Queue.ResumeNew();
        rig.Queue.ResumeNew();
        Assert.False(rig.Queue.NewPaused);
        Assert.Equal(ItemPhase.Waiting, c.Phase);
        rig.ReleaseAll("b.mp4", "c.mp4");
        await rig.Until(() => b.Phase == ItemPhase.Done && c.Phase == ItemPhase.Done);
        // In their order in the queue
        Assert.True(b.Log.First(l => l.Code == "started").At <= c.Log.First(l => l.Code == "started").At);
    }

    [Fact]
    public async Task A_file_between_two_steps_has_started_and_goes_on()
    {
        using var rig = new Rig();
        var midway = rig.File("a.mp4");
        midway.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        var fresh = rig.File("b.mp4", 1);
        rig.Queue.PauseNew();
        rig.Queue.Add(new[] { midway, fresh });

        Assert.True(midway.Started);
        Assert.Equal(ItemPhase.Waiting, midway.Phase);
        AssertHeld(fresh);
        await rig.Until(() => midway.Phase == ItemPhase.Done);
        AssertHeld(fresh);
        Assert.Equal(0, rig.Hash.Runs);
    }

    [Fact]
    public async Task Files_added_while_it_is_on_wait_and_nothing_starts()
    {
        using var rig = new Rig();
        rig.Queue.PauseNew();
        var added = rig.File("a.mp4");
        rig.Queue.Add(new[] { added });
        AssertHeld(added);
        Assert.Equal(0, rig.Queue.Pump());
        Assert.Equal(0, QuitGuard.ActiveFiles(rig.Queue.Items));

        rig.Queue.ResumeNew();
        rig.Release("a.mp4");
        await rig.Until(() => added.Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task It_is_kept_over_a_restart_and_the_queue_with_it()
    {
        var rig = new Rig();
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Hash.Running == 1);
        rig.Queue.PauseNew();
        // Quit in the middle of a's hash
        Assert.True(await rig.Queue.StopAsync());
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        using var _ = rig;
        Assert.True(rig.Queue.NewPaused);
        var restored = rig.Queue.Items;
        Assert.Equal(2, restored.Count);
        // a started before the quit, so it goes on; b waits
        Assert.Equal(ItemPhase.Waiting, restored[0].Phase);
        AssertHeld(restored[1]);
        rig.Release("a.mp4");
        await rig.Until(() => restored[0].Phase == ItemPhase.Done);
        AssertHeld(restored[1]);

        rig.Queue.ResumeNew();
        rig.Queue.Dispose();
        rig.Queue = rig.Open();
        Assert.False(rig.Queue.NewPaused);
        var again = rig.Queue.Items[1];
        Assert.Equal(ItemPhase.Waiting, again.Phase);
        rig.Release("b.mp4");
        await rig.Until(() => again.Phase == ItemPhase.Done);
    }

    [Fact]
    public async Task Pause_all_and_resume_all_leave_it_on()
    {
        using var rig = new Rig();
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        rig.Queue.Add(new[] { a, b });
        await rig.Until(() => rig.Hash.Running == 1);
        rig.Queue.PauseNew();
        rig.Queue.PauseAll();
        // Pause all stops what runs; the held file reads paused like the rest
        Assert.Equal((ItemPhase.Paused, ItemPhase.Paused), (a.Phase, b.Phase));
        await Temp.WaitUntil(() => rig.Hash.Running == 0 && !rig.Queue.HasRunningSteps);

        rig.Queue.ResumeAll();
        Assert.True(rig.Queue.NewPaused);
        // a had started: it goes on; b had not: it waits for Resume uploads
        Assert.Equal(ItemPhase.Waiting, a.Phase);
        AssertHeld(b);
        rig.Release("a.mp4");
        await rig.Until(() => a.Phase == ItemPhase.Done);
        AssertHeld(b);

        // One file's pause and resume bring it back to held
        rig.Queue.Pause(b.Id);
        Assert.Equal(ItemPhase.Paused, b.Phase);
        rig.Queue.Resume(b.Id);
        AssertHeld(b);
        Assert.Equal(0, rig.Queue.Pump());
    }

    [Fact]
    public void Held_files_are_not_active_for_the_quit_question()
    {
        using var rig = new Rig();
        rig.Queue.Add(new[] { rig.File("a.mp4", 0), rig.File("b.mp4", 1) });
        Assert.Equal(2, QuitGuard.ActiveFiles(rig.Queue.Items));
        rig.Queue.PauseNew();
        Assert.Equal(0, QuitGuard.ActiveFiles(rig.Queue.Items));
        rig.Queue.ResumeNew();
        Assert.Equal(2, QuitGuard.ActiveFiles(rig.Queue.Items));
    }

    [Fact]
    public void Removing_every_file_leaves_it_on_for_the_next_ones()
    {
        using var rig = new Rig();
        rig.Queue.Add(new[] { rig.File("a.mp4") });
        rig.Queue.PauseNew();
        rig.Queue.RemoveAll();
        Assert.True(rig.Queue.NewPaused);
        var next = rig.File("b.mp4");
        rig.Queue.Add(new[] { next });
        AssertHeld(next);
    }
}
