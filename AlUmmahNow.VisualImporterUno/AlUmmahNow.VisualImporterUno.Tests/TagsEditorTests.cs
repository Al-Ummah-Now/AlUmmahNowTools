using System.Globalization;
using System.Net;
using System.Text;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>A file's tags in the import page: its link, its dialog, and what reaches the queue and the site.</summary>
[Collection("CultureSensitive")]
public sealed class TagsEditorTests : IDisposable, IAsyncLifetime
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Server _server = new();
    private readonly ShellState _shell = ShellState.Start("", new ShellDemo(new ToolsPreferences { PrimaryLanguage = "en" }, "staff"));
    private readonly ImportWorkspace _workspace;
    private readonly BulkImportViewModel _view;

    private sealed class Server : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Calls { get; } = [];
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var onVideo = path.StartsWith("/api/content/videos/", StringComparison.Ordinal);
            var body = onVideo && Status != HttpStatusCode.OK ? "{\"success\":false,\"code\":\"x\",\"error\":\"x\"}"
                : onVideo ? "{\"success\":true,\"result\":{\"tags\":[\"on the site\"]}}"
                : "{\"success\":true,\"result\":{\"batch\":{\"id\":\"batch_1\",\"channelId\":\"ch\",\"name\":null}}}";
            return new HttpResponseMessage(onVideo ? Status : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    public TagsEditorTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _workspace = new ImportWorkspace(_shell, new ImportQueue(Path.Combine(_folder.FullName, "queue.json"), []), _server);
        _view = new BulkImportViewModel(_shell, _workspace, dispatcher: null);
    }

    public Task InitializeAsync() => _shell.Session.RestoreAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        _view.Dispose();
        _workspace.Dispose();
        _shell.Session.Dispose();
        _folder.Delete(recursive: true);
    }

    private ScannedVideo Video(params string[] tags) => new(Path.Combine(_folder.FullName, "lesson.mp4"), 12, 0, "video/mp4", [], null, null, null,
        new ImportMetadata { FallbackTitle = "lesson", TitleEn = "The Fiqh of Fasting", Tags = tags }, []);

    private ReviewRow Found(params string[] tags)
    {
        _view.ShowScan(new ScanResult([Video(tags)], []));
        return _view.ReviewRows.Single();
    }

    [Fact]
    public async Task Tags_changed_in_the_list_go_to_the_queue_and_stay_after_a_rescan()
    {
        var row = Found("a");
        using (var editor = _view.EditTags(row))
        {
            Assert.True(editor.IsReady);
            editor.Field.Type("b, c");
            Assert.True(await editor.SaveAsync());
        }
        Assert.Equal(["a", "b", "c"], row.ForQueue("ch").Video.Metadata.Tags);
        Assert.Null(row.ForQueue("ch").Target);

        row = Found("a");
        Assert.Equal(["a", "b", "c"], row.Tags);
        await _view.AddToQueueCommand.ExecuteAsync(null);
        var item = _workspace.Queue.Items.Single();
        Assert.Equal(["a", "b", "c"], item.Video.Metadata.Tags);
        Assert.Equal(1, item.TagsRevision);
    }

    [Fact]
    public async Task Files_nobody_touched_go_with_their_own_tags()
    {
        Found("a");
        await _view.AddToQueueCommand.ExecuteAsync(null);
        Assert.Equal(0, _workspace.Queue.Items.Single().TagsRevision);
    }

    [Fact]
    public async Task A_tag_that_is_too_long_keeps_the_dialog_open()
    {
        var row = Found("a");
        using var editor = _view.EditTags(row);
        editor.Field.Type(new string('x', 60));
        Assert.False(await editor.SaveAsync());
        Assert.Equal("Tags_TooLong", editor.Field.ProblemKey);
        Assert.Null(row.EditedTags);
    }

    private QueueItem Queued(string? videoId, params string[] tags)
    {
        var item = QueueItem.For(Video(tags), "b1", "ch1", DateTimeOffset.UtcNow);
        item.VideoId = videoId;
        _workspace.Queue.Add([item]);
        return _workspace.Queue.Items.Single();
    }

    [Fact]
    public async Task A_file_not_sent_yet_is_changed_in_the_queue_alone()
    {
        var item = Queued(null, "a");
        using var editor = BulkImportViewModel.QueuedTags(item, "x", _workspace.Queue, _workspace.Api);
        editor.Field.Remove("a");
        editor.Field.Type("b,");
        Assert.True(await editor.SaveAsync());
        Assert.Equal(["b"], item.Video.Metadata.Tags);
        Assert.Equal((1, 0), (item.TagsRevision, item.TagsSent));
        Assert.DoesNotContain(_server.Calls, c => c.Path.StartsWith("/api/content/videos/"));
    }

    [Fact]
    public async Task A_video_on_the_site_shows_and_saves_the_tags_it_has_there()
    {
        var item = Queued("v1", "a");
        using var editor = BulkImportViewModel.QueuedTags(item, "x", _workspace.Queue, _workspace.Api);
        Assert.False(editor.IsReady);
        await editor.LoadAsync();
        Assert.Equal(["on the site"], editor.Field.Tags);
        editor.Field.Type("b,");
        Assert.True(await editor.SaveAsync());
        Assert.Equal("""{"tags":["on the site","b"]}""", _server.Calls.Last(c => c.Method == "PATCH").Body);
        Assert.Equal((1, 1), (item.TagsRevision, item.TagsSent));
    }

    [Fact]
    public async Task Nothing_changed_sends_nothing()
    {
        using var editor = BulkImportViewModel.QueuedTags(Queued("v1", "a"), "x", _workspace.Queue, _workspace.Api);
        await editor.LoadAsync();
        Assert.True(await editor.SaveAsync());
        Assert.DoesNotContain(_server.Calls, c => c.Method == "PATCH");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task Tags_that_cannot_be_read_can_never_be_overwritten(HttpStatusCode status, bool again)
    {
        _server.Status = status;
        using var editor = BulkImportViewModel.QueuedTags(Queued("v1", "a"), "x", _workspace.Queue, _workspace.Api);
        await editor.LoadAsync();
        Assert.False(editor.IsReady);
        Assert.False(await editor.SaveAsync());
        Assert.NotEmpty(editor.Error);
        Assert.Equal(again, editor.Error.Contains(BulkImportViewModel.ErrorText("videos_unreachable", null)));
        Assert.Equal(again, editor.CanLoadAgain);
    }

    [Fact]
    public async Task A_refused_save_keeps_the_dialog_and_what_was_typed()
    {
        var item = Queued("v1", "a");
        using var editor = BulkImportViewModel.QueuedTags(item, "x", _workspace.Queue, _workspace.Api);
        await editor.LoadAsync();
        editor.Field.Type("b,");
        _server.Status = HttpStatusCode.Forbidden;
        Assert.False(await editor.SaveAsync());
        Assert.NotEmpty(editor.Error);
        Assert.Equal(["on the site", "b"], editor.Field.Tags);
        Assert.Equal(0, item.TagsRevision);
    }

    [Fact]
    public void A_queue_row_has_the_link_except_for_a_file_that_is_no_video()
    {
        var row = new QueueRow("1", "lesson.mp4", "lesson");
        var item = QueueItem.For(Video("a"), "b1", "ch1", DateTimeOffset.UtcNow);
        row.Update(item, null);
        Assert.True(row.HasTags);
    }
}
