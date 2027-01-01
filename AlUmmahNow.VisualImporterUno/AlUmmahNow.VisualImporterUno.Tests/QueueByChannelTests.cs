using System.Globalization;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Tenancy;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The Queue page by channel and by source: what it shows, counts, acts on and pauses.</summary>
[Collection("CultureSensitive")]
public class QueueByChannelTests : IDisposable
{
    private static readonly ImportChannel Seerah = new("ch-seerah", "Seerah Lessons", "seerah", "a@example.com", new Dictionary<string, string> { ["ar"] = "دروس السيرة" });
    private static readonly ImportChannel Fiqh = new("ch-fiqh", "Fiqh Circles", "fiqh", "b@example.com");
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly ShellState _shell;
    private ImportWorkspace _workspace;

    private sealed class SignedOut : IAuthBackend
    {
        public string BeginLogin(string redirectUri) => throw new NotSupportedException();
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => throw new NotSupportedException();
        public ToolsAccount? Active() => null;
        public Task<string?> AccessTokenAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }
    }

    public QueueByChannelTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _shell = new ShellState(Path.Combine(_root.FullName, "preferences.json"), null, [ToolsBrands.Default], _ => new SignedOut());
        _workspace = OpenWorkspace();
    }

    private ImportWorkspace OpenWorkspace() =>
        new(_shell, new ImportQueue(Path.Combine(_root.FullName, "queue.json"), []), folders: Path.Combine(_root.FullName, "folders.db"));

    public void Dispose()
    {
        _workspace.Dispose();
        CultureInfo.CurrentUICulture = _culture;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    private ImportQueue Queue => _workspace.Queue;
    private QueueViewModel Open() => new(_shell, _workspace, dispatcher: null);
    private static string[] Shown(QueueViewModel view) => [.. view.QueueRows.Select(row => row.Id)];
    private static string Plain(string text) => text.Replace('\u00A0', ' ');
    private ItemPhase[] Phases(params string[] ids) => [.. ids.Select(id => Queue.Find(id)!.Phase)];

    private FolderPair AddFolder(ImportChannel channel, string name) =>
        _workspace.Folders!.Add(channel, Directory.CreateDirectory(Path.Combine(_root.FullName, name)).FullName, true, new FolderChoices());

    private QueueItem Item(string id, ImportChannel channel, string? pair = null, StepStatus status = StepStatus.Pending, bool named = true, int minute = 0) => new()
    {
        Id = id, ChannelId = channel.Id, Channel = named ? channel : null, PairId = pair, CreatedAt = Now.AddMinutes(minute),
        Video = new ScannedVideo(Path.Combine(_root.FullName, id + ".mp4"), 16, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = id }, []),
        Steps = [new StepState { Kind = ImportStepKind.Hash, Status = status, Attempts = status == StepStatus.Failed ? 3 : 0, LastErrorCode = status == StepStatus.Failed ? "server" : null, Retryable = true }],
    };

    private FolderPair Fill()
    {
        var folder = AddFolder(Seerah, "Lessons");
        Queue.Add([Item("s-hand", Seerah), Item("f-hand", Fiqh), Item("s-folder", Seerah, folder.Id), Item("s-done", Seerah, folder.Id, StepStatus.Done), Item("f-failed", Fiqh, null, StepStatus.Failed)]);
        return folder;
    }

    [Fact]
    public async Task Channel_and_source_choose_together_what_is_shown_counted_and_acted_on()
    {
        var folder = Fill();
        using var view = Open();
        Assert.Equal([null, Seerah.Id, Fiqh.Id], view.QueueChannels.Select(c => c.ChannelId));
        Assert.Equal(["5 videos", "3 videos", "2 videos"], view.QueueChannels.Select(c => Plain(c.Detail)));
        Assert.Equal([null, "", folder.Id], view.QueueSources.Select(s => s.PairId));
        Assert.Equal(("The whole queue", "5 videos", true), (view.ScopeName, Plain(view.ScopeCount), view.HasQueueSources));

        view.ShowChannel(Seerah.Id);
        Assert.Equal(["s-hand", "s-folder", "s-done"], Shown(view));
        Assert.Equal(["3 videos", "1 video", "2 videos"], view.QueueSources.Select(s => Plain(s.Detail)));
        view.Show(Seerah.Id, folder.Id);
        Assert.Equal(["s-folder", "s-done"], Shown(view));
        Assert.Equal(("Folder of Seerah Lessons", "Pause (1)", "Clear finished (1)", "Select these (2)"), (view.ScopeName, view.PauseText, view.ClearText, view.SelectText));
        view.QueueFilter = QueueGroup.InProgress;
        Assert.Equal("In progress: 1 video", Plain(view.ScopeCount));

        // Another channel has no such folder: from everywhere again
        view.QueueFilter = QueueGroup.All;
        view.QueueChannel = view.QueueChannels.Single(c => c.ChannelId == Fiqh.Id);
        Assert.Equal([null, ""], view.QueueSources.Select(s => s.PairId));
        Assert.Equal(["f-hand", "f-failed"], Shown(view));

        await view.PauseAllCommand.ExecuteAsync(null);
        Assert.Equal([ItemPhase.Waiting, ItemPhase.Paused], Phases("s-hand", "f-hand"));
        Assert.False(Queue.Find("s-folder")!.Paused);
        await view.RetryAllFailedCommand.ExecuteAsync(null);
        Assert.NotEqual(ItemPhase.Failed, Queue.Find("f-failed")!.Phase);
        await view.ClearFinishedCommand.ExecuteAsync(null);
        Assert.NotNull(Queue.Find("s-done"));
    }

    [Fact]
    public async Task Pausing_a_channel_holds_it_alone_and_its_pause_is_in_sight_until_it_is_ended()
    {
        Fill();
        using var view = Open();
        view.ShowChannel(Fiqh.Id);
        Assert.Equal("Pause new uploads: Fiqh Circles", view.NewUploadsText);
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.Equal([ItemPhase.Waiting, ItemPhase.Held], Phases("s-hand", "f-hand"));
        Assert.Null(Queue.Find("s-folder")!.HeldBy);
        Assert.Equal(("Resume new uploads: Fiqh Circles", true, false), (view.NewUploadsText, view.NewPaused, view.HasPauses));
        Assert.Equal("Waiting: this channel is paused", view.QueueRows.Single(r => r.Id == "f-hand").Status);

        // Added later: it waits too
        Queue.Add([Item("f-later", Fiqh), Item("s-later", Seerah)]);
        Assert.Equal([ItemPhase.Held, ItemPhase.Waiting], Phases("f-later", "s-later"));

        view.Show(null, null);
        var pause = Assert.Single(view.Pauses);
        Assert.Equal(("Paused: Fiqh Circles", "Videos waiting: 3", false), (pause.Title, Plain(pause.Waiting), view.NewPaused));
        Assert.Equal("3 videos · paused", Plain(view.QueueChannels.Single(c => c.ChannelId == Fiqh.Id).Detail));
        view.ShowChannel(Seerah.Id);
        Assert.Empty(view.Pauses);
        view.Show(null, null);
        await view.ResumeAsync(view.Pauses[0]);
        Assert.Equal((false, ItemPhase.Waiting), (view.HasPauses, Queue.Find("f-hand")!.Phase));
    }

    [Fact]
    public async Task A_folder_has_one_pause_here_and_on_its_own_page()
    {
        var folder = Fill();
        using var view = Open();
        view.ShowFrom(folder.Id);
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.True(_workspace.Folders!.Chosen.Single().Paused);
        Assert.Empty(Queue.Holds);
        Assert.Equal([ItemPhase.Waiting, ItemPhase.Held], Phases("s-hand", "s-folder"));
        Assert.Equal(("Waiting: its folder is paused", "Resume new uploads: Folder of Seerah Lessons"), (view.QueueRows.Single(r => r.Id == "s-folder").Status, view.NewUploadsText));

        // Resumed on the Channel folders page: known here
        _workspace.Folders.Resume(folder.Id);
        Assert.Equal((false, "Pause new uploads: Folder of Seerah Lessons"), (view.NewPaused, view.NewUploadsText));
    }

    [Fact]
    public async Task A_wider_pause_is_said_and_ended_where_it_holds()
    {
        Fill();
        using var view = Open();
        view.ShowFrom("");
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        view.Show(Seerah.Id, "");
        Assert.Equal((true, "Resume new uploads: Added by hand"), (view.NewPaused, view.NewUploadsText));
        // Only a part of the channel is paused: the rest can be
        view.Show(Seerah.Id, null);
        Assert.Equal(("Pause new uploads: Seerah Lessons", "Paused: Added by hand"), (view.NewUploadsText, Assert.Single(view.Pauses).Title));
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.Equal([ItemPhase.Held, ItemPhase.Held], Phases("s-hand", "s-folder"));
        view.Show(null, null);
        Assert.Equal(["Paused: Added by hand", "Paused: Seerah Lessons"], view.Pauses.Select(p => p.Title));
        // The whole queue's is the button's own, and ending it leaves the others
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.Equal((true, "Resume new uploads", 2), (Queue.NewPaused, view.NewUploadsText, view.Pauses.Count));
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.Equal((false, 2), (Queue.NewPaused, view.Pauses.Count));
    }

    [Fact]
    public void After_a_restart_the_pauses_are_there_also_over_an_empty_queue()
    {
        Queue.Add([Item("f-hand", Fiqh)]);
        Queue.Hold(new(Fiqh.Id, null), Fiqh);
        Queue.PauseNew();
        Queue.RemoveAll();
        _workspace.Dispose();
        _workspace = OpenWorkspace();
        using var view = Open();
        Assert.Equal((false, true), (view.HasQueue, view.HasPauses));
        Assert.Equal(["Paused: The whole queue", "Paused: Fiqh Circles"], view.Pauses.Select(p => p.Title));
    }

    [Fact]
    public void A_chosen_channel_without_files_is_shown_empty_never_as_everything()
    {
        Queue.Add([Item("s-hand", Seerah), Item("f-hand", Fiqh)]);
        using var view = Open();
        view.ShowChannel(Fiqh.Id);
        var chosen = view.QueueChannel;
        Queue.Remove("f-hand");
        Assert.Same(chosen, view.QueueChannel);
        Assert.Equal((true, "Nothing for this channel is in the queue.", "0 videos"), (view.NothingShown, view.NothingShownText, Plain(chosen!.Detail)));
        Assert.Empty(Shown(view));
        // Only with nothing left at all does the next file show whatever it is
        Queue.Remove("s-hand");
        Assert.True(view.ShowsEverything);
    }

    [Fact]
    public void Entries_stay_the_same_ones_while_files_come_and_go()
    {
        Fill();
        using var view = Open();
        var (channels, sources) = (view.QueueChannels.ToArray(), view.QueueSources.ToArray());
        view.ShowChannel(Seerah.Id);
        Queue.Remove("s-hand");
        Queue.Add([Item("new", Fiqh)]);
        Assert.Equal(channels, view.QueueChannels);
        Assert.Equal(sources, view.QueueSources);
        Assert.Same(channels[1], view.QueueChannel);
    }

    [Fact]
    public void A_renamed_channel_has_its_newest_name_everywhere_and_one_without_a_name_says_so()
    {
        var renamed = Seerah with { Name = "Seerah Evenings", NameLocalized = null };
        Queue.Add([Item("new", renamed, minute: 9), Item("old", Seerah), Item("nameless", new ImportChannel("ch-gone", "", null, null), named: false)]);
        using var view = Open();
        Assert.Equal(["All channels", "Seerah Evenings", "Channel name not available"], view.QueueChannels.Select(c => c.Name));
        Assert.Equal(["Seerah Evenings · added by hand", "Seerah Evenings · added by hand"], view.QueueRows.Take(2).Select(r => r.Channel));
    }

    [Fact]
    public void Removing_asks_with_every_channel_and_its_number()
    {
        Fill();
        using var view = Open();
        view.SelectQueueCommand.Execute(null);
        var (request, files) = view.RemoveAllRequest(selectedOnly: true);
        Assert.Equal(5, files.Count);
        Assert.Contains("Seerah Lessons: 3", request.Lines);
        Assert.Contains("Fiqh Circles: 2", request.Lines);
        view.ShowChannel(Fiqh.Id);
        view.SelectQueueCommand.Execute(null);
        (request, files) = view.RemoveAllRequest(selectedOnly: true);
        Assert.Equal(["f-hand", "f-failed"], files);
        Assert.DoesNotContain(request.Lines, line => line.Contains("Seerah"));
    }

    [Fact]
    public void Arabic_says_whose_and_how_many()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        Fill();
        Queue.Hold(new(Seerah.Id, ""), Seerah);
        using var view = Open();
        Assert.Equal("متوقف مؤقتًا: دروس السيرة، أُضيفت يدويًا", Assert.Single(view.Pauses).Title);
        Assert.Equal("دروس السيرة، أُضيف يدويًا", view.QueueRows[0].Channel);
        view.QueueFilter = QueueGroup.InProgress;
        Assert.Equal("قيد العمل: ٣ مرئيات", Plain(view.ScopeCount));
    }

    [Fact]
    public void The_dashboard_lists_what_failed_by_hand_for_each_channel()
    {
        Fill();
        Queue.Add([Item("f-failed-2", Fiqh, null, StepStatus.Failed), Item("s-failed", Seerah, null, StepStatus.Failed), Item("s-folder-failed", Seerah, "gone", StepStatus.Failed)]);
        Assert.Equal([(Fiqh.Id, "Fiqh Circles", 2), (Seerah.Id, "Seerah Lessons", 1)], DashboardViewModel.FailedOf(_workspace).Select(f => (f.ChannelId, f.Name, f.Files)));
        Assert.Equal(4, WorkspaceView.StoppedIn(Queue));
    }

    [Fact]
    public void Import_says_when_what_is_sent_would_wait()
    {
        using var import = new BulkImportViewModel(_shell, _workspace, dispatcher: null);
        import.Attach();
        var told = 0;
        import.PropertyChanged += (_, e) => told += e.PropertyName == nameof(import.PausedNote) ? 1 : 0;
        import.SelectedChannel = Seerah;
        Assert.Equal("", import.PausedNote);
        Queue.Hold(new(Fiqh.Id, null));
        Assert.Equal("", import.PausedNote);
        Queue.Hold(new(Seerah.Id, null));
        Assert.StartsWith("New uploads for this channel are paused.", import.PausedNote);
        Assert.Equal(3, told);
        Queue.Release(new(Seerah.Id, null));
        Queue.Hold(new(null, ""));
        Assert.StartsWith("New uploads of videos added by hand are paused.", import.PausedNote);
        Queue.PauseNew();
        Assert.StartsWith("New uploads are paused.", import.PausedNote);
    }

    private sealed class Names : HttpMessageHandler
    {
        public readonly List<string> Asked = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"result\":{\"id\":\"ch-old\",\"name\":\"Fiqh Circles\",\"handle\":\"old.fiqh-1\"}}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public async Task The_dashboard_asks_for_a_name_it_does_not_have_without_a_visit_to_the_queue()
    {
        using var shell = new Disposed(ShellState.Start("", new ShellDemo(new ToolsPreferences { PrimaryLanguage = "en" }, "staff")));
        await shell.State.Session.RestoreAsync();
        var server = new Names();
        using var queue = new ImportQueue(Path.Combine(_root.FullName, "old.json"), []);
        queue.Add([Item("old", new ImportChannel("ch-old", "", null, null), null, StepStatus.Failed, named: false), Item("f", Fiqh, null, StepStatus.Failed)]);
        using var workspace = new ImportWorkspace(shell.State, queue, server);
        Assert.Null(DashboardViewModel.FailedOf(workspace).Single(f => f.ChannelId == "ch-old").Name);

        var dashboard = new DashboardViewModel(workspace, null);
        dashboard.Show(new([], DashboardViewModel.FailedOf(workspace)));
        Assert.Empty(server.Asked);
        dashboard.Attach();
        dashboard.Show(new([], DashboardViewModel.FailedOf(workspace)));
        for (var i = 0; i < 200 && DashboardViewModel.FailedOf(workspace).Any(f => f.Name is null); i++) await Task.Delay(10);
        Assert.Equal("/api/content/channels/ch-old", Assert.Single(server.Asked));
        // Its name is another channel's too
        Assert.Equal(["Fiqh Circles @fiqh", "Fiqh Circles @old.fiqh-1"], DashboardViewModel.FailedOf(workspace).Select(f => f.Name).Order());
        dashboard.Detach();
    }

    private sealed record Disposed(ShellState State) : IDisposable
    {
        public void Dispose() => State.Session.Dispose();
    }

    [Fact]
    public void Channels_with_one_name_are_told_apart_by_handle_or_id_everywhere()
    {
        var twin = new ImportChannel("ch-twin", "seerah lessons ", "seerah-2", null);
        var bare = new ImportChannel("ch-bare", "Seerah Lessons", null, null);
        Queue.Add([Item("a", Seerah), Item("b", twin), Item("c", bare), Item("d", Fiqh)]);
        Queue.Hold(new(twin.Id, null), twin);
        using var view = Open();
        Assert.Equal(["All channels", "Seerah Lessons @seerah", "seerah lessons  @seerah-2", "Seerah Lessons #ch-bare", "Fiqh Circles"], view.QueueChannels.Select(c => c.Name));
        Assert.Equal("Paused: seerah lessons  @seerah-2", Assert.Single(view.Pauses).Title);
        Assert.Equal("Seerah Lessons @seerah · added by hand", view.QueueRows[0].Channel);
        view.SelectQueueCommand.Execute(null);
        Assert.Contains("Seerah Lessons #ch-bare: 1", view.RemoveAllRequest(selectedOnly: true).Request.Lines);
        view.ShowChannel(Seerah.Id);
        Assert.Equal("Seerah Lessons @seerah", view.ScopeName);

        // In an Arabic line the sign stays before the handle
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var names = new ChannelNames().Read([Item("a", Seerah), Item("b", twin with { Name = "x", NameLocalized = Seerah.NameLocalized })], [], []);
        Assert.Equal("دروس السيرة \u200E@seerah\u200E", names[Seerah.Id]);
    }

    [Fact]
    public void A_handle_stays_in_one_piece_when_an_arabic_line_is_put_in_order()
    {
        Assert.Equal("3 :دروس السيرة @al-seerah.1", Loc.RightToLeftLine("دروس السيرة @al-seerah.1: 3"));
    }

    [Fact]
    public async Task The_bar_says_which_folder_and_what_pause_new_uploads_is_about()
    {
        var (first, second) = (AddFolder(Seerah, "Lessons"), AddFolder(Seerah, "Evenings"));
        Queue.Add([Item("a", Seerah, first.Id), Item("b", Seerah, second.Id)]);
        using var view = Open();
        Assert.Equal((false, ""), (view.HasScopeFolder, view.ScopeFolder));
        view.Show(Seerah.Id, second.Id);
        Assert.Equal(("Folder of Seerah Lessons", second.Folder, true), (view.ScopeName, view.ScopeFolder, view.HasScopeFolder));
        view.QueueFilter = QueueGroup.InProgress;
        Assert.Equal("Pause new uploads: for all groups, and for videos added later.", view.NewUploadsScope);
        await view.ToggleNewUploadsCommand.ExecuteAsync(null);
        Assert.Equal("Resume new uploads: for all groups, and for videos added later.", view.NewUploadsScope);
    }

    [Fact]
    public async Task Resuming_one_channel_of_a_paused_queue_is_also_for_what_is_sent_to_it_later()
    {
        Fill();
        using var view = Open();
        using var import = new BulkImportViewModel(_shell, _workspace, dispatcher: null);
        import.Attach();
        import.SelectedChannel = Fiqh;
        await view.PauseAllCommand.ExecuteAsync(null);
        Assert.StartsWith("The queue is paused.", import.PausedNote);

        view.ShowChannel(Seerah.Id);
        await view.ResumeAllCommand.ExecuteAsync(null);
        Assert.StartsWith("The queue is paused.", import.PausedNote);
        import.SelectedChannel = Seerah;
        Assert.Equal("", import.PausedNote);
        Queue.Add([Item("s-later", Seerah), Item("f-later", Fiqh)]);
        Assert.Equal([ItemPhase.Waiting, ItemPhase.Paused], Phases("s-later", "f-later"));

        // The last paused files go on by their own rows: the note goes too
        import.SelectedChannel = Fiqh;
        foreach (var item in Queue.Items.Where(i => i.Phase == ItemPhase.Paused).ToList())
        {
            Assert.NotEqual("", import.PausedNote);
            Queue.Resume(item.Id);
        }
        Assert.Equal("", import.PausedNote);
    }

    [Theory]
    [InlineData(-9910, 100, true)]
    [InlineData(-9551, 400, true)]
    [InlineData(20000, 100, true)]
    // One pixel outside, or a few screens up the list: checked like any other
    [InlineData(-101, 100, false)]
    [InlineData(-3000, 100, false)]
    [InlineData(801, 100, false)]
    [InlineData(300, 100, false)]
    public void The_scroll_check_leaves_out_only_rows_laid_thousands_of_pixels_away(double top, double height, bool parked) =>
        Assert.Equal(parked, DemoScroll.IsParkedAt(new Windows.Foundation.Rect(20, top, 600, height), new Windows.Foundation.Size(1200, 800)));
}
