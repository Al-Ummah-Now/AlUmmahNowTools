using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// The video a file was opened on is gone from the server (its channel was given to someone else while the file was still being
/// encoded): the item is opened again, and what was encoded here goes to its new video.
/// </summary>
public class VideoGoneTests
{
    private const string Failed404 = "video_not_found";

    /// <summary>admin-api and the TUS proxy for many files, each with its video; a removed video answers as the real ones do.</summary>
    private sealed class Site : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _video = new();
        private readonly Dictionary<string, string> _staging = new();
        private readonly Dictionary<string, (string Video, long Length, MemoryStream Data)> _uploads = new();
        private int _next;
        public readonly HashSet<string> Removed = new();
        /// <summary>Every rendition file taken: "&lt;video&gt; &lt;path&gt;"</summary>
        public readonly ConcurrentQueue<string> Files = new();
        public readonly ConcurrentQueue<string> Opened = new();
        public readonly HashSet<string> Uploaded = new();
        /// <summary>The server removes every video it makes, as soon as it is asked for</summary>
        public bool RemovesAll;
        /// <summary>The server opens the same dead video again</summary>
        public bool KeepsDead;
        /// <summary>Called before the server answers a request for a video</summary>
        public Action<string, string>? Before;

        public string VideoOf(string item) { lock (_gate) return _video[item]; }
        public long Received(string video) { lock (_gate) return _uploads.Values.Where(u => u.Video == video).Sum(u => u.Data.Length); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var method = request.Method.Method;
            lock (_gate) return Answer(method, path, body, request);
        }

        private HttpResponseMessage Answer(string method, string path, byte[] body, HttpRequestMessage request)
        {
            static HttpResponseMessage Ok(string json) => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":" + json + "}");
            static HttpResponseMessage Refuse(HttpStatusCode status, string code) => FakeHandler.Json(status, "{\"success\":false,\"code\":\"" + code + "\",\"error\":\"No such video\"}");
            if (path == "/api/admin/import/encoding") return Ok(Ladder.Json);
            if (path.EndsWith("/items", StringComparison.Ordinal))
            {
                var item = "item-" + JsonNode.Parse(body)!["sha256"]!.GetValue<string>()[..12];
                var reused = _video.TryGetValue(item, out var video) && (KeepsDead || !Removed.Contains(video));
                if (!reused) _video[item] = video = "vid-" + ++_next;
                Opened.Enqueue(video!);
                var upload = reused ? _uploads.FirstOrDefault(u => u.Value.Video == video).Key : null;
                var extra = (upload is null ? "" : $",\"tusUploadId\":\"{upload}\"") + (reused ? ",\"reused\":true" : "");
                return Ok("{\"item\":{\"id\":\"" + item + "\",\"batchId\":\"b1\",\"videoId\":\"" + video + "\",\"state\":\"initiated\",\"error\":null},\"upload\":{\"videoId\":\"" + video + "\",\"tusSessionId\":\"sess " + video + "\",\"chunkSize\":1000,\"resumable\":true" + extra + "}}");
            }
            if (path.StartsWith("/api/content/videos/", StringComparison.Ordinal))
            {
                var video = path.Split('/')[^1];
                if (Removed.Contains(video)) return Refuse(HttpStatusCode.NotFound, Failed404);
                var whole = _uploads.Values.Any(u => u.Video == video && u.Data.Length == u.Length);
                return Ok($$"""{"status":"{{(whole ? "processing" : "uploading")}}","isDeleted":false}""");
            }
            if (path.StartsWith("/api/admin/import/items/", StringComparison.Ordinal))
            {
                var parts = path.Split('/');
                var item = parts[5];
                if (path.EndsWith("/uploaded", StringComparison.Ordinal))
                {
                    Uploaded.Add(item);
                    return Ok("{\"item\":{\"id\":\"" + item + "\",\"batchId\":\"b1\",\"videoId\":\"" + _video[item] + "\",\"state\":\"uploaded\",\"error\":null}}");
                }
                if (path.EndsWith("/errors", StringComparison.Ordinal) || path.EndsWith("/failed", StringComparison.Ordinal)) return Ok("{}");
                var video = _video[item];
                Before?.Invoke(path, video);
                if (RemovesAll) Removed.Add(video);
                if (Removed.Contains(video)) return Refuse(HttpStatusCode.NotFound, Failed404);
                if (path.EndsWith("/delivery", StringComparison.Ordinal)) return Ok("{\"takesRenditions\":true,\"staging\":null,\"r2\":null}");
                if (path.EndsWith("/renditions", StringComparison.Ordinal))
                {
                    _staging[video] = (++_next).ToString("x16");
                    return FakeHandler.Json(HttpStatusCode.Created, "{\"success\":true,\"result\":{\"stagingId\":\"" + _staging[video] + "\",\"status\":\"uploading\",\"maxFileBytes\":100,\"partBytes\":100}}");
                }
                if (!_staging.TryGetValue(video, out var staging) || !path.Contains("/renditions/" + staging, StringComparison.Ordinal)) return Refuse(HttpStatusCode.NotFound, "staging_not_found");
                if (method == "PUT")
                {
                    Files.Enqueue(video + " " + path[(path.IndexOf("/files/", StringComparison.Ordinal) + 7)..]);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                if (method == "DELETE") return Ok("{}");
                return Ok($$"""{"stagingId":"{{staging}}","status":"ready"}""");
            }
            if (path == "/api/videos/tus")
            {
                var metadata = request.Headers.GetValues("Upload-Metadata").First().Split(',').Select(p => p.Trim().Split(' ')).ToDictionary(p => p[0], p => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p[1])));
                var video = metadata["videoId"];
                Assert.Equal("sess " + video, metadata["tusSessionId"]);
                Before?.Invoke(path, video);
                if (Removed.Contains(video)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var id = "up" + ++_next;
                _uploads[id] = (video, long.Parse(request.Headers.GetValues("Upload-Length").First()), new MemoryStream());
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = new Uri("/api/videos/tus/" + id, UriKind.Relative);
                return created;
            }
            if (path.StartsWith("/api/videos/tus/", StringComparison.Ordinal) && _uploads.TryGetValue(path.Split('/')[^1], out var up))
            {
                Before?.Invoke(method, up.Video);
                if (Removed.Contains(up.Video)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (method == "PATCH")
                {
                    Assert.Equal(up.Data.Length, long.Parse(request.Headers.GetValues("Upload-Offset").First()));
                    up.Data.Write(body);
                }
                var answer = new HttpResponseMessage(method == "HEAD" ? HttpStatusCode.OK : HttpStatusCode.NoContent);
                answer.Headers.Add("Upload-Offset", up.Data.Length.ToString());
                return answer;
            }
            return Refuse(HttpStatusCode.NotFound, "not_found");
        }
    }

    private static ImportApiClient Api(Site site) => new(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), site);
    private static UploadStep Upload(Site site, string work) => new(Api(site), new TusClient(site), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), work);

    private static List<QueueItem> Items(int count)
    {
        var dir = Temp.Folder();
        for (var i = 0; i < count; i++) Temp.Bytes(dir, $"lesson-{i}.mp4", 2500 + i);
        return FolderScanner.Scan(dir, false, null).Videos.Select(video =>
        {
            var item = QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow);
            item.Sha256 = Temp.Sha(video.Path);
            item.FingerprintHash = new string('c', 64);
            return item;
        }).ToList();
    }

    /// <summary>A file encoded here and opened on the server, with nothing sent.</summary>
    private static async Task<(QueueItem Item, Site Site, string Work)> EncodedAsync()
    {
        var item = Assert.Single(Items(1));
        var (site, work) = (new Site(), Temp.Folder());
        Assert.Equal(StepResult.Done, await EncodeStepTests.Step(Api(site), work, new FakeMedia()).RunAsync(item, new RecordingContext(), default));
        return (item, site, work);
    }

    private static void AssertSent(Site site, QueueItem item, int files)
    {
        var video = site.VideoOf(item.ServerItemId!);
        Assert.Equal(video, item.VideoId);
        Assert.DoesNotContain(video, site.Removed);
        Assert.Equal(item.Video.Size, site.Received(video));
        Assert.Equal(files, site.Files.Where(f => f.StartsWith(video + " ", StringComparison.Ordinal)).Distinct().Count());
        Assert.Contains(item.ServerItemId!, site.Uploaded);
    }

    [Fact]
    public async Task What_was_encoded_here_goes_to_the_new_video_when_the_first_is_gone()
    {
        var (item, site, work) = await EncodedAsync();
        var files = item.Renditions!.Files.Count;
        var first = item.VideoId!;
        site.Removed.Add(first);
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Upload(site, work).RunAsync(item, context, default));
        Assert.NotEqual(first, item.VideoId);
        AssertSent(site, item, files);
        Assert.True(item.Renditions!.Sent);
        Assert.Single(context.Lines, l => l.Code == "video_replaced" && l.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData("/files/")]
    [InlineData("/complete")]
    public async Task A_video_that_goes_while_the_renditions_are_sent_gets_none_of_the_new_ones_state(string when)
    {
        var (item, site, work) = await EncodedAsync();
        var files = item.Renditions!.Files.Count;
        var first = item.VideoId!;
        var puts = 0;
        site.Before = (path, video) => { if (video == first && path.Contains(when, StringComparison.Ordinal) && (when != "/files/" || ++puts == 3)) site.Removed.Add(first); };
        Assert.Equal(StepResult.Done, await Upload(site, work).RunAsync(item, new RecordingContext(), default));
        AssertSent(site, item, files);
    }

    [Theory]
    [InlineData("/api/videos/tus")]
    [InlineData("HEAD")]
    [InlineData("PATCH")]
    public async Task A_video_that_goes_once_the_server_has_the_renditions_is_sent_again_and_encoded_there(string when)
    {
        var (item, site, work) = await EncodedAsync();
        var first = item.VideoId!;
        var seen = 0;
        // PATCH: with a part of the file there already
        site.Before = (path, video) => { if (video == first && path == when && ++seen == (when == "PATCH" ? 2 : 1)) site.Removed.Add(first); };
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Upload(site, work).RunAsync(item, context, default));
        AssertSent(site, item, 0);
        Assert.Null(item.Renditions);
        Assert.Single(context.Lines, l => l.Code == "video_replaced");
        Assert.Equal(StepResult.Skipped, await new CheckStep(Api(site)).RunAsync(item, new RecordingContext(), default));
    }

    [Fact]
    public async Task A_new_video_that_goes_too_is_a_clear_failure_and_never_a_loop()
    {
        var (item, site, work) = await EncodedAsync();
        site.RemovesAll = true;
        var error = await Assert.ThrowsAsync<StepFailedException>(() => Upload(site, work).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(("video_gone", false), (error.Code, error.Retryable));
        Assert.Equal(2, site.Opened.Count);
        Assert.True(Directory.Exists(item.Renditions!.Directory), "the encode stays for Try again");

        site.RemovesAll = false;
        Assert.Equal(StepResult.Done, await Upload(site, work).RunAsync(item, new RecordingContext(), default));
        Assert.True(item.Renditions!.Sent);
    }

    [Fact]
    public async Task A_server_that_opens_the_same_dead_video_again_is_asked_once()
    {
        var (item, site, work) = await EncodedAsync();
        site.Removed.Add(item.VideoId!);
        site.KeepsDead = true;
        var error = await Assert.ThrowsAsync<StepFailedException>(() => Upload(site, work).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("video_gone", error.Code);
        Assert.Equal(2, site.Opened.Count);
    }

    [Fact]
    public async Task The_encode_step_opens_a_file_again_whose_video_went()
    {
        var item = Assert.Single(Items(1));
        var (site, work) = (new Site(), Temp.Folder());
        var step = EncodeStepTests.Step(Api(site), work, new FakeMedia());
        await UploadStep.OpenAsync(Api(site), new Uri("https://videos.api.example"), item, new RecordingContext(), default);
        site.Removed.Add(item.VideoId!);
        Assert.Equal(StepResult.Done, await step.RunAsync(item, new RecordingContext(), default));
        Assert.Equal(site.VideoOf(item.ServerItemId!), item.VideoId);
        // And only once
        site.RemovesAll = true;
        var other = Assert.Single(Items(1));
        Assert.Equal("video_gone", (await Assert.ThrowsAsync<StepFailedException>(() => step.RunAsync(other, new RecordingContext(), default))).Code);
    }

    [Fact]
    public async Task A_step_after_the_upload_says_that_the_video_was_removed()
    {
        var (item, site, _) = await EncodedAsync();
        item.Renditions!.Sent = true;
        site.Removed.Add(item.VideoId!);
        var error = await Assert.ThrowsAsync<ImportApiException>(() => new CheckStep(Api(site)).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("video_removed", ImportQueue.ErrorCode(error));
        Assert.False(ImportQueue.IsRetryable(error));
    }

    [Fact]
    public async Task Retry_all_failed_recovers_every_file_an_older_version_left_stuck()
    {
        var (site, work) = (new Site(), Temp.Folder());
        var items = Items(4);
        var encode = EncodeStepTests.Step(Api(site), work, new FakeMedia());
        foreach (var item in items)
        {
            Assert.Equal(StepResult.Done, await encode.RunAsync(item, new RecordingContext(), default));
            // As the older version saved it: the staging was opened, then the video went, and the step failed for good
            item.Renditions!.StagingId = "00000000000000ff";
            item.Renditions.FirstPassDone = true;
            foreach (var step in item.Steps.Where(s => s.Kind < ImportStepKind.Upload)) step.Status = StepStatus.Done;
            var upload = item.Steps.Single(s => s.Kind == ImportStepKind.Upload);
            (upload.Status, upload.Attempts, upload.LastErrorCode, upload.LastError, upload.Retryable) = (StepStatus.Failed, 1, "server", "No such video (404 video_not_found)", false);
            foreach (var later in item.Steps.Where(s => s.Kind > ImportStepKind.Upload)) later.Status = StepStatus.Skipped;
            site.Removed.Add(item.VideoId!);
        }
        var files = items[0].Renditions!.Files.Count;
        var path = Path.Combine(Temp.Folder(), "queue.json");
        using (var before = new ImportQueue(path, [])) before.Add(items);

        using var queue = new ImportQueue(path, [Upload(site, work)]);
        queue.Start();
        Assert.All(queue.Items, i => Assert.Equal(ItemPhase.Failed, i.Phase));
        Assert.Equal((4, 0), queue.RetryMany(null));
        await Temp.WaitUntil(() => queue.Items.All(i => i.Phase is ItemPhase.Done or ItemPhase.Failed));
        Assert.All(queue.Items, i => Assert.Equal(ItemPhase.Done, i.Phase));
        Assert.All(queue.Items, i => AssertSent(site, i, files));
        Assert.Equal(4, queue.Items.Select(i => i.VideoId).Distinct().Count());
    }
}
