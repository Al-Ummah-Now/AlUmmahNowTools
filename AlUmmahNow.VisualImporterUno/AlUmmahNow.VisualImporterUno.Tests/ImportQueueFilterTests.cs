using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public class ImportQueueFilterTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly ShellState _shell;
    private readonly ImportWorkspace _workspace;
    private readonly BulkImportViewModel _view;

    public ImportQueueFilterTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _shell = DemoShell();
        _workspace = new ImportWorkspace(_shell, new ImportQueue(Path.Combine(_folder.FullName, "queue.json"), []));
        _view = new BulkImportViewModel(_shell, _workspace, dispatcher: null);
    }

    private ImportQueue Queue => _workspace.Queue;
    private string[] Shown => [.. _view.QueueRows.Select(row => row.Id)];

    private void AddOneOfEach()
    {
        var paused = Item("paused", StepStatus.Pending);
        paused.Paused = true;
        var server = Item("server", StepStatus.Pending);
        server.CurrentStep!.WaitingOnServer = true;
        var retrying = Item("retrying", StepStatus.Pending);
        retrying.CurrentStep!.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
        var picture = Item("picture", StepStatus.Done);
        (picture.AlreadyImported, picture.ServerItemId) = (true, "server-item");
        picture.Steps = [new StepState { Kind = ImportStepKind.ExistingThumbnail, Status = StepStatus.Done, SidecarOutcome = "refused_shape" }];
        Queue.Add([Item("done", StepStatus.Done), Item("failed", StepStatus.Failed), Item("waiting", StepStatus.Pending), paused, Item("no-video", StepStatus.Failed, "no_video"), server, retrying, picture, Item("blocked", StepStatus.Failed, "not_video")]);
    }

    [Fact]
    public void Each_file_is_in_one_group_and_only_what_stopped_needs_somebody()
    {
        AddOneOfEach();
        Assert.Equal(9, Shown.Length);
        Assert.Equal("Needs you (3)", _view.NeedsYouText);
        Assert.Equal((true, "Needs you (3)"), (_view.ShowNeedsYouButton, _view.NeedsYouButtonText));
        var summary = _view.QueueSummary;

        _view.QueueFilter = QueueGroup.NeedsYou;
        Assert.Equal(["failed", "no-video", "blocked"], Shown);
        // Why, in words, on each of them
        Assert.All(_view.QueueRows, row => Assert.True(row.HasDetail || row.ShowNote));
        _view.QueueFilter = QueueGroup.InProgress;
        Assert.Equal(["waiting", "paused", "server", "retrying"], Shown);
        // A picture that was refused is no reason to look at an uploaded video
        _view.QueueFilter = QueueGroup.Finished;
        Assert.Equal(["done", "picture"], Shown);
        // The counts above stay the whole queue's
        Assert.Equal(summary, _view.QueueSummary);
        Assert.Equal("Needs you (3)", _view.NeedsYouText);
    }

    [Fact]
    public async Task Select_all_and_the_buttons_act_on_what_is_shown()
    {
        AddOneOfEach();
        _view.QueueFilter = QueueGroup.NeedsYou;
        Assert.Equal((false, false, false, false, false), (_view.CanPauseAll, _view.CanResumeAll, _view.CanRecheckAll, _view.HasFinished, _view.HasThumbnailsToResend));
        Assert.Equal("Try all again now (1)", _view.RetryAllFailedText);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Assert.Equal("أعد محاولة الكل الآن (١)", _view.RetryAllFailedText);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _view.SelectQueueCommand.Execute(null);
        Assert.Equal("3 videos selected", _view.QueueSelectionText);
        Assert.Equal(["failed", "no-video", "blocked"], _view.RemoveAllRequest(selectedOnly: true).Files);

        // In another filter they are out of sight: no longer ticked, there or back here
        _view.QueueFilter = QueueGroup.Finished;
        Assert.False(_view.HasQueueSelection);
        Assert.Equal((true, true, false), (_view.HasFinished, _view.HasThumbnailsToResend, _view.CanRetryAllFailed));
        _view.QueueFilter = QueueGroup.NeedsYou;
        Assert.All(_view.QueueRows, row => Assert.False(row.IsSelected));

        await _view.RetryAllFailedCommand.ExecuteAsync(null);
        Assert.Equal("Queued 1 video for retry · 1 skipped", _view.BulkRetryStatus);
        Assert.Equal(["no-video", "blocked"], Shown);

        _view.QueueFilter = QueueGroup.InProgress;
        Assert.Contains("failed", Shown);
        await _view.PauseAllCommand.ExecuteAsync(null);
        Assert.All(Shown, id => Assert.Equal(ItemPhase.Paused, Queue.Find(id)!.Phase));
        await _view.ResumeAllCommand.ExecuteAsync(null);
        Assert.DoesNotContain(Queue.Items, item => item.Phase == ItemPhase.Paused);
    }

    [Fact]
    public void A_file_that_changes_group_leaves_the_list_and_the_selection()
    {
        AddOneOfEach();
        _view.QueueFilter = QueueGroup.NeedsYou;
        _view.SelectQueueCommand.Execute(null);
        var row = _view.QueueRows[0];
        var told = new List<NotifyCollectionChangedEventArgs>();
        _view.QueueRows.CollectionChanged += (_, e) => told.Add(e);

        Queue.Retry("failed");

        Assert.Equal(["no-video", "blocked"], Shown);
        Assert.Equal("Needs you (2)", _view.NeedsYouText);
        Assert.Equal("2 videos selected", _view.QueueSelectionText);
        Assert.False(row.IsSelected);
        var change = Assert.Single(told);
        Assert.Equal((NotifyCollectionChangedAction.Remove, 0), (change.Action, change.OldStartingIndex));
    }

    [Fact]
    public void An_empty_filter_says_so_and_an_empty_queue_goes_back_to_all()
    {
        Queue.Add([Item("done", StepStatus.Done)]);
        Assert.False(_view.NothingShown);
        Assert.False(_view.ShowNeedsYouButton);
        _view.QueueFilter = QueueGroup.NeedsYou;
        Assert.True(_view.NothingShown);
        // The way back stays
        Assert.Equal((true, "Show all"), (_view.ShowNeedsYouButton, _view.NeedsYouButtonText));
        Assert.Equal("Nothing needs you right now.", _view.NothingShownText);
        Queue.Remove("done");
        Assert.Equal(QueueGroup.All, _view.QueueFilter);
        Assert.False(_view.NothingShown);
    }

    [Fact]
    public void Rows_that_come_and_go_are_told_one_by_one_and_many_as_a_new_list()
    {
        var items = Enumerable.Range(0, 60).Select(i => Item("i" + i, StepStatus.Pending)).ToArray();
        var rows = new VirtualQueueRows(item => new QueueRow(item.Id, "", ""));
        rows.Replace(items);
        var copy = rows.Select(row => row.Id).ToList();
        var actions = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) =>
        {
            actions.Add(e.Action);
            // What a list on screen does with it, which must agree with the rows at that moment
            if (e.Action == NotifyCollectionChangedAction.Remove) copy.RemoveAt(e.OldStartingIndex);
            else if (e.Action == NotifyCollectionChangedAction.Add) copy.Insert(e.NewStartingIndex, ((QueueRow)e.NewItems![0]!).Id);
            else copy = [.. rows.Select(row => row.Id)];
            Assert.Equal(rows.Select(row => row.Id), copy);
        };

        rows.Replace([.. items.Where((_, i) => i is not (0 or 7 or 8 or 59))]);
        Assert.Equal(4, actions.Count);
        rows.Replace([.. items.Where((_, i) => i is not (3 or 59))]);
        Assert.Equal(8, actions.Count);
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
        rows.Replace([.. items.Take(20)]);
        rows.Replace([.. items.Take(20).Reverse()]);
        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Reset], actions[8..]);
        Assert.Equal(items.Take(20).Reverse().Select(i => i.Id), copy);
    }

    [Fact]
    public void Thousands_of_files_are_filtered_at_once_and_only_rows_on_screen_are_made()
    {
        Queue.Add(Enumerable.Range(0, 6000).Select(i => Item("i" + i, i % 40 == 0 ? StepStatus.Failed : i % 2 == 0 ? StepStatus.Done : StepStatus.Pending)).ToArray());
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            _view.QueueFilter = QueueGroup.NeedsYou;
            Assert.Equal(150, _view.QueueRows.Count);
            _view.QueueFilter = QueueGroup.InProgress;
            Assert.Equal(3000, _view.QueueRows.Count);
        }
        Assert.Null(_view.QueueRows.Realized("i1"));
        // 20 changes of the filter; a slow test machine gets ten times what they take
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), clock.Elapsed.ToString());
    }

    private static ShellState DemoShell() =>
        new(Path.Combine(Path.GetTempPath(), "unused.json"), new ShellDemo(new ToolsPreferences(), "staff"));

    private QueueItem Item(string name, StepStatus status, string code = "server") => new()
    {
        Id = name,
        Video = new ScannedVideo(Path.Combine(_folder.FullName, name + ".mp4"), 16, 0, "video/mp4", [], null, Path.Combine(_folder.FullName, name + ".jpg"), null, new ImportMetadata { FallbackTitle = name }, []),
        Steps =
        [
            new StepState
            {
                Kind = ImportStepKind.Hash, Status = status, Attempts = status == StepStatus.Failed ? 3 : 0,
                LastErrorCode = status == StepStatus.Failed ? code : null, LastError = status == StepStatus.Failed ? "Previous failure" : null,
            },
        ],
    };

    public void Dispose()
    {
        _view.Dispose();
        _workspace.Dispose();
        _shell.Session.Dispose();
        CultureInfo.CurrentUICulture = _culture;
        _folder.Delete(true);
    }

    [Theory]
    [InlineData(QueueGroup.All, Windows.System.VirtualKey.Down, false, QueueGroup.NeedsYou)]
    [InlineData(QueueGroup.All, Windows.System.VirtualKey.Up, false, QueueGroup.Finished)]
    [InlineData(QueueGroup.Finished, Windows.System.VirtualKey.Right, false, QueueGroup.All)]
    [InlineData(QueueGroup.NeedsYou, Windows.System.VirtualKey.Right, true, QueueGroup.All)]
    [InlineData(QueueGroup.NeedsYou, Windows.System.VirtualKey.Left, true, QueueGroup.InProgress)]
    [InlineData(QueueGroup.NeedsYou, Windows.System.VirtualKey.Tab, false, null)]
    public void The_arrow_keys_choose_the_filter(QueueGroup from, Windows.System.VirtualKey key, bool rightToLeft, QueueGroup? chosen) =>
        Assert.Equal(chosen, from.Arrow(key, rightToLeft));
}
