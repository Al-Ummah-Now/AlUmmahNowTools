using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AlUmmahNow.Data.Services;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// Going to another page and back keeps the chosen channel and everything else chosen on a page (owner's report 2026-12-31: "channel
/// would be empty, although an upload is ongoing"), and what is on its way goes where it was sent.
/// </summary>
[Collection("CultureSensitive")]
public sealed class KeptChoicesTests : IDisposable, IAsyncLifetime
{
    private static readonly ImportChannel Seerah = DemoImport.Channels[1];
    private static readonly ImportChannel Quran = DemoImport.Channels[2];

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Server _server = new();
    private readonly EncodeForever _encode = new();
    private readonly ShellState _shell = ShellState.Start("", new ShellDemo(new ToolsPreferences { PrimaryLanguage = "en" }, "staff"));
    private readonly ImportWorkspace _workspace;

    public KeptChoicesTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _workspace = new ImportWorkspace(_shell, new ImportQueue(QueuePath, [new Checked(), _encode]), _server);
    }

    private string QueuePath => Path.Combine(_folder.FullName, "queue.json");

    public Task InitializeAsync() => _shell.Session.RestoreAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _workspace.Dispose();
        _shell.Session.Dispose();
        try { _folder.Delete(recursive: true); }
        catch (IOException) { }
    }

    /// <summary>admin-api: batches, which can be made to wait, and channels, which can be made to fail.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public TaskCompletionSource? Batch;
        public TaskCompletionSource? Channels;
        public bool ChannelsFail;
        public readonly List<string> BatchChannels = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/content/channels")
            {
                if (Channels is { } wait) await wait.Task.WaitAsync(ct);
                if (ChannelsFail) return Answer(HttpStatusCode.InternalServerError, """{"success":false,"code":"server","error":"x"}""");
            }
            if (path.StartsWith("/api/content/channels/", StringComparison.Ordinal))
                return Answer(HttpStatusCode.OK, """{"success":true,"result":{"id":"x","name":"An older channel"}}""");
            if (path == "/api/admin/import/batches")
            {
                BatchChannels.Add(await request.Content!.ReadAsStringAsync(ct));
                if (Batch is { } wait) await wait.Task.WaitAsync(ct);
                return Answer(HttpStatusCode.OK, """{"success":true,"result":{"batch":{"id":"batch_1","channelId":"ch","name":null}}}""");
            }
            return Answer(HttpStatusCode.OK, """{"success":true,"result":{}}""");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Checked : IImportStep
    {
        public ImportStepKind Kind => ImportStepKind.Hash;
        public Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct) => Task.FromResult(StepResult.Done);
    }

    /// <summary>An encode that got to 42% and goes on until it is stopped.</summary>
    private sealed class EncodeForever : IImportStep
    {
        public int Runs, Stops;
        public readonly TaskCompletionSource Going = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ImportStepKind Kind => ImportStepKind.Encode;

        public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            context.Progress(0.42);
            Going.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Increment(ref Stops); }
            return StepResult.Done;
        }
    }

    // As the page does: it asks for its model each time it opens, and that follows the queue until the page is left
    private BulkImportViewModel Open()
    {
        var page = _workspace.Pages.Get(() => new BulkImportViewModel(_shell, _workspace, dispatcher: null));
        page.Attach();
        return page;
    }

    private QueueViewModel OpenQueue()
    {
        var page = _workspace.Pages.Get(() => new QueueViewModel(_shell, _workspace, dispatcher: null));
        page.Attach();
        return page;
    }

    private BulkImportViewModel ComeBackTo(BulkImportViewModel page)
    {
        page.Detach();
        return Open();
    }

    private void Find(BulkImportViewModel page, params string[] names) => page.ShowScan(new ScanResult(names.Select(name =>
        new ScannedVideo(Path.Combine(_folder.FullName, name + ".mp4"), 12, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = name }, [])).ToArray(), []));

    [Fact]
    public void Everything_chosen_for_an_import_is_there_again()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        (page.FolderPath, page.IncludeSubfolders, page.TranscribeHere, page.TranslateCaptions, page.SpokenLanguageIndex) = ("/lessons", true, false, false, 2);
        Find(page, "one", "two", "three");
        page.ReviewRows[1].IsSelected = false;
        page.ReviewRows[2].EditedTags = ["Fasting"];

        var back = ComeBackTo(page);

        back.SelectedChannel.Should().Be(Seerah);
        back.HasChannel.Should().BeTrue();
        (back.FolderPath, back.IncludeSubfolders, back.TranscribeHere, back.TranslateCaptions, back.SpokenLanguageIndex).Should().Be(("/lessons", true, false, false, 2));
        back.ReviewRows.Select(r => r.IsSelected).Should().Equal(true, false, true);
        back.ReviewRows[2].Tags.Should().Equal("Fasting");
        back.SelectedCount.Should().Be(2);
        back.AddToQueueCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void The_queue_opens_on_the_files_it_was_left_on()
    {
        var queue = OpenQueue();
        _workspace.Queue.Add([QueueItem.For(new ScannedVideo("/v/one.mp4", 1, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "one" }, []), "b", Seerah.Id, DateTimeOffset.UtcNow)]);
        queue.QueueFilter = QueueGroup.InProgress;
        queue.Detach();

        var back = OpenQueue();
        back.Should().BeSameAs(queue);
        back.QueueFilter.Should().Be(QueueGroup.InProgress);
        back.QueueRows.Should().ContainSingle();
        back.Detach();
    }

    [Fact]
    public async Task The_channel_stays_while_the_list_of_channels_loads_and_when_it_fails()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        _server.Channels = new TaskCompletionSource();
        var search = page.ChannelSearch.SearchAsync("qur");

        var back = ComeBackTo(page);
        await search;
        back.SelectedChannel.Should().Be(Seerah);
        back.ChannelSearch.Rows.Should().OnlyContain(r => r.Channel != null, "the search was given up with the page, and nothing says it still runs");

        (_server.Channels, _server.ChannelsFail) = (null, true);
        await back.ChannelSearch.SearchAsync("qur");
        back.ChannelError.Should().NotBeEmpty();
        back.SelectedChannel.Should().Be(Seerah);

        back = ComeBackTo(back);
        back.SelectedChannel.Should().Be(Seerah);
        back.ChannelError.Should().BeEmpty();
    }

    [Fact]
    public async Task Files_go_to_the_channel_they_were_added_for_whatever_is_chosen_later()
    {
        _server.Batch = new TaskCompletionSource();
        var page = Open();
        page.SelectedChannel = Seerah;
        Find(page, "one", "two");
        var adding = page.AddToQueueCommand.ExecuteAsync(null);

        // Left while the server answers, and another channel is chosen after coming back
        var back = ComeBackTo(page);
        back.SelectedChannel = Quran;
        back.AddToQueueCommand.CanExecute(null).Should().BeFalse("the first ones are still being added");
        _server.Batch.SetResult();
        await adding;

        _workspace.Queue.Items.Should().HaveCount(2).And.OnlyContain(i => i.ChannelId == Seerah.Id);
        back.ReviewCount.Should().Be(0);

        Find(back, "three");
        await back.AddToQueueCommand.ExecuteAsync(null);
        back = ComeBackTo(back);
        back.SelectedChannel = Seerah;
        back = ComeBackTo(back);

        _workspace.Queue.Items.Select(i => (i.Video.Metadata.Title, i.ChannelId)).Should().Equal(("one", Seerah.Id), ("two", Seerah.Id), ("three", Quran.Id));
        _server.BatchChannels.Should().HaveCount(2);
        _server.BatchChannels[0].Should().Contain(Seerah.Id);
        _server.BatchChannels[1].Should().Contain(Quran.Id);
        OpenQueue().QueueRows.Select(r => r.Channel).Should().Equal("Seerah Circle · added by hand", "Seerah Circle · added by hand", "Quran Recitations Archive · added by hand");
    }

    [Fact]
    public async Task Nothing_is_added_without_a_channel()
    {
        var page = Open();
        Find(page, "one");
        page.SelectedChannel = null;
        page = ComeBackTo(page);
        page.SelectedChannel.Should().BeNull();
        page.AddToQueueCommand.CanExecute(null).Should().BeFalse();
        await page.AddToQueueCommand.ExecuteAsync(null);
        _workspace.Queue.Count.Should().Be(0);
        _server.BatchChannels.Should().BeEmpty();
        page.ReviewCount.Should().Be(1);
    }

    [Fact]
    public async Task A_running_encode_goes_on_and_shows_how_far_it_is()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        Find(page, "one");
        await page.AddToQueueCommand.ExecuteAsync(null);
        _workspace.Queue.Start();
        await _encode.Going.Task.WaitAsync(TimeSpan.FromSeconds(20));

        for (var visit = 0; visit < 5; visit++)
        {
            page = ComeBackTo(page);
            var queue = OpenQueue();
            await Task.Delay(50);
            var row = queue.QueueRows.Single();
            row.Progress.Should().Be(42);
            row.ShowProgress.Should().BeTrue();
            row.Channel.Should().Be("Seerah Circle · added by hand");
            queue.Detach();
        }
        // Settings, too, only reads
        _ = new AppChoices(_shell, _workspace);

        (_encode.Runs, _encode.Stops).Should().Be((1, 0));
        page.Detach();
        await _workspace.Queue.StopAsync();
        _encode.Stops.Should().Be(1);
    }

    [Fact]
    public async Task What_was_changed_in_Settings_meanwhile_holds_for_the_next_files()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        Find(page, "one");
        page.Detach();
        new AppChoices(_shell, _workspace).ChooseEncode(false);
        _shell.SetEncodeHere(false);

        page = Open();
        await page.AddToQueueCommand.ExecuteAsync(null);
        _workspace.Queue.Items.Single().ServerEncodes.Should().BeTrue();
    }

    [Theory]
    [InlineData("en", "Seerah Circle · added by hand")]
    [InlineData("ar", "حلقة السيرة، أُضيف يدويًا")]
    public async Task The_queue_names_the_channel_after_a_restart_in_the_apps_language(string language, string shown)
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        Find(page, "one");
        await page.AddToQueueCommand.ExecuteAsync(null);
        page.Detach();
        await _workspace.Queue.StopAsync();
        _workspace.Dispose();

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var reopened = new ImportWorkspace(_shell, new ImportQueue(QueuePath, []), _server);
        using (var import = new BulkImportViewModel(_shell, reopened, dispatcher: null))
            import.SelectedChannel?.Id.Should().NotBe(Seerah.Id, "a channel is only chosen by a person");
        using var again = new QueueViewModel(_shell, reopened, dispatcher: null);
        again.QueueRows.Single().Channel.Should().Be(shown);
        reopened.Queue.Items.Single().Channel!.OwnerEmail.Should().BeNull();
    }

    [Fact]
    public async Task A_file_an_older_app_added_asks_for_its_channels_name()
    {
        _workspace.Queue.Add([QueueItem.For(new ScannedVideo("/v/old.mp4", 1, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "old" }, []), "b", "ch_old", DateTimeOffset.UtcNow)]);
        var page = OpenQueue();
        for (var i = 0; i < 100 && !page.QueueRows.Single().HasChannel; i++) await Task.Delay(20);
        page.QueueRows.Single().Channel.Should().Be("An older channel · added by hand");
        page.Detach();
    }

    [Fact]
    public async Task Signing_out_forgets_the_channel()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        page.FolderPath = "/lessons";
        _workspace.Pages.SetPlace(typeof(string), 300);
        page.Detach();

        await _shell.Session.SignOutAsync();
        _workspace.Pages.PlaceOf(typeof(string)).Should().Be(0);
        Open().Should().NotBeSameAs(page);

        await _shell.Session.SignInAsync();
        _shell.Session.State.Should().Be(SessionState.Staff);
        var next = Open();
        next.Should().NotBeSameAs(page);
        next.SelectedChannel.Should().NotBe(Seerah);
        next.FolderPath.Should().NotBe("/lessons");
    }

    [Fact]
    public async Task Another_environment_has_its_own_choices()
    {
        var before = ImportWorkspace.Current;
        var page = before.Pages.Get(() => new BulkImportViewModel(_shell, before, dispatcher: null));
        page.SelectedChannel = Seerah;
        page.Detach();

        await _shell.SwitchEnvironmentAsync(ToolsEnvironmentKind.Qa);
        var after = ImportWorkspace.Current;
        after.Should().NotBeSameAs(before);
        using var next = after.Pages.Get(() => new BulkImportViewModel(_shell, after, dispatcher: null));
        next.SelectedChannel.Should().NotBe(Seerah);
        after.Dispose();
    }

    private sealed class Accounts : IAuthBackend
    {
        public ToolsAccount? Now;
        public string BeginLogin(string redirectUri) => throw new NotSupportedException();
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => throw new NotSupportedException();
        public ToolsAccount? Active() => Now;
        public Task<string?> AccessTokenAsync() => Task.FromResult<string?>(Now is null ? null : "token");
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Staff : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class SomePage : IKeptPage
    {
        public int Visits = 1;
        public object? Took;
        public void ComeBack() => Visits++;
        public void TakeChoices(object before) => Took = before;
    }

    [Fact]
    public async Task Another_account_never_gets_what_the_one_before_chose()
    {
        var accounts = new Accounts { Now = new("usr_1", null, null) };
        var environment = _shell.Session.Environment;
        using var session = new ToolsSession(environment, accounts, new AdminApiClient(environment.AdminApi, new Staff()), new Mock<IBrowserLauncher>().Object, ("", ""));
        var language = "en";
        using var pages = new KeptPages(session, () => language);
        pages.Get(() => new SomePage()).Should().NotBeSameAs(pages.Get(() => new SomePage()), "nobody is signed in");

        await session.RestoreAsync();
        var first = pages.Get(() => new SomePage());
        pages.Get(() => new SomePage()).Should().BeSameAs(first);
        first.Visits.Should().Be(2);

        // In another language the texts are made again, with what was chosen
        language = "ar";
        var arabic = pages.Get(() => new SomePage());
        arabic.Should().NotBeSameAs(first);
        arabic.Took.Should().BeSameAs(first);

        // At once, without a moment in which nobody is signed in
        accounts.Now = new("usr_2", null, null);
        await session.RestoreAsync();
        var other = pages.Get(() => new SomePage());
        other.Should().NotBeSameAs(arabic);
        other.Took.Should().BeNull();
    }

    [Fact]
    public void Another_language_keeps_the_choices()
    {
        var page = Open();
        page.SelectedChannel = Seerah;
        (page.FolderPath, page.TranslateCaptions, page.SpokenLanguageIndex) = ("/lessons", false, 1);
        Find(page, "one", "two");
        page.ReviewRows[0].IsSelected = false;
        page.ReviewRows[1].EditedTags = ["Fasting"];
        page.Detach();

        _shell.Preferences.Language = "ar";
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
        var back = Open();
        back.Should().NotBeSameAs(page);
        back.SelectedChannel.Should().Be(Seerah);
        (back.FolderPath, back.TranslateCaptions, back.SpokenLanguageIndex).Should().Be(("/lessons", false, 1));
        back.ReviewRows.Select(r => r.IsSelected).Should().Equal(false, true);
        back.ReviewRows[1].Tags.Should().Equal("Fasting");
        back.SelectedCount.Should().Be(1);
        back.Detach();
    }

    [Fact]
    public async Task A_language_changed_while_files_are_added_does_not_offer_them_again()
    {
        _server.Batch = new TaskCompletionSource();
        var page = Open();
        page.SelectedChannel = Seerah;
        Find(page, "one", "two");
        page.ReviewRows[1].IsSelected = false;
        var adding = page.AddToQueueCommand.ExecuteAsync(null);
        page.Detach();
        _shell.Preferences.Language = "ar";
        var back = Open();
        string?[] Offered() => back.ReviewRows.Select(r => r.Video.Metadata.FallbackTitle).ToArray();
        Offered().Should().NotContain(["one", "two"]);
        _server.Batch.SetResult();
        await adding;
        // There is no UI thread here, so the list is made anew while this one looks. It is counted once it is whole
        for (var i = 0; i < 500 && back.ReviewCount != 1; i++) await Task.Delay(20);
        Offered().Should().Equal("two");
        back.Detach();
    }

    [Fact]
    public async Task Social_sources_keep_the_channel_and_the_form()
    {
        SocialSourcesViewModel Visit() => _workspace.Pages.Get(() => new SocialSourcesViewModel(_workspace));
        var page = Visit();
        page.SelectedChannel = Seerah;
        (page.NetworkIndex, page.ScheduleIndex, page.Address, page.Label, page.PermissionBy, page.PermissionNote) = (1, 1, "name.bsky.social", "Lessons", "Ahmad", "All posts");
        page.Dispose();

        var back = Visit();
        await back.AttachAsync();
        back.SelectedChannel.Should().Be(Seerah);
        back.ShowPickChannel.Should().BeFalse();
        (back.NetworkIndex, back.ScheduleIndex, back.Address, back.Label, back.PermissionBy, back.PermissionNote)
            .Should().Be((1, 1, "name.bsky.social", "Lessons", "Ahmad", "All posts"));
        back.Dispose();

        _shell.Preferences.Language = "ar";
        var arabic = Visit();
        arabic.Should().NotBeSameAs(back);
        (arabic.SelectedChannel, arabic.NetworkIndex, arabic.Address).Should().Be((Seerah, 1, "name.bsky.social"));
        arabic.Dispose();

        await _shell.Session.SignOutAsync();
        Visit().SelectedChannel.Should().NotBe(Seerah);
    }

    [Fact]
    public async Task Video_tools_keep_a_location_that_was_typed_and_not_saved()
    {
        var manager = new Mock<IFFmpegManagerService>();
        manager.SetupGet(m => m.FFmpegPath).Returns("/bin/ffmpeg");
        manager.SetupGet(m => m.FFprobePath).Returns("/bin/ffprobe");
        manager.Setup(m => m.VerifyFFmpegInstallationAsync()).ReturnsAsync(new FFmpegStatus
        {
            IsFullyInstalled = true,
            FFmpegExists = true, FFprobeExists = true, FFmpegWorks = true, FFprobeWorks = true, FFmpegPath = "/bin/ffmpeg", FFprobePath = "/bin/ffprobe",
        });
        FFmpegSettingsViewModel Visit() => _workspace.Pages.Get(() => new FFmpegSettingsViewModel(NullLogger<FFmpegSettingsViewModel>.Instance, manager.Object, new Mock<ISettingsStore>().Object));
        var page = Visit();
        page.FFmpegPath = "/typed/ffmpeg";

        var back = Visit();
        back.FFmpegPath.Should().Be("/typed/ffmpeg");
        back.FFprobePath.Should().Be("/bin/ffprobe");
        back.IsInstalled.Should().BeTrue();

        // Asked for, the check says what is used
        await back.VerifyInstallationAsync();
        back.FFmpegPath.Should().Be("/bin/ffmpeg");
    }

    /// <summary>What is kept by <see cref="PageModels"/> is only kept well by a page that lets go of it.</summary>
    [Fact]
    public void Every_page_that_is_kept_follows_its_visits()
    {
        var kept = Regex.Matches(AppFiles.Code().Single(f => f.Name == "PageModels.cs").Text, @"Keep<(\w+)>\(services\)").Select(m => m.Groups[1].Value).ToArray();
        kept.Should().HaveCountGreaterThan(3);
        var pages = AppFiles.Code().Select(f => f.Text).ToArray();
        foreach (var model in kept)
            pages.Single(p => p.Contains($"GetService<{model}>")).Should().Contain("PageVisit.Follow(this, ");
    }
}
