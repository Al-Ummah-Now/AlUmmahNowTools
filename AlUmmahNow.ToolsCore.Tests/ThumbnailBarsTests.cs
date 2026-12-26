using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Sources;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class ThumbnailBarsTests
{
    private const string Refusal = "The thumbnail must have the video's shape (1920x1080); this image is 640x480. Crop it to the video's shape first.";
    private static readonly string Refused = JsonSerializer.Serialize(new { success = false, code = "thumbnail_shape", error = Refusal });

    /// <summary>A picture (bright, or a night scene) with bars of this many pixels left and right, and above and below.</summary>
    private static byte[] Picture(int width, int height, int side = 0, int top = 0, bool dark = false, int noise = 0, int black = 0, int quality = 80,
        SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        var random = new Random(7);
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var bar = x < side || x >= width - side || y < top || y >= height - top;
                int value = bar ? black + random.Next(noise + 1)
                    // Night: black at the edges, a lamp in the middle, and a camera's noise
                    : dark ? random.Next(9) + (int)Math.Max(0, 190 - Math.Sqrt(Math.Pow(x - width / 2.0, 2) + Math.Pow(y - height / 2.0, 2)) * 1.4)
                    : 70 + (x * 5 + y * 3) % 150;
                var v = (byte)Math.Clamp(value, 0, 255);
                bitmap.SetPixel(x, y, new SKColor(v, bar ? v : (byte)(v * 3 / 4), bar ? v : (byte)(v / 2)));
            }
        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }

    [Theory]
    // YouTube's sddefault and hqdefault
    [InlineData(640, 480, 0, 60, 1920, 1080, 0, 0, 80)]
    [InlineData(480, 360, 0, 45, 1280, 720, 0, 0, 80)]
    // Noise in the bars, bars of video black, and a heavily compressed picture
    [InlineData(640, 480, 0, 60, 1920, 1080, 8, 0, 80)]
    [InlineData(640, 480, 0, 60, 1920, 1080, 2, 15, 80)]
    [InlineData(480, 360, 0, 45, 1920, 1080, 4, 0, 25)]
    // Bars at the sides: a 4:3 video, and a Short
    [InlineData(1280, 720, 160, 0, 640, 480, 3, 0, 80)]
    [InlineData(1280, 720, 437, 0, 1080, 1920, 3, 0, 80)]
    [InlineData(480, 360, 139, 0, 1080, 1920, 0, 0, 60)]
    public void Only_the_bars_are_cut(int width, int height, int side, int top, int videoWidth, int videoHeight, int noise, int black, int quality)
    {
        var cut = ThumbnailBars.Cut(Picture(width, height, side, top, noise: noise, black: black, quality: quality), (videoWidth, videoHeight));
        Assert.NotNull(cut);
        var (bytes, mimeType, cutWidth, cutHeight) = cut.Value;
        Assert.Equal("image/jpeg", mimeType);
        Assert.Equal((cutWidth, cutHeight), ThumbnailBars.Size(bytes));
        Assert.True(ThumbnailBars.SameShape((cutWidth, cutHeight), (videoWidth, videoHeight)));
        // None of the picture is lost, nothing is stretched, and at most a thin line of a bar stays
        Assert.InRange(cutWidth, width - 2 * side, width - 2 * side + 4);
        Assert.InRange(cutHeight, height - 2 * top, height - 2 * top + 4);
        using var shown = SKBitmap.Decode(bytes);
        var corner = shown.GetPixel(cutWidth - 5, cutHeight - 5);
        Assert.True(corner.Red > 50, $"the picture reaches the corner: {corner}");
    }

    [Fact]
    public void A_dark_picture_between_bars_loses_only_the_bars()
    {
        var cut = ThumbnailBars.Cut(Picture(640, 480, top: 60, dark: true, quality: 95), (1920, 1080));
        if (cut is { } made) Assert.InRange(made.Height, 360, 364);
    }

    public static TheoryData<string, byte[], int, int> LeftAlone() => new()
    {
        { "a dark picture without bars", Picture(640, 480, dark: true), 1920, 1080 },
        { "a dark picture without bars, compressed hard", Picture(640, 480, dark: true, quality: 20), 1920, 1080 },
        { "a bright picture without bars", Picture(640, 480), 1920, 1080 },
        { "bars too narrow for the video's shape", Picture(640, 480, top: 25), 1920, 1080 },
        { "bars wider than the video's shape: the video's own", Picture(640, 480, top: 110), 1920, 1080 },
        { "all black", Picture(640, 480, top: 240), 1920, 1080 },
        { "bars above and below, for a Short", Picture(640, 480, top: 60), 1080, 1920 },
        { "grey bars", Picture(640, 480, top: 60, black: 60), 1920, 1080 },
        { "no picture", "image"u8.ToArray(), 1920, 1080 },
        { "a picture cut short", Picture(640, 480, top: 60)[..4000], 1920, 1080 },
    };

    [Theory]
    [MemberData(nameof(LeftAlone))]
    public void Nothing_is_cut_when_it_is_not_certain(string what, byte[] picture, int width, int height) =>
        Assert.True(ThumbnailBars.Cut(picture, (width, height)) is null, what);

    [Fact]
    public void A_bar_at_one_edge_alone_is_the_picture()
    {
        using var bitmap = SKBitmap.Decode(Picture(640, 480));
        using (var canvas = new SKCanvas(bitmap)) canvas.DrawRect(0, 0, 640, 60, new SKPaint { Color = SKColors.Black });
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        Assert.Null(ThumbnailBars.Cut(data.ToArray(), (1920, 1080)));
    }

    [Fact]
    public void A_png_stays_a_png()
    {
        var cut = ThumbnailBars.Cut(Picture(640, 480, top: 60, format: SKEncodedImageFormat.Png), (1920, 1080));
        Assert.Equal(("image/png", 640, 360), (cut!.Value.MimeType, cut.Value.Width, cut.Value.Height));
    }

    private static (QueueItem Item, string Path, byte[] Picture) Existing(byte[] picture)
    {
        var dir = Temp.Folder();
        var file = Temp.Bytes(dir, "lesson.mp4", 100);
        var path = Path.Combine(dir, "lesson.jpg");
        File.WriteAllBytes(path, picture);
        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos) with { ThumbnailPath = path };
        Assert.Equal(file, video.Path);
        var item = QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow);
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        foreach (var step in item.Steps) step.Status = StepStatus.Skipped;
        item.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail).Status = StepStatus.Pending;
        return (item, path, picture);
    }

    private static ImportApiClient Api(FakeServer server) => new(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);

    private static byte[] Sent(FakeServer server) =>
        Convert.FromBase64String(JsonNode.Parse(server.Calls.Last(c => c.Path.EndsWith("/existing-sidecar")).Body)!["thumbnail"]!["data"]!.GetValue<string>());

    [Theory]
    [InlineData(1920, 1080, 0, true)]
    // A phone's file, turned a quarter: shown upright, the bars are not where a Short's would be
    [InlineData(1920, 1080, 90, false)]
    // A 4:3 video: the picture has its shape, bars or not
    [InlineData(640, 480, 0, null)]
    public async Task The_picture_is_made_to_fit_the_video_as_it_is_shown(int width, int height, int rotation, bool? cut)
    {
        var (item, path, picture) = Existing(Picture(640, 480, top: 60));
        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, "added") };
        var context = new RecordingContext();
        var step = new ExistingSidecarStep(Api(server), ImportStepKind.ExistingThumbnail, media: new FakeMedia { Info = new(width, height, rotation, 30, true, 12) });
        Assert.Equal(StepResult.Done, await step.RunAsync(item, context, default));
        var state = item.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail);
        Assert.Equal(picture, File.ReadAllBytes(path));
        Assert.Equal(cut == true, context.Entries.Any(e => e.Code == "thumbnail_bars_cut" && e.Text.Contains("640x480 is now 640x36", StringComparison.Ordinal)));
        if (cut == false)
        {
            Assert.Equal("other_shape", state.SidecarOutcome);
            Assert.Empty(server.Calls);
            Assert.Contains(context.Entries, e => e.Level == LogLevel.Warning && e.Code == "sidecar_thumbnail_outcome" && e.Args is ["other_shape"]);
            return;
        }
        Assert.Equal("added", state.SidecarOutcome);
        if (cut is null) Assert.Equal(picture, Sent(server));
        else Assert.True(ThumbnailBars.SameShape(ThumbnailBars.Size(Sent(server))!.Value, (1920, 1080)));
    }

    [Theory]
    [InlineData(60, "added", 2)]
    [InlineData(0, "other_shape", 1)]
    public async Task Without_ffprobe_the_servers_refusal_says_the_videos_shape(int top, string outcome, int calls)
    {
        var (item, _, _) = Existing(Picture(640, 480, top: top));
        var asked = 0;
        var server = new FakeServer { ExistingSidecar = _ => ++asked == 1 ? (HttpStatusCode.UnprocessableEntity, Refused) : (HttpStatusCode.OK, "added") };
        Assert.Equal(StepResult.Done, await new ExistingSidecarStep(Api(server), ImportStepKind.ExistingThumbnail).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(outcome, item.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail).SidecarOutcome);
        Assert.Equal(calls, server.Calls.Count);
    }

    [Fact]
    public async Task A_server_that_goes_on_refusing_is_asked_twice_at_most_and_the_video_is_not_failed()
    {
        var (item, _, _) = Existing(Picture(640, 480, top: 60));
        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.UnprocessableEntity, Refused) };
        var sink = new RecordingSink();
        using var queue = new ImportQueue(Path.Combine(Temp.Folder(), "queue.json"), [new ExistingSidecarStep(Api(server), ImportStepKind.ExistingThumbnail)], sink);
        queue.Add([item]);
        queue.Start();
        await Temp.WaitUntil(() => item.Phase == ItemPhase.Done, 20_000);
        Assert.Equal(2, server.Calls.Count);
        Assert.True(item.ThumbnailLeftOut);
        Assert.False(item.IsFailedRetryCandidate);
        Assert.DoesNotContain(queue.LogLines(item.Id), l => l.Code == "failed" || l.Text.Contains("422", StringComparison.Ordinal));
        await queue.StopAsync();
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(0, false)]
    public async Task A_new_uploads_picture_is_made_to_fit_or_left_out_with_a_warning(int top, bool sent)
    {
        var (item, _, _) = Existing(Picture(640, 480, top: top));
        var context = new RecordingContext();
        var step = new StepState { Kind = ImportStepKind.Attach };
        var payload = await AttachStep.BuildAsync(item.Video, SourceAccess.Default, context, default, media: new FakeMedia { Info = new(1920, 1080, 0, 30, true, 12) }, step: step);
        Assert.Equal(sent, payload.Thumbnail is not null);
        Assert.Equal(sent ? null : "other_shape", step.SidecarOutcome);
        Assert.Equal(sent, context.Entries.Any(e => e.Code == "thumbnail_bars_cut"));
        Assert.Equal(!sent, context.Entries.Any(e => e.Level == LogLevel.Warning && e.Args is ["other_shape"]));
    }

    [Fact]
    public async Task Rows_saved_as_failed_for_the_shape_read_as_uploaded_at_once_and_only_their_pictures_go_again()
    {
        var folder = Temp.Folder();
        var path = Path.Combine(folder, "queue.json");
        var (barred, _, _) = Existing(Picture(640, 480, top: 60));
        var (other, _, _) = Existing(Picture(640, 480));
        var (caption, _, _) = Existing(Picture(640, 480, top: 60));
        using (var old = new ImportQueue(path, []))
        {
            foreach (var item in new[] { barred, other, caption })
            {
                var step = item.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail);
                (step.Status, step.Attempts, step.LastErrorCode, step.LastError, step.Retryable) = (StepStatus.Failed, 1, "server", Refusal + " (422 thumbnail_shape)", false);
            }
            var captions = caption.Steps.Single(s => s.Kind == ImportStepKind.ExistingCaption);
            (captions.Status, captions.Attempts, captions.LastErrorCode, captions.LastError, captions.Retryable) = (StepStatus.Failed, 3, "admin_unreachable", "x", true);
            Assert.Equal(ItemPhase.Failed, barred.Phase);
            old.Add([barred, other, caption]);
        }

        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, "added") };
        var steps = new IImportStep[] { new ExistingSidecarStep(Api(server), ImportStepKind.ExistingThumbnail, media: new FakeMedia { Info = new(1920, 1080, 0, 30, true, 12) }) };
        using var queue = new ImportQueue(path, steps);
        (barred, other, caption) = (queue.Find(barred.Id)!, queue.Find(other.Id)!, queue.Find(caption.Id)!);
        Assert.Equal([ItemPhase.Done, ItemPhase.Done, ItemPhase.Failed], new[] { barred.Phase, other.Phase, caption.Phase });
        Assert.All(new[] { barred, other, caption }, i => Assert.True(i.ThumbnailLeftOut && i.CanResendThumbnail && i.ThumbnailNotTriedCut));
        // What is still failed is the captions', and Retry is about them
        Assert.Equal(ImportStepKind.ExistingCaption, caption.CurrentStep!.Kind);
        Assert.False(barred.IsFailedRetryCandidate || other.IsFailedRetryCandidate);
        // Opened once more, nothing is said twice
        using (var again = new ImportQueue(path, steps))
            Assert.Single(again.LogLines(barred.Id), l => l.Code == "sidecar_thumbnail_outcome");

        Assert.Equal(3, queue.ResendThumbnails(null));
        await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return barred.Phase == ItemPhase.Done && other.Phase == ItemPhase.Done && caption.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail).Status == StepStatus.Done;
        }, 20_000);
        Assert.False(barred.ThumbnailLeftOut);
        Assert.True(other.ThumbnailLeftOut);
        Assert.Equal(ItemPhase.Failed, caption.Phase);
        Assert.Equal(2, server.Calls.Count);
        Assert.All(server.Calls, c => Assert.EndsWith("/existing-sidecar", c.Path));
        // Tried with this app: no longer among those to send again together, but still by its row
        Assert.Equal(0, queue.ResendThumbnails(null));
        Assert.True(other.CanResendThumbnail);
        Assert.Equal(1, queue.ResendThumbnails([other.Id]));
    }

    [Theory]
    [InlineData(60, "added")]
    // No bars to cut: its picture is left out for good, and the row may go
    [InlineData(0, "other_shape")]
    public async Task Clear_finished_keeps_a_row_until_its_refused_picture_was_sent_once_more(int top, string outcome)
    {
        var path = Path.Combine(Temp.Folder(), "queue.json");
        var (refused, _, _) = Existing(Picture(640, 480, top: top));
        var (finished, _, _) = Existing(Picture(640, 480));
        finished.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail).Status = StepStatus.Done;
        using (var old = new ImportQueue(path, []))
        {
            var step = refused.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail);
            (step.Status, step.Attempts, step.LastErrorCode, step.LastError, step.Retryable) = (StepStatus.Failed, 1, "server", Refusal + " (422 thumbnail_shape)", false);
            old.Add([refused, finished]);
        }

        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, "added") };
        using var queue = new ImportQueue(path, [new ExistingSidecarStep(Api(server), ImportStepKind.ExistingThumbnail, media: new FakeMedia { Info = new(1920, 1080, 0, 30, true, 12) })]);
        refused = queue.Find(refused.Id)!;
        Assert.Equal(ItemPhase.Done, refused.Phase);
        Assert.False(refused.Clearable);
        Assert.Equal(1, queue.ClearDone());
        Assert.Same(refused, Assert.Single(queue.Items));
        Assert.Equal(0, queue.ClearDone());

        Assert.Equal(1, queue.ResendThumbnails(null));
        await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return refused.Phase == ItemPhase.Done;
        }, 20_000);
        Assert.Equal(outcome, refused.Steps.Single(s => s.Kind == ImportStepKind.ExistingThumbnail).SidecarOutcome);
        // The picture alone went, if anything did: no upload
        Assert.All(server.Calls, c => Assert.EndsWith("/existing-sidecar", c.Path));
        Assert.Equal(top > 0 ? 1 : 0, server.Calls.Count);
        Assert.True(refused.Clearable);
        Assert.Equal(1, queue.ClearDone());
        Assert.Empty(queue.Items);
    }
}
