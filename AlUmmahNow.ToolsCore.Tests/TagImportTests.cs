using System.Net;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>A file's tags from its folder to the site (AUN-939).</summary>
public class TagImportTests
{
    private const string TooLong = "The rulings of fasting for travellers and the sick in Ramadan";
    private const string Shortened = "The rulings of fasting for travellers and the sick";

    [Fact]
    public void Tags_in_a_csv_are_trimmed_and_split_at_either_languages_separators()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        Temp.Write(dir, "metadata.csv", "file,tags\nlesson.mp4,\"  fiqh  , Friday   sermon ؛ #صلاة_الفجر #فقه، FIQH,, \u200Fدعاء\u200F ; " + TooLong + "\"\n");
        var tags = Assert.Single(FolderScanner.Scan(dir, false, null).Videos).Metadata.Tags;
        // The long one is kept whole here: it can still be changed before the file is sent
        Assert.Equal(new[] { "fiqh", "Friday sermon", "صلاة الفجر", "فقه", "دعاء", TooLong }, tags);
    }

    [Theory]
    [InlineData("""["  fiqh  ","Friday   sermon ","#salah, FIQH",null,""," "]""")]
    [InlineData("\"  fiqh  , Friday   sermon , #salah, FIQH, , \"")]
    public void Tags_in_a_json_beside_the_video_follow_the_same_rules(string tags)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        Temp.Write(dir, "lesson.json", "{\"title\":\"Lesson\",\"tags\":" + tags + "}");
        Assert.Equal(new[] { "fiqh", "Friday sermon", "salah" }, Assert.Single(FolderScanner.Scan(dir, false, null).Videos).Metadata.Tags);
    }

    [Fact]
    public void Tags_from_yt_dlp_follow_the_same_rules()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var path = Temp.YtDlpInfo(dir);
        var info = JsonNode.Parse(File.ReadAllText(path))!;
        info["tags"] = new JsonArray("  Geometry ", "#proof  ", "geometry", "Euclid   of Alexandria", "a, b");
        File.WriteAllText(path, info.ToJsonString());
        Assert.Equal(new[] { "Geometry", "proof", "Euclid of Alexandria", "a", "b" }, Assert.Single(FolderScanner.Scan(dir, false, null).Videos).Metadata.Tags);
    }

    private static QueueItem Item(params string[] tags)
    {
        var dir = Temp.Folder();
        var path = Temp.Bytes(dir, "lesson.mp4", 1500);
        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        var item = QueueItem.For(video with { Metadata = video.Metadata with { Tags = tags } }, "b1", "ch1", DateTimeOffset.UtcNow);
        (item.Sha256, item.FingerprintHash) = FileHasher.HashAsync(path, null, default).GetAwaiter().GetResult();
        item.VideoChecked = item.VideoProbed = true;
        return item;
    }

    private static UploadStep Step(FakeServer server) =>
        new(new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), server),
            new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"));

    [Fact]
    public async Task A_tag_that_is_too_long_is_shortened_and_named_in_the_log_and_the_file_goes_up()
    {
        var server = new FakeServer();
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(Item(" fiqh ", TooLong), context, default));
        Assert.Equal("fiqh," + Shortened, server.LastItemBody!["tags"]!.GetValue<string>());
        Assert.Equal(new[] { TooLong, Shortened }, Assert.Single(context.Entries, e => e.Code == "tag_shortened").Args);
        Assert.DoesNotContain(context.Entries, e => e.Code.StartsWith("tags_"));
        Assert.Contains("item-1", server.Uploaded);
    }

    [Fact]
    public async Task Tags_over_the_limit_are_left_out_and_named()
    {
        var server = new FakeServer();
        var context = new RecordingContext();
        await Step(server).RunAsync(Item(Enumerable.Range(1, 31).Select(i => "t" + i).ToArray()), context, default);
        Assert.Equal(30, server.LastItemBody!["tags"]!.GetValue<string>().Split(',').Length);
        Assert.Equal(new[] { "t31", "30" }, Assert.Single(context.Entries, e => e.Code == "tag_left_out").Args);
    }

    [Fact]
    public async Task Tags_changed_while_the_file_goes_up_reach_its_video()
    {
        var server = new FakeServer();
        var item = Item("a");
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), []);
        queue.Add([item]);
        item = queue.Find(item.Id)!;
        server.BeforePatch = (_, _, _) =>
        {
            if (item.TagsRevision == 0) queue.SetTags(item.Id, ["b", "c"]);
            return Task.CompletedTask;
        };
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, context, default));
        Assert.Equal("a", server.LastItemBody!["tags"]!.GetValue<string>());
        var sent = Assert.Single(server.Calls, c => c is { Method: "PATCH", Path: "/api/content/videos/vid-1" });
        Assert.Equal("""{"tags":["b","c"]}""", sent.Body);
        Assert.Single(context.Entries, e => e.Code == "tags_updated");
        Assert.Equal(item.TagsRevision, item.TagsSent);
    }

    [Fact]
    public async Task Tags_the_site_refuses_never_stop_the_file()
    {
        var server = new FakeServer { TagsStatus = HttpStatusCode.BadRequest };
        var item = Item("a");
        server.BeforePatch = (_, _, _) =>
        {
            item.TagsRevision = 1;
            return Task.CompletedTask;
        };
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, context, default));
        Assert.Single(context.Entries, e => e.Code == "tags_not_updated");
        Assert.Contains("item-1", server.Uploaded);
    }

    [Fact]
    public async Task A_video_the_channel_has_keeps_its_own_tags()
    {
        var item = Item("a");
        item.TagsRevision = 1;
        var server = new FakeServer { AlreadyImportedSha = item.Sha256 };
        var context = new RecordingContext();
        await Step(server).RunAsync(item, context, default);
        Assert.True(item.AlreadyImported);
        Assert.Single(context.Entries, e => e.Code == "tags_kept");
        Assert.DoesNotContain(server.Calls, c => c is { Method: "PATCH" });
    }

    [Fact]
    public void Changed_tags_are_saved_with_the_queue()
    {
        var path = Path.Combine(Temp.Folder(), "queue.json");
        string id;
        using (var queue = new ImportQueue(path, []))
        {
            var item = Item("a");
            id = item.Id;
            queue.Add([item]);
            queue.SetTags(id, ["a"]);
            Assert.Equal(0, queue.Find(id)!.TagsRevision);
            queue.SetTags(id, ["b"]);
            queue.SetTags(id, ["c"], sent: true);
        }
        using var reopened = new ImportQueue(path, []);
        var saved = reopened.Find(id)!;
        Assert.Equal(new[] { "c" }, saved.Video.Metadata.Tags);
        Assert.Equal((2, 2), (saved.TagsRevision, saved.TagsSent));
    }

    // The calls

    private static (ImportApiClient Api, List<(string Method, string Url, string Body)> Calls) Client(string result)
    {
        var calls = new List<(string, string, string)>();
        var handler = new FakeHandler
        {
            Answer = request =>
            {
                calls.Add((request.Method.Method, request.RequestUri!.PathAndQuery, request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? ""));
                return FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":" + result + "}");
            },
        };
        return (new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), handler), calls);
    }

    [Fact]
    public async Task Asks_for_the_channels_tags()
    {
        var (api, calls) = Client("""{"suggestions":[{"tag":" fiqh ","language":"en","source":"channel"},{"tag":"","source":"glossary"},{"tag":"صلاة","language":"ar","source":"glossary"},{}]}""");
        var found = await api.TagSuggestionsAsync("ch1", "صلا & x", 20);
        Assert.Equal(new[] { new TagSuggestion("fiqh", "en", "channel"), new TagSuggestion("صلاة", "ar", "glossary") }, found);
        Assert.Equal(("GET", "/api/admin/import/channels/ch1/tag-suggestions?limit=20&q=" + Uri.EscapeDataString("صلا & x"), ""), Assert.Single(calls));
    }

    [Fact]
    public async Task Asks_for_a_videos_tags_with_what_is_known_of_it()
    {
        var (api, calls) = Client("""{"status":"pending","suggestions":[{"tag":"fiqh","language":"en","source":"title"}]}""");
        var found = await api.VideoTagsAsync("ch1", new VideoTagText("v1", "Fiqh", "", "", "وصف"), ["a"]);
        Assert.True(found.IsPending);
        Assert.Single(found.Suggestions);
        var (method, url, body) = Assert.Single(calls);
        Assert.Equal(("POST", "/api/admin/import/channels/ch1/tag-suggestions"), (method, url));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"videoId":"v1","title":{"en":"Fiqh"},"description":{"ar":"وصف"},"tags":["a"]}"""), JsonNode.Parse(body)));
    }

    [Fact]
    public async Task Asks_for_the_other_languages_words()
    {
        var (api, calls) = Client("""{"counterparts":[{"tag":"Prayer","language":"en","counterpart":"صلاة","counterpartLanguage":"ar"},{"tag":"x"}]}""");
        Assert.Equal(new[] { new TagCounterpart("Prayer", "صلاة", "ar") }, await api.TagCounterpartsAsync("ch1", ["Prayer", "x"]));
        Assert.Equal(("POST", "/api/admin/import/channels/ch1/tag-counterparts"), (calls[0].Method, calls[0].Url));
    }

    [Fact]
    public async Task Reads_and_replaces_the_tags_a_video_has()
    {
        var (api, calls) = Client("""{"id":"v1","tags":["a","b"]}""");
        Assert.Equal(new[] { "a", "b" }, await api.GetVideoTagsAsync("v1"));
        await api.UpdateVideoTagsAsync("v1", ["c"]);
        Assert.Equal(new[] { ("GET", "/api/content/videos/v1", ""), ("PATCH", "/api/content/videos/v1", """{"tags":["c"]}""") }, calls);
    }

    [Fact]
    public void A_placeholder_title_says_nothing_about_the_video()
    {
        ScannedVideo Video(ImportMetadata metadata) => new("/a/x.mp4", 1, 0, "video/mp4", [], null, null, null, metadata, []);
        Assert.True(VideoTagText.Of(Video(new ImportMetadata { FallbackTitle = "video 12" })).IsEmpty);
        Assert.False(VideoTagText.Of(Video(new ImportMetadata { FallbackTitle = "video 12" }), "v1").IsEmpty);
        var titled = VideoTagText.Of(Video(new ImportMetadata { FallbackTitle = "x", TitleAr = " فقه الصيام " }));
        Assert.Equal(("", "فقه الصيام"), (titled.TitleEn, titled.TitleAr));
    }
}
