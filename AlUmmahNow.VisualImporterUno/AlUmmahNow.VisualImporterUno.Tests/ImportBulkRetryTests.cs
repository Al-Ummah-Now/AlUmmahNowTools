using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public class ImportBulkRetryTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;

    private string QueuePath => Path.Combine(_folder.FullName, "queue.json");

    [Fact]
    public async Task Retry_selected_skips_blocked_and_finished_rows_and_updates_the_buttons()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        var shell = DemoShell();
        using var session = shell.Session;
        using var workspace = new ImportWorkspace(shell, new ImportQueue(QueuePath, []));
        var failed = Item("failed", StepStatus.Failed);
        var blocked = Item("blocked", StepStatus.Failed, code: "not_video");
        var finished = Item("finished", StepStatus.Done);
        var unselected = Item("unselected", StepStatus.Failed);
        workspace.Queue.Add([failed, blocked, finished, unselected]);
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);

        Assert.False(view.CanRetrySelected);
        Assert.True(view.CanRetryAllFailed);
        view.QueueRows[1].IsSelected = true;
        view.QueueRows[2].IsSelected = true;
        Assert.False(view.CanRetrySelected);
        view.QueueRows[0].IsSelected = true;
        Assert.True(view.CanRetrySelected);
        await view.RetrySelectedCommand.ExecuteAsync(null);

        Assert.Equal("Queued 1 video for retry · 2 skipped", view.BulkRetryStatus);
        Assert.Equal(ItemPhase.Waiting, failed.Phase);
        Assert.Equal(ItemPhase.Failed, blocked.Phase);
        Assert.Equal(ItemPhase.Done, finished.Phase);
        Assert.Equal(ItemPhase.Failed, unselected.Phase);
        Assert.Equal(0, failed.CurrentStep!.Attempts);
        Assert.Null(failed.CurrentStep.LastError);
        Assert.Contains(failed.Log, line => line.Code == "retry");
        Assert.False(view.CanRetrySelected);
        Assert.True(view.CanRetryAllFailed);

        view.SelectQueueCommand.Execute(null);
        Assert.True(view.CanRetrySelected);
        Assert.Equal("4 videos selected", view.QueueSelectionText);
        Assert.Equal(4, view.RemoveAllRequest(selectedOnly: true).Files.Count);
        view.ClearQueueSelectionCommand.Execute(null);
        Assert.False(view.HasQueueSelection);
        Assert.False(view.CanRetrySelected);
        Assert.All(view.QueueRows, row => Assert.False(row.IsSelected));
    }

    [Fact]
    public async Task Clear_finished_is_not_offered_for_rows_whose_refused_picture_was_not_sent_again()
    {
        var shell = DemoShell();
        using var session = shell.Session;
        using var workspace = new ImportWorkspace(shell, new ImportQueue(QueuePath, []));
        var refused = new QueueItem
        {
            Id = "refused",
            AlreadyImported = true,
            ServerItemId = "server-item",
            Video = new ScannedVideo("/v/refused.mp4", 1, 1, "video/mp4", [], null, "/v/refused.jpg", null, new ImportMetadata(), []),
            Steps = [new StepState { Kind = ImportStepKind.ExistingThumbnail, Status = StepStatus.Done, SidecarOutcome = "refused_shape" }],
        };
        workspace.Queue.Add([refused, Item("finished", StepStatus.Done)]);
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);

        Assert.True(view.HasFinished);
        await view.ClearFinishedCommand.ExecuteAsync(null);
        Assert.Same(refused, Assert.Single(workspace.Queue.Items));
        Assert.False(view.HasFinished);
        Assert.True(view.HasThumbnailsToResend);
        Assert.False(view.CanRetryAllFailed);
    }

    [Fact]
    public async Task Retry_all_failed_ignores_selection_and_leaves_other_work_alone()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        var shell = DemoShell();
        using var session = shell.Session;
        using var workspace = new ImportWorkspace(shell, new ImportQueue(QueuePath, []));
        var failed = Item("failed", StepStatus.Failed);
        var waitingToRetry = Item("backoff", StepStatus.Pending);
        waitingToRetry.CurrentStep!.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
        var paused = Item("paused", StepStatus.Pending);
        paused.Paused = true;
        var waitingForServer = Item("polling", StepStatus.Pending);
        waitingForServer.CurrentStep!.WaitingOnServer = true;
        var blocked = Item("blocked", StepStatus.Failed, code: "not_video");
        workspace.Queue.Add([failed, waitingToRetry, paused, waitingForServer, blocked]);
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);

        view.QueueRows[2].IsSelected = true;
        Assert.True(view.CanRetryAllFailed);
        await view.RetryAllFailedCommand.ExecuteAsync(null);
        Assert.Equal("Queued 2 videos for retry · 1 skipped", view.BulkRetryStatus);
        Assert.Equal(ItemPhase.Waiting, failed.Phase);
        Assert.Equal(ItemPhase.Waiting, waitingToRetry.Phase);
        Assert.Equal(ItemPhase.Paused, paused.Phase);
        Assert.Equal(ItemPhase.ServerWorking, waitingForServer.Phase);
        Assert.Equal(ItemPhase.Failed, blocked.Phase);
        Assert.False(view.CanRetryAllFailed);
    }

    [Fact]
    public async Task Retry_all_failed_uses_the_source_persisted_before_restart()
    {
        var item = Item("restored", StepStatus.Failed);
        await File.WriteAllTextAsync(item.Video.Path, "persisted source");
        using (var beforeRestart = new ImportQueue(QueuePath, [])) beforeRestart.Add([item]);

        var shell = DemoShell();
        using var session = shell.Session;
        var step = new ReadSource();
        using var workspace = new ImportWorkspace(shell, new ImportQueue(QueuePath, [step]));
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);
        var restored = Assert.Single(workspace.Queue.Items);
        Assert.NotSame(item, restored);
        Assert.Equal(ItemPhase.Failed, restored.Phase);
        Assert.True(view.CanRetryAllFailed);
        await view.RetryAllFailedCommand.ExecuteAsync(null);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Queue.Changed += _ =>
        {
            if (restored.Phase == ItemPhase.Done) done.TrySetResult();
        };
        workspace.Queue.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("persisted source", step.Content);
        Assert.Contains(workspace.Queue.RecentLog(restored.Id).Lines, line => line.Code == "retry");
    }

    [Fact]
    public void A_restored_failure_with_no_saved_source_path_explains_why_it_cannot_retry()
    {
        var item = Item("missing-path", StepStatus.Failed);
        item.Video = item.Video with { Path = "" };
        using (var beforeRestart = new ImportQueue(QueuePath, [])) beforeRestart.Add([item]);

        var shell = DemoShell();
        using var session = shell.Session;
        using var workspace = new ImportWorkspace(shell, new ImportQueue(QueuePath, []));
        using var view = new BulkImportViewModel(shell, workspace, dispatcher: null);
        var row = Assert.Single(view.QueueRows);
        row.IsSelected = true;

        Assert.False(row.CanRetry);
        Assert.False(view.CanRetrySelected);
        Assert.False(view.CanRetryAllFailed);
        Assert.Contains(Loc.Get("Import_RetrySourceUnrecorded"), BulkImportViewModel.ErrorTextFor(row));
    }

    [Theory]
    [InlineData(1, 2, "مرئي واحد", "مرئيان")]
    [InlineData(3, 11, "٣ مرئيات", "١١ مرئيًا")]
    [InlineData(100, 10, "١٠٠ مرئي", "١٠ مرئيات")]
    public void Arabic_retry_feedback_uses_localized_count_forms(int queued, int skipped, string first, string second)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var status = BulkImportViewModel.RetryStatus("Import_BulkRetryQueued", queued, skipped);
        Assert.Contains(first, status);
        Assert.Contains(second, status);
        Assert.DoesNotMatch("[a-zA-Z0-9·]", status);
        Assert.Equal("جُدولت إعادة رفع مرئيين، وتُخطّي مرئي واحد",
            BulkImportViewModel.RetryStatus("Import_BulkRetryQueued", 2, 1));
    }

    private static ShellState DemoShell() =>
        new(Path.Combine(Path.GetTempPath(), "unused.json"), new ShellDemo(new ToolsPreferences(), "staff"));

    private QueueItem Item(string name, StepStatus status, string code = "server") => new()
    {
        Video = new ScannedVideo(Path.Combine(_folder.FullName, name + ".mp4"), 16, 0, "video/mp4", [],
            null, null, null, new ImportMetadata { FallbackTitle = name }, []),
        Steps =
        [
            new StepState
            {
                Kind = ImportStepKind.Hash,
                Status = status,
                Attempts = status == StepStatus.Failed ? 3 : 0,
                LastErrorCode = status == StepStatus.Failed ? code : null,
                LastError = status == StepStatus.Failed ? "Previous failure" : null,
            },
        ],
    };

    private sealed class ReadSource : IImportStep
    {
        public ImportStepKind Kind => ImportStepKind.Hash;
        public string? Content { get; private set; }

        public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
        {
            Content = await File.ReadAllTextAsync(item.Video.Path, ct);
            return StepResult.Done;
        }
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _folder.Delete(recursive: true);
    }
}
