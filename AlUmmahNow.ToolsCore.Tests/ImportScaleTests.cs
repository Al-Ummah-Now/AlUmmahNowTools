using Xunit;
using AlUmmahNow.ToolsCore.Import;
using ImportScale;

namespace AlUmmahNow.ToolsCore.Tests;

public class ImportScaleTests
{
    [Fact]
    public void A_flat_folder_with_sidecars_round_trips_through_the_queue()
    {
        const int count = 1200;
        var folder = Temp.Folder();
        try
        {
            var input = Path.Combine(folder, "input");
            ImportFixture.Create(input, count);
            var scan = FolderScanner.Scan(input, true, "en");
            Assert.Equal(count, scan.Videos.Count);
            Assert.Empty(scan.Unfinished);
            Assert.All(scan.Videos, video =>
            {
                Assert.Equal("Fixture", video.Metadata.Title);
                Assert.Equal("Fixture", video.Metadata.Description);
                Assert.Equal("en", Assert.Single(video.Captions).Language);
                Assert.NotNull(video.ChaptersPath);
                Assert.EndsWith(Path.Combine(".thumbs", Path.GetFileNameWithoutExtension(video.Path) + ".png"), video.ThumbnailPath);
            });

            var path = Path.Combine(folder, "queue.json");
            var now = DateTimeOffset.UtcNow;
            string first;
            using (var queue = new ImportQueue(path, []))
            {
                queue.Add(scan.Videos.Select((video, index) => QueueItem.For(video, "batch", "channel", now.AddMilliseconds(index))));
                first = queue.Items[0].Id;
                queue.Pause(first);
            }

            using var restored = new ImportQueue(path, []);
            Assert.Equal(count, restored.Count);
            Assert.Equal(ItemPhase.Paused, restored.Find(first)!.Phase);
            Assert.Equal(scan.Videos.Select(v => v.Path), restored.Items.Select(item => item.Video.Path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task The_scheduler_keeps_only_the_configured_number_of_uploads_active()
    {
        var path = Path.Combine(Temp.Folder(), "queue.json");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var queued = Enumerable.Range(0, 12).Select(index =>
        {
            var video = new ScannedVideo($"test-{index}.mp4", 1, 0, "video/mp4", [], null, null, null, new ImportMetadata(), []);
            var item = QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow.AddMilliseconds(index));
            foreach (var step in item.Steps.Where(step => step.Kind != ImportStepKind.Upload)) step.Status = StepStatus.Skipped;
            return item;
        }).ToArray();
        var uploads = new ScriptedStep(ImportStepKind.Upload, async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref started) == 2) bothStarted.SetResult();
            await release.Task.WaitAsync(ct);
            return StepResult.Done;
        });
        using var queue = new ImportQueue(path, [uploads]);
        queue.SetParallel(ImportStepKind.Upload, 2);
        queue.Add(queued);
        Assert.Equal(2, queue.Pump());
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, queue.Pump());
        Assert.Equal(2, Volatile.Read(ref started));
        Assert.All(queued.Take(2), item => Assert.Equal(ItemPhase.Running, item.Phase));
        Assert.All(queued.Skip(2), item => Assert.Equal(ItemPhase.Waiting, item.Phase));
        release.SetResult();
        queue.Start();
        await Temp.WaitUntil(() => queued.All(item => item.Phase == ItemPhase.Done));
        Assert.Equal(queued.Length, Volatile.Read(ref started));
    }

    [Fact]
    public async Task The_current_log_is_capped_and_every_line_can_be_exported_after_restart()
    {
        var path = Path.Combine(Temp.Folder(), "queue.json");
        var video = new ScannedVideo("test.mp4", 1, 0, "video/mp4", [], null, null, null, new ImportMetadata(), []);
        var item = QueueItem.For(video, "batch", "channel", DateTimeOffset.UtcNow);
        var hash = new ScriptedStep(ImportStepKind.Hash, (_, context, _) =>
        {
            for (var index = 0; index < 3 * ImportQueue.MaxLogLines; index++)
                context.Log(LogLevel.Info, "fixture", $"Line {index}");
            return Task.FromResult(StepResult.Done);
        });
        using (var queue = new ImportQueue(path, [hash]))
        {
            queue.Add([item]);
            queue.Start();
            await Temp.WaitUntil(() => item.Steps[0].Status == StepStatus.Done);
            Assert.Equal(ImportQueue.MaxLogLines, queue.RecentLog(item.Id).Lines.Count);
        }

        using var restored = new ImportQueue(path, []);
        Assert.Equal(Enumerable.Range(0, 3 * ImportQueue.MaxLogLines).Select(index => $"Line {index}"),
            restored.LogLines(item.Id).Where(line => line.Code == "fixture").Select(line => line.Text));
    }
}
