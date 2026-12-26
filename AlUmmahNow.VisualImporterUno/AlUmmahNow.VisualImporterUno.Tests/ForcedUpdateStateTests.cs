using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Updates;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>What the forced update screen says and offers while imports run, are paused and after.</summary>
[Collection("CultureSensitive")]
public sealed class ForcedUpdateStateTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;

    public void Dispose() => CultureInfo.CurrentUICulture = _culture;

    private static readonly UpdateView Ready = new(UpdateStage.Ready, "2026.11.23", Required: true);

    private static List<QueueItem> Files(int running, int waiting = 0) => Enumerable.Range(1, running + waiting).Select(i =>
    {
        var item = QueueItem.For(new ScannedVideo($"/v/{i}.mp4", 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = $"Lesson {i}" }, []), "b", "c", DateTimeOffset.UtcNow);
        foreach (var step in item.Steps.Where(s => s.Kind < ImportStepKind.Upload)) step.Status = StepStatus.Done;
        if (i <= running) item.Steps.Single(s => s.Kind == ImportStepKind.Upload).Status = StepStatus.Running;
        return item;
    }).ToList();

    private static ForcedUpdateState State(UpdateView view, List<QueueItem> files, bool busy, bool paused = false, bool working = false, PausedRestartResult? last = null) =>
        ForcedUpdateState.From(view, files, busy, paused, working, last);

    [Fact]
    public void While_imports_run_it_names_them_and_offers_to_pause_them()
    {
        var state = State(Ready, Files(5, 2), busy: true);
        state.Pauses.Should().BeTrue();
        state.ActionEnabled.Should().BeTrue();
        state.Action.Should().Be("Pause all and restart");
        state.Heading.Should().Be("5 videos are being imported now");
        state.Files.Should().Equal(("Lesson 1", "Uploading, 0%"), ("Lesson 2", "Uploading, 0%"), ("Lesson 3", "Uploading, 0%"));
        state.More.Should().Be("and 2 more");
        state.Status.Should().Be(Loc.Get("Update_ForcedPauseHint"));
    }

    [Fact]
    public void While_they_are_being_paused_the_ones_that_have_not_stopped_stay_listed()
    {
        var files = Files(1);
        files[0].Paused = true;
        var state = State(Ready, files, busy: true, paused: true, working: true);
        (state.ActionEnabled, state.Working, state.Files.Count).Should().Be((false, true, 1));
        (state.Action, state.Status).Should().Be(("Pausing…", Loc.Get("Update_ForcedPausing")));
        State(Ready, files, busy: false, paused: true, working: true).Action.Should().Be("Restarting…");
    }

    [Fact]
    public void With_nothing_running_it_restarts_and_says_whether_imports_are_paused()
    {
        var state = State(Ready, Files(0, 2), busy: false, paused: true);
        (state.Action, state.Pauses, state.Heading, state.Status).Should().Be(("Restart now", false, "", Loc.Get("Update_ForcedPaused")));
        State(Ready, [], busy: false).Status.Should().Be(Loc.Get("Update_ForcedReady"));
    }

    [Fact]
    public void A_restart_that_did_not_come_says_why()
    {
        State(Ready, Files(1), busy: true, paused: true, last: PausedRestartResult.StillRunning).Status.Should().Be(Loc.Get("Update_ForcedStillRunning"));
        State(Ready, [], busy: false, last: PausedRestartResult.OtherCopy).Status.Should().Be(Loc.Get("Update_ReadyOtherCopy"));
        State(Ready, [], busy: false, last: PausedRestartResult.Refused).Status.Should().Be(Loc.Get("Update_ForcedRefused"));
        // It has stopped since
        State(Ready, [], busy: false, paused: true, last: PausedRestartResult.StillRunning).Status.Should().Be(Loc.Get("Update_ForcedPaused"));
    }

    [Fact]
    public void Before_the_update_is_there_the_button_gets_it_and_nothing_is_paused()
    {
        var state = State(new UpdateView(UpdateStage.Forced, "2026.11.23", Required: true), Files(1), busy: true);
        (state.Action, state.Pauses, state.Heading, state.Status).Should().Be(("Update", false, "1 video is being imported now", Loc.Get("Update_ForcedGoOn")));
        State(new UpdateView(UpdateStage.Downloading, "2026.11.23", Required: true), [], busy: false).ActionEnabled.Should().BeFalse();
        State(new UpdateView(UpdateStage.Forced, "2026.11.23", DownloadOnly: true, Required: true), Files(1), busy: true).Status.Should().BeEmpty();
    }

    [Fact]
    public void Arabic_counts_in_its_own_forms_and_digits()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("ar");
        string Heading(int n) => State(Ready, Files(n), busy: true).Heading;
        Heading(1).Should().Be("مرئي واحد يُستورد الآن");
        Heading(2).Should().Be("مرئيان يُستوردان الآن");
        Heading(3).Should().Be("٣ مرئيات تُستورد الآن");
        Heading(12).Should().Be("١٢ مرئيًا يُستورد الآن");
        State(Ready, Files(5), busy: true).More.Should().Be("ومرئيان آخران");
    }
}
