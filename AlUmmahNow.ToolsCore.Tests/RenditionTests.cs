using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>The server's ladder as admin-api serves it (shared-types ENCODE_LADDER).</summary>
internal static class Ladder
{
    public const string Json = """
        {"ladder":{"version":1,"rungs":[{"name":"360p","short":360,"maxrate":800000,"audio":96000},{"name":"480p","short":480,"maxrate":1400000,"audio":128000},{"name":"720p","short":720,"maxrate":2800000,"audio":128000},{"name":"1080p","short":1080,"maxrate":5000000,"audio":128000}],
        "shortSideTolerance":8,"segmentSeconds":6,"gopSeconds":2,
        "video":{"codec":"h264","pixelFormat":"yuv420p","crf":23,"bufsizeFactor":2,"profile":{"high":{"minHeight":720,"minWidth":1280},"otherwise":"main"},"fpsCap":{"aboveFps":31,"fps":30},"scaler":"bicubic","evenDimensions":true},
        "audio":{"codec":"aac","channels":2},
        "colour":{"output":"bt709","range":"tv","version":1,"cubes":{"hlg":"7e848ffd9f28621c3c38736ac96da2533ed0d311dd0d5f950cb4a1526624bd42","pq":"689cea89150f9590ffa0defb4232720875588830873f7bb57e26d56913b01d64"}},
        "hls":{"segmentType":"fmp4"}},
        "prebuiltLimits":{"maxFiles":16000,"maxFileBytes":33554432,"maxTotalBytes":42949672960,"staleAfterMs":172800000}}
        """;

    /// <summary>ENCODE_LADDER v3: 360/720/1080, every rendition one byte-range file and the sound shared.</summary>
    public const string SingleFileJson = """
        {"ladder":{"version":3,"rungs":[{"name":"360p","short":360,"maxrate":800000,"audio":96000},{"name":"720p","short":720,"maxrate":2800000,"audio":128000},{"name":"1080p","short":1080,"maxrate":5000000,"audio":128000}],
        "shortSideTolerance":8,"segmentSeconds":6,"gopSeconds":2,
        "video":{"codec":"h264","pixelFormat":"yuv420p","crf":23,"bufsizeFactor":2,"profile":{"high":{"minHeight":720,"minWidth":1280},"otherwise":"main"},"fpsCap":{"aboveFps":31,"fps":30},"scaler":"bicubic","evenDimensions":true},
        "audio":{"codec":"aac","channels":2},
        "colour":{"output":"bt709","range":"tv","version":1,"cubes":{"hlg":"7e848ffd9f28621c3c38736ac96da2533ed0d311dd0d5f950cb4a1526624bd42","pq":"689cea89150f9590ffa0defb4232720875588830873f7bb57e26d56913b01d64"}},
        "hls":{"segmentType":"fmp4","playlistType":"vod","master":"master.m3u8","rungPlaylist":"index.m3u8","init":"init.mp4","segment":"seg_%05d.m4s","independentSegments":true,
        "singleFile":{"file":"stream.mp4","maxBytes":MAX_BYTES},"sharedAudio":{"rendition":"audio","group":"aud","bitrate":128000}}},
        "prebuiltLimits":{"maxFiles":16000,"maxFileBytes":100,"maxTotalBytes":42949672960,"staleAfterMs":172800000,"maxSingleFileBytes":4294967296,"partBytes":100}}
        """;

    public static string SingleFile(long maxBytes = 4294967296) => SingleFileJson.Replace("MAX_BYTES", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public static EncodingSettings Settings => JsonSerializer.Deserialize<EncodingSettings>(Json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}

public class EncodeLadderTests
{
    private static string Sizes(IReadOnlyList<PlannedRung> rungs) => string.Join(" ", rungs.Select(r => $"{r.Name}:{r.Width}x{r.Height}:{r.Profile}"));

    [Fact]
    public void The_ladder_follows_the_media_containers_rule()
    {
        var ladder = Ladder.Settings.Ladder;
        Assert.Equal("360p:640x360:main 480p:854x480:main 720p:1280x720:high 1080p:1920x1080:high", Sizes(EncodeLadder.For(new SourceInfo(1920, 1080, 0, 30, true, 10), ladder)));
        // A few pixels short is still 1080p, never above the source
        Assert.Equal("1080p:1916x1076:high", Sizes(EncodeLadder.For(new SourceInfo(1916, 1076, 0, 30, true, 10), ladder)).Split(' ')[^1]);
        // A Short is named by its short side; a quarter turn makes coded landscape portrait
        Assert.Equal("360p:360x640:main 480p:480x854:high 720p:720x1280:high", Sizes(EncodeLadder.For(new SourceInfo(720, 1280, 0, 30, false, 10), ladder)));
        Assert.Equal("360p:360x640:main 480p:480x854:high 720p:720x1280:high", Sizes(EncodeLadder.For(new SourceInfo(1280, 720, 90, 30, false, 10), ladder)));
        // Below the lowest rung: one rung at the source's size
        Assert.Equal("360p:320x240:main", Sizes(EncodeLadder.For(new SourceInfo(320, 240, 0, 25, true, 10), ladder)));
        Assert.Equal(1600000, EncodeLadder.For(new SourceInfo(640, 360, 0, 30, true, 10), ladder)[0].Bufsize);
        Assert.Equal(30, EncodeLadder.CappedFps(new SourceInfo(1920, 1080, 0, 59.94, true, 1), ladder));
        Assert.Null(EncodeLadder.CappedFps(new SourceInfo(1920, 1080, 0, 29.97, true, 1), ladder));
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("360p/../x")]
    [InlineData("C:\\x")]
    [InlineData("")]
    public void A_rung_name_that_is_not_like_the_servers_is_refused(string name)
    {
        // Rung names become folder and file names on this computer
        var ladder = Ladder.Settings.Ladder;
        ladder = ladder with { Rungs = ladder.Rungs.Select((r, i) => i == 1 ? r with { Name = name } : r).ToList() };
        var refused = Assert.Throws<LocalEncodeException>(() => EncodeLadder.For(new SourceInfo(1920, 1080, 0, 30, true, 10), ladder));
        Assert.Equal("settings_invalid", refused.Code);
    }

    [Fact]
    public void Picks_libx264_first_then_hardware_then_openh264()
    {
        const string list = """
             V....D libopenh264          OpenH264 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10 (codec h264)
             V....D h264_videotoolbox    VideoToolbox H.264 Encoder (codec h264)
             A....D aac                  AAC (Advanced Audio Coding)
            """;
        Assert.Equal("h264_videotoolbox", H264Encoders.Pick(list));
        Assert.Equal("libx264", H264Encoders.Pick(list + "\n V....D libx264              libx264 H.264\n"));
        Assert.Equal("libopenh264", H264Encoders.Pick(" V....D libopenh264 OpenH264\n"));
        Assert.Null(H264Encoders.Pick(" A....D aac AAC\n"));
    }

    [Fact]
    public void One_decode_writes_every_rung_with_a_keyframe_every_gop_and_no_scene_cuts()
    {
        var info = new SourceInfo(1920, 1080, 0, 59.94, true, 10);
        var settings = Ladder.Settings.Ladder;
        var rungs = EncodeLadder.For(info, settings).Take(2).ToList();
        var args = (List<string>)FfmpegMediaTools.Arguments("/in.mov", info, rungs, new[] { "/w/360p.mp4", "/w/480p.mp4" }, "libx264", settings);
        var text = string.Join(" ", args);
        Assert.Contains("[0:v]split=2[v0][v1];[v0]scale=w=640:h=360:flags=bicubic,format=yuv420p," + SdrPlan.End + "[v0o];[v1]scale=w=854:h=480:flags=bicubic,format=yuv420p," + SdrPlan.End + "[v1o]", text);
        Assert.Equal(2, args.Count(a => a == "expr:gte(t,n_forced*2)"));
        Assert.Contains("-crf:v:0 23 -maxrate:v:0 800000 -bufsize:v:0 1600000 -preset:v:0 veryfast -sc_threshold:v:0 0", text);
        Assert.Contains("-r:v:0 30", text);
        Assert.Contains("-g:v:0 60", text);
        Assert.Contains("-map 0:a:0", text);
        Assert.Contains("-c:a:0 aac -b:a:0 96000 -ac:a:0 2", text);
        Assert.Equal("/w/480p.mp4", args[args.IndexOf("-progress") - 1]);

        var silent = (List<string>)FfmpegMediaTools.Arguments("/in.mov", info with { HasAudio = false, Fps = 25 }, rungs, new[] { "/a", "/b" }, "h264_videotoolbox", settings);
        Assert.DoesNotContain("0:a:0", silent);
        Assert.DoesNotContain("-r:v:0", silent);
        Assert.Contains("-g:v:0", silent);
        Assert.Equal("50", silent[silent.IndexOf("-g:v:0") + 1]);
    }

    [Fact]
    public void Reads_size_rotation_rate_sound_and_duration_from_ffprobe()
    {
        var info = FfmpegMediaTools.ParseProbe("""
            {"streams":[{"codec_type":"video","width":1920,"height":1080,"avg_frame_rate":"30000/1001","side_data_list":[{"rotation":-90}]},{"codec_type":"audio"}],"format":{"duration":"125.5"}}
            """);
        Assert.Equal(new SourceInfo(1920, 1080, -90, 30000 / 1001.0, true, 125.5), info with { Colour = null });
        Assert.Equal("no_video", Assert.Throws<LocalEncodeException>(() => FfmpegMediaTools.ParseProbe("""{"streams":[{"codec_type":"audio"}],"format":{}}""")).Code);
    }
}

/// <summary>ffmpeg for tests: writes a file per rung, or fails as told.</summary>
internal sealed class FakeMedia : IMediaTools
{
    public SourceInfo Info = new(1280, 720, 0, 30, true, 12);
    public Exception? Fail;
    public string? Encoder = "libx264";
    public int Encodes;

    /// <summary>How long what was encoded is, when not as long as the file</summary>
    public double? Encoded;

    /// <summary>What is made, as ffprobe sees it</summary>
    public SourceInfo? Output;

    public readonly ConcurrentQueue<string> Probed = new();

    public Task<SourceInfo> ProbeAsync(string path, CancellationToken ct)
    {
        Probed.Enqueue(path);
        if (Fail is LocalEncodeException { Code: "probe_failed" or "no_video" or "no_media" }) throw Fail;
        return Task.FromResult(Output is { } made && Encodes > 0 ? made : Encoded is { } seconds && Encodes > 0 ? Info with { DurationSeconds = seconds } : Info);
    }

    public Task<string?> PickEncoderAsync(CancellationToken ct) => Task.FromResult(Encoder);

    /// <summary>The rungs of the last encode, as planned</summary>
    public IReadOnlyList<PlannedRung>? EncodedRungs;

    public Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, IProgress<double> progress, CancellationToken ct)
    {
        Encodes++;
        EncodedRungs = rungs;
        if (Fail is not null) throw Fail;
        foreach (var o in outputs) File.WriteAllBytes(o, new byte[64]);
        return Task.CompletedTask;
    }

    /// <summary>Set to fail the sound's extraction (TA-13); otherwise writes a small stand-in WAV.</summary>
    public Exception? AudioFail;
    public int Extracts;

    public Task ExtractAudioAsync(string source, string wavPath, CancellationToken ct)
    {
        Extracts++;
        if (AudioFail is not null) throw AudioFail;
        File.WriteAllBytes(wavPath, new byte[44]);
        return Task.CompletedTask;
    }

    /// <summary>What was packaged: "&lt;mp4&gt; &lt;folder&gt; &lt;track&gt; single|segments"</summary>
    public readonly ConcurrentQueue<string> Packaged = new();

    /// <summary>How large a single-file rendition's stream.mp4 is</summary>
    public long SingleBytes = 250;

    public Task PackageHlsAsync(string mp4, string outputDirectory, HlsTrack track, bool singleFile, int segmentSeconds, CancellationToken ct)
    {
        Packaged.Enqueue($"{Path.GetFileName(mp4)} {Path.GetFileName(outputDirectory)} {track} {(singleFile ? "single" : "segments")}");
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllText(Path.Combine(outputDirectory, "index.m3u8"), "#EXTM3U\n");
        if (singleFile)
        {
            // A pattern, so a part sent from the wrong offset shows
            File.WriteAllBytes(Path.Combine(outputDirectory, "stream.mp4"), Pattern(SingleBytes));
            return Task.CompletedTask;
        }
        File.WriteAllBytes(Path.Combine(outputDirectory, "init.mp4"), new byte[10]);
        File.WriteAllBytes(Path.Combine(outputDirectory, "seg_00000.m4s"), new byte[60]);
        File.WriteAllBytes(Path.Combine(outputDirectory, "seg_00001.m4s"), new byte[50]);
        return Task.CompletedTask;
    }

    public static byte[] Pattern(long length) => Enumerable.Range(0, (int)length).Select(i => (byte)(i % 251)).ToArray();
}

/// <summary>aun-core's packaging for tests: a playlist, an init and two segments per rung.</summary>
internal sealed class FakePackager : IRenditionPackager
{
    public Task PackageAsync(string mp4, string outputDirectory, int segmentSeconds, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllText(Path.Combine(outputDirectory, "index.m3u8"), "#EXTM3U\n");
        File.WriteAllBytes(Path.Combine(outputDirectory, "init.mp4"), new byte[10]);
        File.WriteAllBytes(Path.Combine(outputDirectory, "seg_00001.m4s"), new byte[100]);
        File.WriteAllBytes(Path.Combine(outputDirectory, "seg_00002.m4s"), new byte[90]);
        return Task.CompletedTask;
    }
}

/// <summary>admin-api's renditions and delivery routes over <see cref="FakeServer"/> (open, TUS, uploaded).</summary>
internal sealed class RenditionServer : HttpMessageHandler
{
    private readonly HttpMessageInvoker _inner;
    public readonly FakeServer Inner = new();
    public readonly ConcurrentQueue<string> Order = new();
    public readonly ConcurrentDictionary<string, long> Stored = new();
    public bool TakesRenditions = true;
    public string? R2Status;
    public string? Prebuilt;
    /// <summary>Lose these files the first time (complete then lists them)</summary>
    public HashSet<string> LoseOnce = new();
    public string? StageRefusal;
    public JsonNode? Staged;
    /// <summary>What admin-api's /encoding answers</summary>
    public string Encoding = Ladder.Json;
    /// <summary>Every part PUT: "&lt;file&gt; &lt;part&gt; &lt;bytes&gt;"</summary>
    public readonly ConcurrentQueue<string> Parts = new();
    /// <summary>The bytes of every PUT taken: "&lt;file&gt;#&lt;part&gt;" (0: the whole file)</summary>
    public readonly ConcurrentDictionary<string, byte[]> Bodies = new();
    /// <summary>Answer 503 this many times to a PUT of "&lt;file&gt;#&lt;part&gt;"</summary>
    public readonly ConcurrentDictionary<string, int> FailTimes = new();
    /// <summary>Every PUT tried: "&lt;file&gt;#&lt;part&gt;"</summary>
    public readonly ConcurrentQueue<string> Tried = new();

    public RenditionServer() => _inner = new HttpMessageInvoker(Inner);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var m = request.Method;
        HttpResponseMessage Ok(string result, HttpStatusCode status = HttpStatusCode.OK) => FakeHandler.Json(status, "{\"success\":true,\"result\":" + result + "}");
        if (path == "/api/admin/import/encoding") return Ok(Encoding);
        if (path.EndsWith("/delivery"))
        {
            var r2 = R2Status is null ? "null" : "{\"status\":\"" + R2Status + "\"" + (Prebuilt is null ? "" : ",\"prebuilt\":" + Prebuilt) + "}";
            return Ok("{\"takesRenditions\":" + (TakesRenditions ? "true" : "false") + ",\"staging\":null,\"r2\":" + r2 + "}");
        }
        if (path.EndsWith("/renditions") && m == HttpMethod.Post)
        {
            Order.Enqueue("stage");
            Staged = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (StageRefusal is not null) return FakeHandler.Json(HttpStatusCode.Conflict, "{\"success\":false,\"code\":\"" + StageRefusal + "\",\"error\":\"" + StageRefusal + "\"}");
            return Ok("{\"stagingId\":\"0123456789abcdef\",\"status\":\"uploading\",\"maxFileBytes\":100,\"partBytes\":100}", HttpStatusCode.Created);
        }
        if (path.Contains("/renditions/0123456789abcdef/files/") && m == HttpMethod.Put)
        {
            var file = path[(path.IndexOf("/files/", StringComparison.Ordinal) + 7)..];
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            var bytes = body.LongLength;
            Assert.Equal(request.Content.Headers.ContentLength, bytes);
            var query = request.RequestUri.Query;
            var key = file + "#" + (query.StartsWith("?part=", StringComparison.Ordinal) ? query[6..] : "0");
            Tried.Enqueue(key);
            if (FailTimes.TryGetValue(key, out var fails) && fails > 0)
            {
                FailTimes[key] = fails - 1;
                return FakeHandler.Json(HttpStatusCode.ServiceUnavailable, "{\"success\":false,\"code\":\"busy\",\"error\":\"busy\"}");
            }
            Bodies[key] = body;
            if (query.StartsWith("?part=", StringComparison.Ordinal))
            {
                Parts.Enqueue($"{file} {query[6..]} {bytes}");
                // Whole once its parts add up to what was declared
                if (!LoseOnce.Remove(file)) Stored.AddOrUpdate(file, bytes, (_, before) => before + bytes);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (!LoseOnce.Remove(file)) Stored[file] = bytes;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path.EndsWith("/complete"))
        {
            Order.Enqueue("complete");
            var declared = Staged!["files"]!.AsArray().ToDictionary(f => f!["path"]!.GetValue<string>(), f => f!["bytes"]!.GetValue<long>());
            var missing = declared.Where(p => !Stored.TryGetValue(p.Key, out var stored) || stored != p.Value).Select(p => p.Key).ToList();
            // What is missing goes again from the start
            foreach (var p in missing) Stored.TryRemove(p, out _);
            if (missing.Count > 0) return FakeHandler.Json(HttpStatusCode.Conflict, "{\"success\":false,\"code\":\"files_missing\",\"error\":\"files_missing\",\"missing\":" + JsonSerializer.Serialize(missing) + "}");
            return Ok("{\"stagingId\":\"0123456789abcdef\",\"status\":\"ready\"}");
        }
        if (path == "/api/videos/tus" && m == HttpMethod.Post) Order.Enqueue("tus");
        return await _inner.SendAsync(request, ct);
    }
}

public class EncodeStepTests
{
    private static (QueueItem Item, RenditionServer Server, ImportApiClient Api, string Work) Setup(bool serverEncodes = false)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 2500);
        var scan = FolderScanner.Scan(dir, false, null).Videos[0];
        var item = QueueItem.For(scan, "b1", "ch1", DateTimeOffset.UtcNow, serverEncodes);
        item.Sha256 = Temp.Sha(scan.Path);
        item.FingerprintHash = new string('c', 64);
        var server = new RenditionServer();
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), server);
        return (item, server, api, Temp.Folder());
    }

    private static EncodeStep Step(ImportApiClient api, string work, FakeMedia media, List<Exception>? reported = null) =>
        new(api, new Uri("https://videos.api.example"), media, new FakePackager(), work, "Tools test", (ex, _) => reported?.Add(ex), _ => long.MaxValue);

    [Fact]
    public async Task Encodes_the_servers_rungs_after_opening_the_file_and_keeps_them_for_the_upload()
    {
        var (item, server, api, work) = Setup();
        var context = new RecordingContext();
        var media = new FakeMedia();
        Assert.Equal(StepResult.Done, await Step(api, work, media).RunAsync(item, context, default));

        Assert.Equal(item.Video.Path, Assert.Single(media.Probed, path => path == item.Video.Path));
        Assert.Equal("vid-1", item.VideoId);
        var set = item.Renditions!;
        Assert.Equal(new[] { "360p", "480p", "720p" }, set.Rungs);
        Assert.Equal(12, set.Files.Count);
        Assert.Equal(new[] { "360p/index.m3u8", "360p/init.mp4", "360p/seg_00001.m4s", "360p/seg_00002.m4s" }, set.Files.Take(4).Select(f => f.Path));
        Assert.All(set.Files, f => Assert.True(File.Exists(Path.Combine(set.Directory, f.Path))));
        Assert.Empty(Directory.GetFiles(set.Directory, "*.mp4"));
        Assert.Equal("Tools test, ffmpeg libx264", set.Encoder);
        Assert.Contains(context.Lines, l => l.Code == "encoded");
        Assert.Equal(1, context.LastProgress, 3);
    }

    [Theory]
    [InlineData(11.0, true)]
    [InlineData(10.9, false)]
    public async Task An_encode_that_stopped_before_the_files_end_is_not_sent(double seconds, bool sent)
    {
        var (item, _, api, work) = Setup();
        var context = new RecordingContext();
        Assert.Equal(sent ? StepResult.Done : StepResult.Skipped, await Step(api, work, new FakeMedia { Encoded = seconds }).RunAsync(item, context, default));
        Assert.Equal(sent, item.Renditions is not null);
        Assert.Equal(!sent, context.Lines.Any(l => l.Code == "encode_failed" && l.Text.Contains("10.9 s long", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_server_encodes_when_asked_when_its_target_is_not_r2_or_when_it_already_started()
    {
        var (chosen, _, api1, work1) = Setup(serverEncodes: true);
        var media = new FakeMedia();
        Assert.Equal(StepResult.Skipped, await Step(api1, work1, media).RunAsync(chosen, new RecordingContext(), default));
        Assert.Null(chosen.ServerItemId);

        var (bunny, server, api2, work2) = Setup();
        server.TakesRenditions = false;
        var context = new RecordingContext();
        Assert.Equal(StepResult.Skipped, await Step(api2, work2, media).RunAsync(bunny, context, default));
        Assert.Contains(context.Lines, l => l.Code == "server_encodes_target");

        var (started, server3, api3, work3) = Setup();
        server3.R2Status = "transcoding";
        Assert.Equal(StepResult.Skipped, await Step(api3, work3, media).RunAsync(started, new RecordingContext(), default));
        Assert.Equal(0, media.Encodes);
    }

    [Fact]
    public async Task What_was_made_for_a_file_left_to_the_server_after_all_is_deleted_and_not_sent()
    {
        var (item, server, api, work) = Setup();
        await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default);
        var folder = item.Renditions!.Directory;
        Assert.True(Directory.Exists(folder));
        item.ServerEncodes = true;
        // Whatever it still holds, the upload sends only the file
        var upload = new UploadStep(api, new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), work);
        Assert.Equal(StepResult.Done, await upload.RunAsync(item, new RecordingContext(), default));
        Assert.Null(server.Staged);
        Assert.Equal(StepResult.Skipped, await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default));
        Assert.Null(item.Renditions);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_local_failure_leaves_the_encode_to_the_server_logs_why_and_reports_it()
    {
        var (item, _, api, work) = Setup();
        var reported = new List<Exception>();
        var context = new RecordingContext();
        var media = new FakeMedia { Fail = new LocalEncodeException("ffmpeg_failed", "ffmpeg stopped (libx264): Invalid data") };
        Assert.Equal(StepResult.Skipped, await Step(api, work, media, reported).RunAsync(item, context, default));
        Assert.Null(item.Renditions);
        Assert.Contains(context.Lines, l => l.Code == "encode_failed" && l.Level == LogLevel.Warning);
        Assert.Single(reported);
        Assert.Empty(Directory.GetFileSystemEntries(work));

        var (noEncoder, _, api2, work2) = Setup();
        Assert.Equal(StepResult.Skipped, await Step(api2, work2, new FakeMedia { Encoder = null }).RunAsync(noEncoder, new RecordingContext(), default));
    }

    [Fact]
    public async Task A_file_the_channel_already_has_is_never_encoded()
    {
        var (item, server, api, work) = Setup();
        server.Inner.AlreadyImportedSha = item.Sha256;
        var media = new FakeMedia();
        Assert.Equal(StepResult.AlreadyUploaded, await Step(api, work, media).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(0, media.Encodes);
    }

    [Fact]
    public async Task The_upload_sends_the_renditions_before_the_original_and_resends_only_what_the_server_lost()
    {
        var (item, server, api, work) = Setup();
        await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default);
        var folder = item.Renditions!.Directory;
        server.LoseOnce.Add("480p/seg_00002.m4s");
        var upload = new UploadStep(api, new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), work);
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await upload.RunAsync(item, context, default));

        Assert.Equal(new[] { "stage", "complete", "complete", "tus" }, server.Order);
        Assert.Equal(12, server.Stored.Count);
        Assert.Equal("Tools test, ffmpeg libx264", server.Staged!["encoder"]!.GetValue<string>());
        Assert.True(item.Renditions!.Sent);
        Assert.False(Directory.Exists(folder));
        Assert.Contains(context.Lines, l => l.Code == "renditions_sent");
        Assert.Contains("item-1", server.Inner.Uploaded);
        Assert.Equal(1, context.LastProgress);
    }

    [Fact]
    public async Task Renditions_the_server_no_longer_takes_are_dropped_and_the_original_still_goes()
    {
        var (item, server, api, work) = Setup();
        await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default);
        server.StageRefusal = "too_late";
        var context = new RecordingContext();
        var upload = new UploadStep(api, new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), work);
        Assert.Equal(StepResult.Done, await upload.RunAsync(item, context, default));
        Assert.Null(item.Renditions);
        Assert.Contains(context.Lines, l => l.Code == "renditions_dropped");
        Assert.Contains("tus", server.Order);
    }

    [Fact]
    public async Task The_check_waits_for_the_servers_transcode_then_records_its_verdict()
    {
        var (item, server, api, _) = Setup();
        item.ServerItemId = "item-1";
        item.Renditions = new RenditionSet { Sent = true, SentAt = DateTimeOffset.UtcNow };
        var check = new CheckStep(api);

        server.R2Status = "transcoding";
        var waiting = new RecordingContext();
        Assert.Equal(StepResult.Later, await check.RunAsync(item, waiting, default));
        Assert.Equal(TimeSpan.FromSeconds(20), waiting.LaterDelay);

        server.R2Status = "ready";
        server.Prebuilt = "{\"used\":false,\"reason\":\"keyframes\",\"rung\":\"720p\"}";
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await check.RunAsync(item, context, default));
        Assert.Equal(new RenditionVerdict(false, "keyframes", "720p"), item.Verdict);
        Assert.Contains(context.Lines, l => l.Code == "renditions_rejected" && l.Level == LogLevel.Warning);

        server.Prebuilt = "{\"used\":true}";
        Assert.Equal(StepResult.Done, await check.RunAsync(item, new RecordingContext(), default));
        Assert.True(item.Verdict!.Used);

        Assert.Equal(StepResult.Skipped, await check.RunAsync(QueueItem.For(item.Video, "b1", "ch1", DateTimeOffset.UtcNow), new RecordingContext(), default));
    }
}

/// <summary>The server's own layout (ENCODE_LADDER v3): single-file rungs, video only, and one shared audio rendition.</summary>
public class SingleFileRenditionTests
{
    private static (QueueItem Item, RenditionServer Server, ImportApiClient Api, string Work) Setup(long maxBytes = 4294967296)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 2500);
        var scan = FolderScanner.Scan(dir, false, null).Videos[0];
        var item = QueueItem.For(scan, "b1", "ch1", DateTimeOffset.UtcNow);
        item.Sha256 = Temp.Sha(scan.Path);
        item.FingerprintHash = new string('c', 64);
        var server = new RenditionServer { Encoding = Ladder.SingleFile(maxBytes) };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), server);
        return (item, server, api, Temp.Folder());
    }

    private static EncodeStep Step(ImportApiClient api, string work, FakeMedia media) =>
        new(api, new Uri("https://videos.api.example"), media, new FakePackager(), work, "Tools test", null, _ => long.MaxValue);

    private static EncodingSettings Parse(string json) => JsonSerializer.Deserialize<EncodingSettings>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void Only_a_server_that_says_so_takes_the_single_file_layout()
    {
        var single = Parse(Ladder.SingleFile());
        Assert.True(single.Ladder.SingleFile);
        Assert.Equal(4294967296, single.PrebuiltLimits.MaxSingleFileBytes);
        Assert.Equal(100, single.PrebuiltLimits.PartBytes);
        Assert.False(Ladder.Settings.Ladder.SingleFile);
        // A rendition name that is no plain folder name is not taken
        Assert.False(Parse(Ladder.SingleFile().Replace("\"rendition\":\"audio\"", "\"rendition\":\"../x\"", StringComparison.Ordinal)).Ladder.SingleFile);
    }

    [Fact]
    public void Packages_by_stream_copy_one_byte_range_file_or_init_and_segments()
    {
        var single = string.Join(" ", FfmpegMediaTools.PackageArguments("/w/720p.mp4", "/w/720p", HlsTrack.Video, true, 6));
        Assert.Equal("-nostdin -y -v error -i /w/720p.mp4 -map 0:v:0 -c copy -f hls -hls_time 6 -hls_playlist_type vod -hls_segment_type fmp4 -hls_flags single_file+independent_segments -hls_segment_filename " + Path.Combine("/w/720p", "stream.mp4") + " -progress pipe:1 -nostats " + Path.Combine("/w/720p", "index.m3u8"), single);
        var audio = FfmpegMediaTools.PackageArguments("/w/720p.mp4", "/w/audio", HlsTrack.Audio, false, 6);
        Assert.Equal("0:a:0", audio[audio.ToList().IndexOf("-map") + 1]);
        Assert.Contains("-hls_fmp4_init_filename", audio);
        Assert.Equal(Path.Combine("/w/audio", "seg_%05d.m4s"), audio[audio.ToList().IndexOf("-hls_segment_filename") + 1]);
        Assert.DoesNotContain("single_file+independent_segments", audio);
    }

    [Fact]
    public void A_single_file_playlist_must_cover_its_file_from_start_to_end()
    {
        const string ok = "#EXTM3U\n#EXT-X-MAP:URI=\"stream.mp4\",BYTERANGE=\"862@0\"\n#EXTINF:6.000000,\n#EXT-X-BYTERANGE:201202@862\nstream.mp4\n#EXTINF:2.000000,\n#EXT-X-BYTERANGE:71484@202064\nstream.mp4\n#EXT-X-ENDLIST\n";
        Assert.Null(HlsLayout.ByteRangeProblem(ok, 273548));
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok, 273549));
        // The offset may be left out: right after the one before
        Assert.Null(HlsLayout.ByteRangeProblem(ok.Replace("71484@202064", "71484", StringComparison.Ordinal), 273548));
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace("71484@202064", "71484@202065", StringComparison.Ordinal), 273549));
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace("862@0", "862@1", StringComparison.Ordinal), 273548));
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace(",BYTERANGE=\"862@0\"", "", StringComparison.Ordinal), 273548));
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace("\nstream.mp4\n#EXT-X-ENDLIST", "\nother.mp4\n#EXT-X-ENDLIST", StringComparison.Ordinal), 273548));
        Assert.NotNull(HlsLayout.ByteRangeProblem("#EXTM3U\n#EXT-X-ENDLIST\n", 0));
        // The first segment has no segment before it to follow: its offset must be there
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace("201202@862", "201202", StringComparison.Ordinal), 273548));
        // The init is in the same file
        Assert.NotNull(HlsLayout.ByteRangeProblem(ok.Replace("URI=\"stream.mp4\"", "URI=\"init.mp4\"", StringComparison.Ordinal), 273548));
    }

    [Fact]
    public void Only_the_top_rung_carries_the_sound_at_the_shared_rate_and_the_others_are_video_only()
    {
        var settings = Parse(Ladder.SingleFile());
        var info = new SourceInfo(1920, 1080, 0, 30, true, 10);
        var rungs = EncodeStep.SharedAudioRungs(EncodeLadder.For(info, settings.Ladder), settings.Ladder);
        Assert.Equal(new[] { 0, 0, 128_000 }, rungs.Select(r => r.Audio));
        var args = FfmpegMediaTools.Arguments("/in.mov", info, rungs, new[] { "/w/360p.mp4", "/w/720p.mp4", "/w/1080p.mp4" }, "libx264", settings.Ladder).ToList();
        Assert.Equal(1, args.Count(a => a == "0:a:0"));
        Assert.Equal("128000", args[args.IndexOf("-b:a:0") + 1]);
        // The sound is mapped for the last output only
        Assert.True(args.IndexOf("0:a:0") > args.IndexOf("/w/720p.mp4"));
        // A lower rung without sound is whole; the top one must have it
        var made = info with { HasAudio = false };
        Assert.Null(info.Missing(made, sound: false));
        Assert.NotNull(info.Missing(made));
    }

    [Fact]
    public async Task A_server_without_part_uploads_gets_the_older_layout_with_the_sound_in_every_rung()
    {
        var (item, server, api, work) = Setup();
        server.Encoding = Ladder.SingleFile().Replace(",\"maxSingleFileBytes\":4294967296,\"partBytes\":100", "", StringComparison.Ordinal);
        Assert.False(EncodeStep.UsesSingleFile(Parse(server.Encoding)));
        var media = new FakeMedia();
        Assert.Equal(StepResult.Done, await Step(api, work, media).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(new[] { "360p", "720p" }, item.Renditions!.Rungs);
        Assert.Empty(media.Packaged);
        Assert.All(media.EncodedRungs!, r => Assert.True(r.Audio > 0));
        Assert.Equal(0, item.Renditions.PartBytes);
    }

    [Fact]
    public async Task Every_rung_is_one_video_only_file_and_the_sound_is_packaged_once_from_the_top_rung()
    {
        var (item, _, api, work) = Setup();
        var media = new FakeMedia();
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Step(api, work, media).RunAsync(item, context, default));

        var set = item.Renditions!;
        Assert.Equal(new[] { "360p", "720p", "audio" }, set.Rungs);
        Assert.Equal(new[] { "720p.mp4 audio Audio single", "360p.mp4 360p Video single", "720p.mp4 720p Video single" }, media.Packaged);
        Assert.Equal(new[] { "360p/index.m3u8", "360p/stream.mp4", "720p/index.m3u8", "720p/stream.mp4", "audio/index.m3u8", "audio/stream.mp4" }, set.Files.Select(f => f.Path));
        // Each stream.mp4 is above one PUT (100 bytes here) and goes in parts
        Assert.Equal(100, set.MaxFileBytes);
        Assert.Equal(100, set.PartBytes);
        Assert.Equal(3, set.Parts(250));
        Assert.Equal(1, set.Parts(100));
        Assert.Empty(Directory.GetFiles(set.Directory, "*.mp4"));
        Assert.Equal(1, context.LastProgress, 3);
        // Encoded with the sound in the top rung only, at the shared rate
        Assert.Equal(new[] { 0, 128_000 }, media.EncodedRungs!.Select(r => r.Audio));
        // The log counts the rungs, not the audio rendition
        Assert.Contains(context.Lines, l => l.Code == "encoded" && l.Text.StartsWith("Encoded 2 rungs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_silent_source_has_no_audio_rendition()
    {
        var (item, _, api, work) = Setup();
        var media = new FakeMedia { Info = new SourceInfo(1280, 720, 0, 30, false, 12) };
        Assert.Equal(StepResult.Done, await Step(api, work, media).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(new[] { "360p", "720p" }, item.Renditions!.Rungs);
        Assert.DoesNotContain(media.Packaged, p => p.Contains("Audio", StringComparison.Ordinal));
    }

    /// <summary>Encoded, staged and ready to send, with a sender that does not wait between tries.</summary>
    private static async Task<(QueueItem Item, RenditionServer Server, RenditionSender Sender)> EncodedAsync()
    {
        var (item, server, api, work) = Setup();
        await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default);
        // The file is opened on the server before the renditions go (UploadStep does that first)
        item.ServerItemId ??= "item1";
        return (item, server, new RenditionSender(api, work) { RetryPause = TimeSpan.Zero });
    }

    [Fact]
    public async Task Every_part_carries_its_own_bytes_and_they_join_back_into_the_file_exactly()
    {
        var (item, server, sender) = await EncodedAsync();
        await sender.SendAsync(item, new RecordingContext(), new Progress<double>(), default);
        Assert.True(item.Renditions!.Sent);
        foreach (var rung in new[] { "360p", "720p", "audio" })
        {
            var file = rung + "/stream.mp4";
            var joined = Enumerable.Range(1, 3).SelectMany(n => server.Bodies[file + "#" + n]).ToArray();
            Assert.Equal(FakeMedia.Pattern(250), joined);
        }
    }

    [Fact]
    public async Task A_part_the_server_could_not_take_is_tried_again_from_its_own_offset()
    {
        var (item, server, sender) = await EncodedAsync();
        server.FailTimes["720p/stream.mp4#2"] = 2;
        await sender.SendAsync(item, new RecordingContext(), new Progress<double>(), default);
        Assert.True(item.Renditions!.Sent);
        Assert.Equal(3, server.Tried.Count(t => t == "720p/stream.mp4#2"));
        Assert.Equal(FakeMedia.Pattern(250)[100..200], server.Bodies["720p/stream.mp4#2"]);
        // Only that part went again
        Assert.Equal(1, server.Tried.Count(t => t == "720p/stream.mp4#1"));
    }

    [Fact]
    public async Task After_a_stop_the_parts_the_server_took_are_not_sent_again()
    {
        var (item, server, sender) = await EncodedAsync();
        server.FailTimes["720p/stream.mp4#3"] = RenditionSender.Attempts;
        var context = new RecordingContext();
        await Assert.ThrowsAsync<ImportApiException>(() => sender.SendAsync(item, context, new Progress<double>(), default));
        var set = item.Renditions!;
        Assert.False(set.Sent);
        var taken = set.SentParts.ToList();
        Assert.NotEmpty(taken);
        Assert.DoesNotContain("720p/stream.mp4#3", taken);
        Assert.True(context.Saves > 0);

        // Started again (the queue kept the set): what was taken is not sent again, and the file is whole on the server
        var before = server.Tried.Count;
        await sender.SendAsync(item, new RecordingContext(), new Progress<double>(), default);
        Assert.True(set.Sent);
        var again = server.Tried.Skip(before).ToList();
        Assert.Contains("720p/stream.mp4#3", again);
        // 360p's parts went long before the failure: taken, and not sent again
        Assert.Contains("360p/stream.mp4#3", taken);
        Assert.DoesNotContain(again, t => t.StartsWith("360p/stream.mp4#", StringComparison.Ordinal));
        Assert.Equal(250, server.Stored["720p/stream.mp4"]);
        Assert.Equal(FakeMedia.Pattern(250), Enumerable.Range(1, 3).SelectMany(n => server.Bodies["720p/stream.mp4#" + n]).ToArray());
    }

    [Fact]
    public async Task A_set_encoded_before_parts_existed_still_sends_every_file_whole()
    {
        var (item, server, api, work) = Setup();
        // The older layout, encoded before an update: saved without MaxFileBytes, PartBytes or SentParts
        var dir = Path.Combine(work, item.Id);
        Directory.CreateDirectory(Path.Combine(dir, "360p"));
        var files = new[] { ("360p/index.m3u8", 8), ("360p/init.mp4", 10), ("360p/seg_00001.m4s", 60), ("360p/seg_00002.m4s", 50) };
        foreach (var (path, bytes) in files) File.WriteAllBytes(Path.Combine(dir, path), FakeMedia.Pattern(bytes));
        // As the queue saved it (QueueStore: web defaults)
        var json = "{\"directory\":" + JsonSerializer.Serialize(dir) + ",\"rungs\":[\"360p\"],\"files\":[" + string.Join(",", files.Select(f => "{\"path\":\"" + f.Item1 + "\",\"bytes\":" + f.Item2 + "}")) + "],\"bytes\":128,\"encoder\":\"old\",\"firstPassDone\":false}";
        var set = JsonSerializer.Deserialize<RenditionSet>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Empty(set.SentParts);
        Assert.Equal(1, set.Parts(60));
        item.Renditions = set;
        item.ServerItemId = "item1";
        await new RenditionSender(api, work) { RetryPause = TimeSpan.Zero }.SendAsync(item, new RecordingContext(), new Progress<double>(), default);
        Assert.True(set.Sent);
        Assert.Empty(server.Parts);
        Assert.Equal(files.Select(f => f.Item1 + "#0").Order(), server.Tried.Order());
        Assert.Equal(FakeMedia.Pattern(60), server.Bodies["360p/seg_00001.m4s#0"]);
    }

    [Fact]
    public async Task A_rendition_above_one_stored_object_is_packaged_as_segments_instead()
    {
        var (item, _, api, work) = Setup(maxBytes: 200);
        var media = new FakeMedia();
        Assert.Equal(StepResult.Done, await Step(api, work, media).RunAsync(item, new RecordingContext(), default));
        Assert.Contains("360p.mp4 360p Video segments", media.Packaged);
        var set = item.Renditions!;
        Assert.Equal(new[] { "360p/index.m3u8", "360p/init.mp4", "360p/seg_00000.m4s", "360p/seg_00001.m4s" }, set.Files.Where(f => f.Path.StartsWith("360p/", StringComparison.Ordinal)).Select(f => f.Path));
        Assert.False(File.Exists(Path.Combine(set.Directory, "360p", "stream.mp4")));
    }

    [Fact]
    public async Task A_file_above_one_put_is_sent_in_parts_and_sent_again_whole_when_the_server_lost_it()
    {
        var (item, server, api, work) = Setup();
        await Step(api, work, new FakeMedia()).RunAsync(item, new RecordingContext(), default);
        // Its second part is lost: complete lists the file, and all of its parts go again
        server.LoseOnce.Add("720p/stream.mp4");
        var upload = new UploadStep(api, new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"), work);
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await upload.RunAsync(item, context, default));

        Assert.Equal(new[] { "stage", "complete", "complete", "tus" }, server.Order);
        Assert.Equal(new[] { "audio", "360p", "720p" }.Order(), server.Staged!["rungs"]!.AsArray().Select(r => r!.GetValue<string>()).Order());
        var parts = server.Parts.ToList();
        Assert.Equal(3 * 3 + 3, parts.Count);
        Assert.Equal(new[] { "360p/stream.mp4 1 100", "360p/stream.mp4 2 100", "360p/stream.mp4 3 50" }, parts.Where(p => p.StartsWith("360p/", StringComparison.Ordinal)).Order());
        // Playlists are small and go in one PUT
        Assert.DoesNotContain(parts, p => p.Contains("index.m3u8", StringComparison.Ordinal));
        Assert.Equal(250, server.Stored["720p/stream.mp4"]);
        Assert.True(item.Renditions!.Sent);
        Assert.Equal(1, context.LastProgress);
    }
}

public class QueueWaitingTests
{
    [Fact]
    public async Task A_step_waiting_on_the_server_holds_no_slot_counts_no_attempt_and_logs_once()
    {
        var runs = 0;
        var check = new ScriptedStep(ImportStepKind.Check, (_, ctx, _) =>
        {
            if (++runs < 3)
            {
                ctx.Later(TimeSpan.Zero);
                return Task.FromResult(StepResult.Later);
            }
            return Task.FromResult(StepResult.Done);
        });
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), ImportQueueTests.All(check));
        var item = QueueItem.For(new ScannedVideo("/x/a.mp4", 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = "a" }, Array.Empty<ScanNote>()), "b1", "ch1", DateTimeOffset.UtcNow);
        queue.Add(new[] { item });
        await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return queue.Items[0].Phase == ItemPhase.Done;
        });
        Assert.Equal(3, runs);
        Assert.Equal(1, queue.Items[0].Steps.Single(s => s.Kind == ImportStepKind.Check).Attempts);
        Assert.Single(queue.LogLines(item.Id), l => l.Code == "server_working");
        Assert.Single(queue.LogLines(item.Id), l => l.Code == "started" && l.Args![0] == "Check");
    }

    [Fact]
    public void A_queue_saved_before_the_encode_and_check_steps_loads_with_them_as_nothing_to_do()
    {
        var path = Path.Combine(Temp.Folder(), "queue.json");
        File.WriteAllText(path, """
            {"settings":{"parallel":{"Hash":2,"Upload":3,"Attach":2},"maxAttempts":6},"items":[{"id":"i1","batchId":"b1","channelId":"ch1",
            "video":{"path":"/x/a.mp4","size":10,"lastModifiedMs":0,"mimeType":"video/mp4","captions":[],"metadata":{"fallbackTitle":"a"},"notes":[]},
            "steps":[{"kind":"Hash","status":"Done"},{"kind":"Upload","status":"Pending"},{"kind":"Attach","status":"Pending"}],"log":[]}]}
            """);
        using var queue = new ImportQueue(path, Array.Empty<IImportStep>());
        var item = Assert.Single(queue.Items);
        Assert.Equal(Enum.GetValues<ImportStepKind>().Where(kind => kind != ImportStepKind.Dub), item.Steps.Select(s => s.Kind));
        Assert.Equal(StepStatus.Skipped, item.Steps.Single(s => s.Kind == ImportStepKind.Encode).Status);
        Assert.Equal(StepStatus.Skipped, item.Steps.Single(s => s.Kind == ImportStepKind.Check).Status);
        Assert.Equal(ImportStepKind.Upload, item.CurrentStep!.Kind);
        Assert.Equal(1, queue.Settings.ParallelFor(ImportStepKind.Encode));
    }
}
