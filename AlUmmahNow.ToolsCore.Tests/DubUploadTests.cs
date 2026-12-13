using System.Net;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class DubUploadTests
{
    [Fact]
    public async Task ResumesAChunkAfterAnAppRestartOnAnExistingVideo()
    {
        var folder = Temp.Folder();
        try
        {
            Temp.Write(folder, "x.mp4", "");
            Temp.Bytes(folder, "x.en-US.m4a", 5 * 1024 * 1024);
            var video = Assert.Single(FolderScanner.Scan(folder, false, null).Videos);
            var item = QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow);
            item.ServerItemId = "existing";
            item.AlreadyImported = true;
            item.AttachToExisting();

            using var server = new AudioServer();
            var api = new ImportApiClient(new Uri("https://admin.example"), _ => Task.FromResult<string?>("tok"), server);
            var media = new FfmpegMediaTools(_ => throw new InvalidOperationException("Audio files bypass ffmpeg"));
            var step = new DubStep(api, media);
            Assert.Equal(ImportStepKind.Dub, item.CurrentStep!.Kind);
            var lost = await Assert.ThrowsAsync<StepFailedException>(() => step.RunAsync(item, new RecordingContext(), default));
            Assert.True(lost.Retryable);
            Assert.Equal(4 * 1024 * 1024, server.Offset);

            var restarted = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
            restarted.AddMissingSteps();
            Assert.Equal(StepResult.Done, await step.RunAsync(restarted, new RecordingContext(), default));
            Assert.Equal(5 * 1024 * 1024, server.Offset);
            Assert.Equal(2, server.ChunkCount);
            Assert.True(server.Completed);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AnOlderServerCanRefuseARegionalLanguageAndTheStepRemainsRetryable()
    {
        var folder = Temp.Folder();
        try
        {
            Temp.Write(folder, "x.mp4", "");
            Temp.Write(folder, "x.en-US.m4a", "audio");
            var video = Assert.Single(FolderScanner.Scan(folder, false, null).Videos);
            var item = QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow);
            item.ServerItemId = "existing";
            item.AlreadyImported = true;
            item.AttachToExisting();

            using var server = new AudioServer { RejectLanguage = true };
            var api = new ImportApiClient(new Uri("https://admin.example"), _ => Task.FromResult<string?>("tok"), server);
            var step = new DubStep(api, new FfmpegMediaTools(_ => throw new InvalidOperationException()));
            var refusal = await Assert.ThrowsAsync<StepFailedException>(() => step.RunAsync(item, new RecordingContext(), default));
            Assert.Equal("dub_language_unsupported", refusal.Code);
            Assert.True(refusal.Retryable);
            Assert.Equal(0, server.ChunkCount);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class AudioServer : HttpMessageHandler
    {
        public bool RejectLanguage { get; init; }
        public int Offset { get; private set; }
        public int ChunkCount { get; private set; }
        public bool Completed { get; private set; }
        private string? _hash;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string root = "/api/admin/import/items/existing/audio-tracks";
            Assert.Equal("tok", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(root + "?language=en-US", request.RequestUri!.PathAndQuery);
                if (RejectLanguage)
                    return FakeHandler.Json(HttpStatusCode.BadRequest, """{"success":false,"code":"invalid_track","error":"Use a supported language tag"}""");
                return FakeHandler.Json(HttpStatusCode.OK, """{"success":true,"result":{"ready":true}}""");
            }
            if (request.RequestUri!.AbsolutePath == root)
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var input = document.RootElement;
                Assert.Equal("en-US", input.GetProperty("language").GetString());
                var hash = input.GetProperty("sha256").GetString();
                Assert.Equal(64, hash!.Length);
                _hash ??= hash;
                Assert.Equal(_hash, hash);
                return FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { success = true, result = new { trackId = "dub1", offset = Offset } }));
            }
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal(root + "/dub1/upload?offset=" + Offset, request.RequestUri.PathAndQuery);
                var body = await request.Content!.ReadAsByteArrayAsync(ct);
                Assert.Equal((long?)body.Length, request.Content.Headers.ContentLength);
                Offset += body.Length;
                if (++ChunkCount == 1)
                    return FakeHandler.Json(HttpStatusCode.ServiceUnavailable, """{"success":false,"code":"busy","error":"response lost"}""");
                return FakeHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { success = true, result = new { offset = Offset } }));
            }

            Assert.Equal(root + "/dub1/complete", request.RequestUri.AbsolutePath);
            Completed = true;
            return FakeHandler.Json(HttpStatusCode.OK, """{"success":true,"result":{"status":"processing"}}""");
        }
    }
}
