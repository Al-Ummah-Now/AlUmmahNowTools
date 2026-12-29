using System.Collections.Concurrent;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Sources;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>One retry starts every failed step of a video that needs no other failed one, and nothing that is finished.</summary>
public sealed class RetryEveryStepTests : IDisposable
{
    private readonly string _folder = Temp.Folder();
    /// <summary>What ran, in order: "ExistingCaption:ar"</summary>
    private readonly ConcurrentQueue<string> _ran = new();
    /// <summary>What is refused: the code, and whether the queue may try again by itself</summary>
    private readonly ConcurrentDictionary<string, (string Code, bool Retryable)> _refused = new();
    private readonly ImportQueueTests.ManualImportTime _time = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ImportQueue Queue() => new(Path.Combine(_folder, "queue.json"),
        ImportQueueTests.All(Enum.GetValues<ImportStepKind>().Select(kind => new ScriptedStep(kind, (item, _, _) =>
        {
            var step = item.CurrentStep!;
            var key = ImportQueue.StepLogKey(step);
            _ran.Enqueue(key);
            if (!_refused.TryGetValue(key, out var refusal)) return Task.FromResult(StepResult.Done);
            if (refusal.Code == "invalid_caption")
            {
                var file = new FileInfo(item.Video.Captions.Single(c => c.Language == step.CaptionLanguage).Path);
                step.FailedFile = new SourceStat(file.Length, new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds());
            }
            throw new StepFailedException(refusal.Code, "Refused", refusal.Retryable);
        })).ToArray()), time: _time, backoff: _ => TimeSpan.FromMinutes(5))
    {
        LookAtFile = (path, ct) => SourceAccess.Default.LookAsync(path, ct),
    };

    private QueueItem Video(bool onChannel)
    {
        foreach (var name in new[] { "lesson.mp4", "lesson.jpg", "lesson.ar.srt", "lesson.en.srt", "lesson.fr.srt", "lesson.ar.wav", "lesson.en-US.m4a" })
            Temp.Write(_folder, name, "sample");
        var item = QueueItem.For(Assert.Single(FolderScanner.Scan(_folder, false, null).Videos), "batch", "channel", _time.GetUtcNow());
        item.Video = item.Video with { Metadata = item.Video.Metadata with { PublishAt = "2019-03-04T00:00:00.000Z" } };
        if (!onChannel) return item;
        item.Steps.Single(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
        item.AlreadyImported = true;
        item.AttachToExisting();
        return item;
    }

    private static StepState Step(QueueItem item, string key) => item.Steps.Single(s => ImportQueue.StepLogKey(s) == key);

    private string[] Ran()
    {
        var ran = _ran.Order(StringComparer.Ordinal).ToArray();
        _ran.Clear();
        return ran;
    }

    private static async Task SettleAsync(ImportQueue queue, Func<bool> settled) =>
        await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return settled();
        });

    [Theory]
    [InlineData("row")]
    [InlineData("selected")]
    [InlineData("all")]
    public async Task One_retry_sends_the_thumbnail_the_date_the_captions_and_the_dubs_that_failed_and_nothing_else(string how)
    {
        string[] failing = ["Dub:ar", "ExistingCaption:ar", "ExistingCaption:fr", "ExistingDate", "ExistingThumbnail"];
        foreach (var key in failing) _refused[key] = ("server", false);
        using var queue = Queue();
        var item = Video(onChannel: true);
        queue.Add([item]);
        await SettleAsync(queue, () => item.Phase == ItemPhase.Failed);
        Assert.Equal(["Dub:ar", "Dub:en-US", "ExistingCaption:ar", "ExistingCaption:en", "ExistingCaption:fr", "ExistingDate", "ExistingThumbnail"], Ran());

        _refused.Clear();
        if (how == "row") queue.Retry(item.Id);
        else Assert.Equal((1, 0), queue.RetryMany(how == "all" ? null : [item.Id]));
        await SettleAsync(queue, () => item.Phase is ItemPhase.Done or ItemPhase.Failed);

        Assert.Equal(ItemPhase.Done, item.Phase);
        Assert.Equal(failing, Ran());
    }

    [Fact]
    public async Task A_retry_also_starts_what_waits_for_its_next_try()
    {
        _refused["ExistingThumbnail"] = ("server", true);
        _refused["ExistingCaption:ar"] = ("server", false);
        using var queue = Queue();
        var item = Video(onChannel: true);
        queue.Add([item]);
        await SettleAsync(queue, () => item.Phase == ItemPhase.RetryWaiting);
        Ran();

        _refused.Clear();
        queue.Retry(item.Id);
        await SettleAsync(queue, () => item.Phase is ItemPhase.Done or ItemPhase.Failed);
        Assert.Equal(ItemPhase.Done, item.Phase);
        Assert.Equal(["ExistingCaption:ar", "ExistingThumbnail"], Ran());
    }

    [Fact]
    public async Task A_caption_file_that_is_still_broken_is_not_sent_again_and_keeps_no_other_step_from_it()
    {
        _refused["ExistingCaption:ar"] = _refused["ExistingCaption:fr"] = ("invalid_caption", false);
        _refused["ExistingCaption:en"] = ("server", false);
        using var queue = Queue();
        var item = Video(onChannel: true);
        queue.Add([item]);
        await SettleAsync(queue, () => item.Phase == ItemPhase.Failed);
        Ran();

        // The Arabic one comes first and is still broken: the English one goes alone
        _refused.TryRemove("ExistingCaption:en", out _);
        Assert.True(item.CanRetry);
        Assert.Equal((1, 0), queue.RetryMany(null));
        await SettleAsync(queue, () => item.Phase == ItemPhase.Failed);
        Assert.Equal(["ExistingCaption:en"], Ran());
        Assert.False(item.CanRetry);
        Assert.Equal((0, 1), queue.RetryMany(null));

        // The French file is put right, the Arabic one is not
        _refused.TryRemove("ExistingCaption:fr", out _);
        Temp.Write(_folder, "lesson.fr.srt", "another text");
        queue.Start();
        await Temp.WaitUntil(() => item.CanRetry, 20_000);
        queue.Retry(item.Id);
        await Temp.WaitUntil(() => Step(item, "ExistingCaption:fr").Status == StepStatus.Done && item.Phase == ItemPhase.Failed, 20_000);
        Assert.Equal(["ExistingCaption:fr"], Ran());
        Assert.False(item.CanRetry);

        // Then the Arabic one
        _refused.Clear();
        Temp.Write(_folder, "lesson.ar.srt", "another text");
        _time.Now = _time.Now.AddMinutes(1);
        await Temp.WaitUntil(() => item.CanRetry, 20_000);
        queue.Retry(item.Id);
        await Temp.WaitUntil(() => item.Phase == ItemPhase.Done, 20_000);
        Assert.Equal(["ExistingCaption:ar"], Ran());
        await queue.StopAsync();
    }

    [Fact]
    public async Task A_step_that_needs_the_failed_one_waits_for_it_and_a_finished_one_does_not_run_again()
    {
        _refused["Upload"] = ("server", false);
        using var queue = Queue();
        var item = Video(onChannel: false);
        queue.Add([item]);
        await SettleAsync(queue, () => item.Phase == ItemPhase.Failed);
        Assert.Equal(["Encode", "Hash", "Upload"], Ran());

        // Refused again: nothing after it was started
        queue.Retry(item.Id);
        await SettleAsync(queue, () => item.Phase == ItemPhase.Failed);
        Assert.Equal(["Upload"], Ran());

        _refused.Clear();
        queue.Retry(item.Id);
        await SettleAsync(queue, () => item.Phase is ItemPhase.Done or ItemPhase.Failed);
        Assert.Equal(ItemPhase.Done, item.Phase);
        var ran = _ran.ToArray();
        Assert.Equal("Upload", ran[0]);
        Assert.Equal(ran.Distinct(), ran);
        Assert.DoesNotContain("Hash", ran);
        Assert.DoesNotContain("Encode", ran);
    }
}
