using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class DubBulkActionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetryingAVideoResetsEveryFailedDubAndKeepsCompletedDubs(bool selected)
    {
        var folder = Temp.Folder();
        try
        {
            using var queue = new ImportQueue(Path.Combine(folder, "queue.json"), ImportQueueTests.All());
            var item = ExistingVideo(folder);
            var dubs = item.Steps.Where(step => step.Kind == ImportStepKind.Dub).ToArray();
            dubs[0].Status = StepStatus.Done;
            foreach (var dub in dubs.Skip(1))
            {
                dub.Status = StepStatus.Failed;
                dub.Attempts = 3;
                dub.LastErrorCode = "dub_language_unsupported";
                dub.Retryable = true;
            }
            queue.Add([item]);

            Assert.Equal((1, 0), queue.RetryMany(selected ? [item.Id] : null));

            Assert.Equal(StepStatus.Done, dubs[0].Status);
            Assert.All(dubs.Skip(1), dub =>
            {
                Assert.Equal(StepStatus.Pending, dub.Status);
                Assert.Equal(0, dub.Attempts);
                Assert.Null(dub.LastErrorCode);
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task RemovingAVideoCancelsItsRunningDubAndRemovesAllItsQueuedDubs()
    {
        var folder = Temp.Folder();
        try
        {
            var path = Path.Combine(folder, "queue.json");
            var item = ExistingVideo(folder);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dub = new ScriptedStep(ImportStepKind.Dub, async (_, _, ct) =>
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return StepResult.Done;
            });
            using (var queue = new ImportQueue(path, ImportQueueTests.All(dub)))
            {
                queue.Add([item]);
                Assert.Equal(1, queue.Pump());
                await Temp.WaitUntil(() => dub.Running == 1);

                Assert.Equal(1, queue.RemoveAll([item.Id]));
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Temp.WaitUntil(() => dub.Running == 0);
                Assert.Empty(queue.Items);
                Assert.Equal(0, queue.Pump());
            }

            using var reopened = new ImportQueue(path, ImportQueueTests.All());
            Assert.Empty(reopened.Items);
            Assert.True(File.Exists(item.Video.Path));
            Assert.All(item.Video.Dubs, dubFile => Assert.True(File.Exists(dubFile.Path)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static QueueItem ExistingVideo(string folder)
    {
        foreach (var name in new[] { "sample.mp4", "sample.ar.wav", "sample.en-US.m4a", "sample.pt-BR.m4a" })
            Temp.Write(folder, name, "sample");
        var item = QueueItem.For(Assert.Single(FolderScanner.Scan(folder, false, null).Videos), "batch", "channel", DateTimeOffset.UtcNow);
        item.AlreadyImported = true;
        item.AttachToExisting();
        return item;
    }
}
