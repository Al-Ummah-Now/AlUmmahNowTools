using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Updates;
using AlUmmahNow.VisualImporterUno.Shell;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>What the update notice says and offers while imports run, once they have ended, and after a restart that did not come.</summary>
[Collection("CultureSensitive")]
public sealed class UpdateBarStateTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();

    public UpdateBarStateTests() => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _folder.Delete(recursive: true);
    }

    private static readonly UpdateView Ready = new(UpdateStage.Ready, "2026.11.23");

    private static UpdateBarState State(bool busy = false, bool otherCopy = false, bool working = false, PausedRestartResult? last = null) =>
        UpdateBarState.From(Ready, new RestartConditions(busy, otherCopy, working), last);

    private sealed class Step(TaskCompletionSource started, Task end) : IImportStep
    {
        public ImportStepKind Kind => ImportStepKind.Hash;

        public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
        {
            started.TrySetResult();
            await end.WaitAsync(ct);
            return StepResult.Done;
        }
    }

    [Fact]
    public async Task Ready_while_a_step_runs_then_the_step_ends_and_Restart_now_is_on()
    {
        var (started, end) = (new TaskCompletionSource(), new TaskCompletionSource());
        ImportQueue? queue = null;
        var watch = new RestartWatch(() => queue?.HasRunningWork == true, () => false, () => false);
        // The bar is there before the importer is opened
        watch.Begin();
        using var opened = queue = new ImportQueue(Path.Combine(_folder.FullName, "queue.json"), [new Step(started, end.Task)]);
        queue.Add([QueueItem.For(new ScannedVideo("/v/a.mp4", 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "a" }, []), "b", "c", DateTimeOffset.UtcNow)]);
        queue.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(watch.Look());
        var state = UpdateBarState.From(Ready, watch.Now, null);
        Assert.Equal(("Pause all and restart", true, true), (state.Action, state.ActionEnabled, state.Pauses));

        end.SetResult();
        for (var i = 0; i < 100 && queue.HasRunningSteps; i++) await Task.Delay(50);
        watch.Look();
        Assert.True(watch.Look());

        state = UpdateBarState.From(Ready, watch.Now, null);
        Assert.Equal(("Restart now", true, false), (state.Action, state.ActionEnabled, state.Pauses));
        Assert.Equal(Loc.Get("Update_Ready"), state.Text);
    }

    [Fact]
    public void A_moment_between_two_steps_does_not_change_the_words()
    {
        var busy = true;
        var watch = new RestartWatch(() => busy, () => false, () => false);
        watch.Begin();
        busy = false;
        Assert.False(watch.Look());
        busy = true;
        Assert.False(watch.Look());
        busy = false;
        Assert.False(watch.Look());
        Assert.True(watch.Look());
        Assert.False(watch.Now.Busy);
    }

    [Fact]
    public void Another_copy_is_seen_when_it_opens_and_when_it_closes()
    {
        var open = false;
        var watch = new RestartWatch(() => false, () => open, () => false);
        watch.Begin();
        foreach (var now in new[] { true, false })
        {
            open = now;
            watch.LookForCopy();
            Assert.True(watch.Look());
            Assert.Equal(now, watch.Now.OtherCopy);
        }
    }

    [Fact]
    public void While_imports_run_it_offers_to_pause_them_and_says_they_stay_paused()
    {
        var state = State(busy: true);
        Assert.Equal(("Pause all and restart", true, true), (state.Action, state.ActionEnabled, state.Pauses));
        Assert.Contains("press Resume on the Queue page", state.Text);
    }

    [Fact]
    public void While_it_pauses_and_restarts_the_button_is_off_and_says_so()
    {
        var pausing = State(busy: true, working: true);
        Assert.Equal(("Pausing…", false, Loc.Get("Update_ForcedPausing")), (pausing.Action, pausing.ActionEnabled, pausing.Text));
        var restarting = State(working: true);
        Assert.Equal(("Restarting…", false), (restarting.Action, restarting.ActionEnabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_open_copy_is_named_also_while_imports_run(bool busy)
    {
        var state = State(busy, otherCopy: true, last: PausedRestartResult.OtherCopy);
        Assert.Equal((Loc.Get("Update_ReadyOtherCopy"), true), (state.Text, state.ActionEnabled));
        // It has closed since
        Assert.Equal(State(busy).Text, State(busy, last: PausedRestartResult.OtherCopy).Text);
    }

    [Fact]
    public void A_restart_that_did_not_come_says_why_and_can_be_tried_again()
    {
        var refused = State(last: PausedRestartResult.Refused);
        Assert.Equal((Loc.Get("Update_ForcedRefused"), "Restart now", true), (refused.Text, refused.Action, refused.ActionEnabled));
        var still = State(busy: true, last: PausedRestartResult.StillRunning);
        Assert.Equal((Loc.Get("Update_ForcedStillRunning"), "Pause all and restart", true), (still.Text, still.Action, still.ActionEnabled));
        // It has stopped since
        Assert.Equal(Loc.Get("Update_Ready"), State(last: PausedRestartResult.StillRunning).Text);
    }

    [Fact]
    public void Before_the_update_is_ready_the_imports_change_nothing()
    {
        foreach (var stage in new[] { UpdateStage.Available, UpdateStage.Downloading, UpdateStage.RequiredSoon })
        {
            var view = new UpdateView(stage, "2026.11.23");
            Assert.Equal(UpdateBarState.From(view, default, null), UpdateBarState.From(view, new RestartConditions(true, true, true), null));
        }
        Assert.Equal("Update", UpdateBarState.From(new UpdateView(UpdateStage.Available), default, null).Action);
        Assert.Equal("Download", UpdateBarState.From(new UpdateView(UpdateStage.Available, DownloadOnly: true), default, null).Action);
    }

    [Fact]
    public void No_Latin_word_stands_in_the_Arabic_lines()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        foreach (var state in new[] { State(), State(busy: true), State(busy: true, working: true), State(working: true), State(otherCopy: true), State(last: PausedRestartResult.Refused), State(busy: true, last: PausedRestartResult.StillRunning) })
            Assert.DoesNotMatch("[A-Za-z]", state.Text + state.Action);
    }
}
