using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class RecheckTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(2);

    private static QueueItem FileAt(ImportStepKind kind, ItemPhase phase)
    {
        var video = new ScannedVideo("a.mp4", 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "a" }, []);
        var item = QueueItem.For(video, "batch", "channel", Now);
        foreach (var other in item.Steps) other.Status = StepStatus.Done;
        var step = item.Steps.Single(s => s.Kind == kind);
        step.Status = phase switch
        {
            ItemPhase.Done => StepStatus.Done,
            ItemPhase.Running => StepStatus.Running,
            ItemPhase.Failed => StepStatus.Failed,
            _ => StepStatus.Pending,
        };
        step.Attempts = 2;
        step.WaitingOnServer = phase is ItemPhase.ServerWorking or ItemPhase.Paused or ItemPhase.Running or ItemPhase.NoVideo;
        step.NextAttemptAt = phase is ItemPhase.Waiting or ItemPhase.Done or ItemPhase.Running ? null : Now.AddHours(1);
        item.Paused = phase == ItemPhase.Paused;
        item.NoVideo = phase == ItemPhase.NoVideo;
        return item;
    }

    [Fact]
    public void Only_server_working_files_are_rescheduled_and_listeners_are_notified_once()
    {
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), []);
        // Held is the queue's Pause new uploads, not a state of the file alone (PauseNewTests)
        var phases = Enum.GetValues<ItemPhase>().Where(p => p != ItemPhase.Held).ToDictionary(p => p, p => FileAt(ImportStepKind.Check, p));
        var translate = FileAt(ImportStepKind.Translate, ItemPhase.ServerWorking);
        queue.Add([.. phases.Values, translate]);
        var changed = new List<string?>();
        queue.Changed += changed.Add;
        foreach (var (phase, item) in phases)
        {
            Assert.Equal(phase, item.Phase);
            Assert.Equal(phase == ItemPhase.ServerWorking, item.CanRecheck);
        }

        var others = phases.Where(p => p.Key != ItemPhase.ServerWorking).Select(p => p.Value).ToList();
        var before = others.Select(i => System.Text.Json.JsonSerializer.Serialize(i)).ToArray();
        queue.Recheck("absent");
        foreach (var item in others) queue.Recheck(item.Id);
        Assert.Empty(changed);
        Assert.Equal(2, queue.RecheckAll());
        Assert.Equal(new string?[] { null }, changed);
        foreach (var item in new[] { phases[ItemPhase.ServerWorking], translate })
        {
            Assert.Null(item.NextAttemptAt);
            Assert.True(item.CurrentStep!.WaitingOnServer);
            Assert.Equal(2, item.CurrentStep.Attempts);
            Assert.Equal(new[] { item.CurrentStep.Kind.ToString() }, Assert.Single(item.Log, l => l.Code == "recheck").Args);
        }
        Assert.Equal(0, queue.RecheckAll()); // both polls are already queued
        Assert.Single(changed);
        Assert.Equal(before, others.Select(i => System.Text.Json.JsonSerializer.Serialize(i)));
    }

    [Fact]
    public async Task Recheck_all_releases_delayed_steps_to_the_running_queue()
    {
        var check = new ScriptedStep(ImportStepKind.Check);
        var translate = new ScriptedStep(ImportStepKind.Translate);
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [check, translate], time: new ManualTime(Now));
        var first = FileAt(check.Kind, ItemPhase.ServerWorking);
        var second = FileAt(translate.Kind, ItemPhase.ServerWorking);
        var retry = FileAt(check.Kind, ItemPhase.RetryWaiting);
        queue.Add([first, second, retry]);
        queue.Start();

        Assert.Equal(2, queue.RecheckAll());
        await Temp.WaitUntil(() => queue.LogLines(first.Id).Any(l => l.Code == "finished") &&
            queue.LogLines(second.Id).Any(l => l.Code == "finished"));
        Assert.Equal((1, 1), (check.Runs, translate.Runs));
        Assert.Equal(ItemPhase.RetryWaiting, retry.Phase);
        Assert.Equal(Now.AddHours(1), retry.NextAttemptAt);
    }

    [Theory]
    [InlineData(ImportStepKind.Check)]
    [InlineData(ImportStepKind.Translate)]
    [InlineData(ImportStepKind.Transcribe)]
    public async Task A_manual_poll_reports_its_outcome_once_and_preserves_the_polling_deadlines(ImportStepKind kind)
    {
        var clock = new ManualTime(Now);
        var path = Path.Combine(Temp.Folder(), "queue.json");
        var result = StepResult.Later;
        var poll = new ScriptedStep(kind, (_, _, _) => Task.FromResult(result));
        var item = FileAt(kind, ItemPhase.ServerWorking);
        item.TranslateSince = Now.AddHours(-23);
        item.Renditions = new() { SentAt = Now.AddHours(-22) };
        item.Transcript = new() { SentAt = Now.AddHours(-21) };
        var sibling = FileAt(kind, ItemPhase.ServerWorking);
        using (var queue = new ImportQueue(path, [poll], time: clock))
        {
            queue.Add([item, sibling]);
            Assert.Equal(0, queue.Pump());
            var changed = new List<string?>();
            queue.Changed += changed.Add;
            queue.Recheck(item.Id);
            Assert.Equal(new[] { item.Id }, changed);
            Assert.Equal(Now.AddHours(1), sibling.NextAttemptAt);
        }

        using var restored = new ImportQueue(path, [poll], time: clock);
        item = restored.Find(item.Id)!;
        Assert.True(item.CanRecheck);
        Assert.Null(item.NextAttemptAt);
        await RunPoll();
        Assert.Equal(Now.AddSeconds(30), item.NextAttemptAt);
        Assert.Equal(2, item.CurrentStep!.Attempts);
        Assert.Equal(new[] { "added", "recheck", "server_working" }, Codes());

        clock.Now = Now.AddSeconds(30);
        await RunPoll();
        Assert.Equal(new[] { "added", "recheck", "server_working" }, Codes());
        Assert.Equal(2, item.CurrentStep!.Attempts);

        result = StepResult.Done;
        restored.Recheck(item.Id);
        await RunPoll();
        Assert.Equal(ItemPhase.Done, item.Phase);
        Assert.Equal(new[] { "added", "recheck", "server_working", "recheck", "done", "finished" }, Codes());
        Assert.Equal(3, poll.Runs);
        Assert.Equal(Now.AddHours(-23), item.TranslateSince);
        Assert.Equal(Now.AddHours(-22), item.Renditions!.SentAt);
        Assert.Equal(Now.AddHours(-21), item.Transcript!.SentAt);

        string?[] Codes() => restored.LogLines(item.Id).Select(l => l.Code).ToArray();

        async Task RunPoll()
        {
            Assert.Equal(1, restored.Pump());
            await Temp.WaitUntil(() => !restored.HasRunningSteps);
        }
    }

    [Fact]
    public async Task An_interrupted_manual_poll_does_not_consume_a_retry_attempt_after_restart()
    {
        var clock = new ManualTime(Now);
        var path = Path.Combine(Temp.Folder(), "queue.json");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<StepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new ScriptedStep(ImportStepKind.Translate, async (_, _, _) =>
        {
            started.TrySetResult();
            return await release.Task;
        });

        var item = FileAt(ImportStepKind.Translate, ItemPhase.ServerWorking);
        item.AlreadyImported = true;
        string id = item.Id;

        // Start the manual poll so Running + incremented Attempts is persisted, then simulate an abrupt process exit
        // by cloning the persisted SQLite queue store before the in-flight poll completes.
        var crashDir = Temp.Folder();
        var crashCopy = Path.Combine(crashDir, "queue.json");
        using (var queue = new ImportQueue(path, [blocking], time: clock))
        {
            queue.Add([item]);
            queue.Recheck(id);
            Assert.Equal(1, queue.Pump());
            await started.Task;
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, "queue.json.db*"))
                File.Copy(file, Path.Combine(crashDir, Path.GetFileName(file)));
            release.TrySetResult(StepResult.Later);
            await Temp.WaitUntil(() => !queue.HasRunningSteps);
        }

        var resumedPoll = new ScriptedStep(ImportStepKind.Translate, (_, _, _) => Task.FromResult(StepResult.Later));
        using var restored = new ImportQueue(crashCopy, [resumedPoll], time: clock);
        var restoredItem = restored.Find(id)!;
        Assert.Equal(2, restoredItem.CurrentStep!.Attempts);
        Assert.True(restoredItem.CurrentStep.WaitingOnServer);
        Assert.True(restoredItem.CurrentStep.RecheckRequested);

        Assert.Equal(1, restored.Pump());
        await Temp.WaitUntil(() => !restored.HasRunningSteps);
        Assert.Equal(2, restoredItem.CurrentStep.Attempts);
        Assert.Equal(Now.AddSeconds(30), restoredItem.NextAttemptAt);
        Assert.Contains(restored.LogLines(id), l => l.Code == "server_working");
    }
}
