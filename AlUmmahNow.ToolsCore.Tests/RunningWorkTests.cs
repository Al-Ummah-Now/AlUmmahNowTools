using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>What keeps an update from restarting the app: a step that works on a file, not one that waits.</summary>
public class RunningWorkTests
{
    private static QueueItem FileAt(ImportStepKind kind)
    {
        var item = QueueItem.For(new ScannedVideo(Path.Combine(Path.GetTempPath(), "a.mp4"), 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "a" }, []), "b1", "ch1", DateTimeOffset.UtcNow);
        foreach (var step in item.Steps) step.Status = step.Kind == kind ? StepStatus.Pending : step.Kind < kind ? StepStatus.Done : StepStatus.Skipped;
        return item;
    }

    [Theory]
    [InlineData(ImportStepKind.Upload, false, true)]
    [InlineData(ImportStepKind.Check, false, false)]
    [InlineData(ImportStepKind.Check, true, false)]
    [InlineData(ImportStepKind.Translate, false, true)]
    [InlineData(ImportStepKind.Translate, true, false)]
    // The server is ready for it now: it transcribes in the same run
    [InlineData(ImportStepKind.Transcribe, true, true)]
    public async Task Only_asking_the_server_how_far_it_is_is_no_work(ImportStepKind kind, bool waiting, bool work)
    {
        var end = new TaskCompletionSource<StepResult>();
        var step = new ScriptedStep(kind, (_, _, _) => end.Task);
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [step]);
        var item = FileAt(kind);
        item.CurrentStep!.WaitingOnServer = waiting;
        queue.Add([item]);
        await Temp.WaitUntil(() => { queue.Pump(); return step.Running == 1; });

        Assert.True(queue.HasRunningSteps);
        Assert.Equal(work, queue.HasRunningWork);

        // Between two looks at the server nothing runs
        end.SetResult(StepResult.Later);
        await Temp.WaitUntil(() => !queue.HasRunningSteps);
        Assert.Equal((false, ItemPhase.ServerWorking), (queue.HasRunningWork, item.Phase));
    }

    [Fact]
    public async Task A_file_that_waits_to_be_tried_again_is_no_work()
    {
        var upload = new ScriptedStep(ImportStepKind.Upload, (_, _, _) => throw new ImportApiException(503, "internal_error", "down"));
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [upload], backoff: _ => TimeSpan.FromMinutes(5));
        var item = FileAt(ImportStepKind.Upload);
        queue.Add([item]);
        await Temp.WaitUntil(() => { queue.Pump(); return item.Phase == ItemPhase.RetryWaiting; });
        Assert.False(queue.HasRunningWork);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_change_a_step_tells_of_finds_nothing_running(bool removed)
    {
        var end = new TaskCompletionSource<StepResult>();
        var upload = new ScriptedStep(ImportStepKind.Upload, (_, _, _) => end.Task);
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [upload]);
        var item = FileAt(ImportStepKind.Upload);
        queue.Add([item]);
        await Temp.WaitUntil(() => { queue.Pump(); return upload.Running == 1; });
        if (removed) queue.Remove(item.Id);
        bool? last = null;
        queue.Changed += _ => last = queue.HasRunningWork;

        end.SetResult(StepResult.Done);

        await Temp.WaitUntil(() => last == false);
        Assert.False(queue.HasRunningSteps);
    }
}
