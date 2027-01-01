using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Microsoft.Data.Sqlite;
using Xunit;
using static AlUmmahNow.ToolsCore.Tests.PauseNewTests;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Pause new uploads of one channel, of what was added by hand, or of both: nothing else in the queue notices, later files wait too, and it is kept over a restart.</summary>
public class PauseByChannelTests
{
    private static readonly QueueHold One = new("ch1", null), Two = new("ch2", null), ByHand = new(null, QueueHold.ByHand);
    private static readonly ImportChannel Channel = new("ch1", "Lessons", "lessons", "owner@example.com", new Dictionary<string, string> { ["ar"] = "دروس" });

    private static StepState Step(QueueItem item, ImportStepKind kind) => item.Steps.Single(s => s.Kind == kind);

    [Fact]
    public async Task Pausing_one_channel_stops_nothing_of_another()
    {
        using var rig = new Rig(gateEncode: true, gateUpload: true);
        rig.Queue.SetParallel(ImportStepKind.Encode, 2);
        var (uploading, encoding) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1));
        var (otherUploading, otherEncoding) = (rig.File("c.mp4", 2, channel: "ch2"), rig.File("d.mp4", 3, channel: "ch2"));
        rig.ReleaseEncode("a.mp4", "c.mp4");
        rig.Queue.Add([uploading, otherUploading]);
        await rig.Until(() => rig.Upload.Running == 2);
        rig.Queue.Add([encoding, otherEncoding]);
        await rig.Until(() => rig.Encode.Running == 2);
        var encodes = rig.Encode.Runs;

        rig.Queue.Hold(One, Channel);

        AssertHeld(encoding);
        Assert.Equal(One, encoding.HeldBy);
        await Temp.WaitUntil(() => Step(encoding, ImportStepKind.Encode).Status == StepStatus.Pending);
        // The paused channel's own upload finishes; the other channel's upload and encode were never cut short
        Assert.Equal((ItemPhase.Running, ItemPhase.Running, ItemPhase.Running), (uploading.Phase, otherUploading.Phase, otherEncoding.Phase));
        Assert.Equal((2, 1), (rig.Upload.Running, rig.Encode.Running));
        Assert.Equal((1, 1), (Step(otherUploading, ImportStepKind.Upload).Attempts, Step(otherEncoding, ImportStepKind.Encode).Attempts));
        Assert.False(rig.Queue.NewPaused);

        rig.ReleaseEncode("d.mp4");
        rig.ReleaseUpload("a.mp4", "c.mp4", "d.mp4");
        await rig.Until(() => uploading.Phase == ItemPhase.Done && otherUploading.Phase == ItemPhase.Done && otherEncoding.Phase == ItemPhase.Done);
        Assert.Equal(encodes, rig.Encode.Runs);
        AssertHeld(encoding);

        rig.Queue.Release(One);
        rig.ReleaseEncode("b.mp4");
        rig.ReleaseUpload("b.mp4");
        await rig.Until(() => encoding.Phase == ItemPhase.Done);
        Assert.Empty(rig.Queue.Holds);
    }

    [Fact]
    public void A_pause_covers_its_channel_and_its_source_alone_and_files_added_later()
    {
        using var rig = new Rig(gateHash: true);
        var (hand, folder, other) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1, pair: "p1"), rig.File("c.mp4", 2, channel: "ch2"));
        rig.Queue.Add([hand, folder, other]);

        rig.Queue.Hold(new("ch1", QueueHold.ByHand));
        Assert.Equal((ItemPhase.Held, ItemPhase.Waiting, ItemPhase.Waiting), (hand.Phase, folder.Phase, other.Phase));

        rig.Queue.Hold(ByHand);
        Assert.Equal((ItemPhase.Held, ItemPhase.Waiting, ItemPhase.Held), (hand.Phase, folder.Phase, other.Phase));

        var (later, laterFolder) = (rig.File("d.mp4", 3, channel: "ch3"), rig.File("e.mp4", 4, channel: "ch3", pair: "p3"));
        rig.Queue.Add([later, laterFolder]);
        Assert.Equal((ItemPhase.Held, ItemPhase.Waiting), (later.Phase, laterFolder.Phase));
    }

    [Fact]
    public void Each_pause_ends_by_itself_and_a_file_waits_while_any_covers_it()
    {
        using var rig = new Rig(gateHash: true);
        var (a, b) = (rig.File("a.mp4", 0), rig.File("b.mp4", 1, channel: "ch2"));
        rig.Queue.Add([a, b]);
        rig.Queue.Hold(One);
        rig.Queue.Hold(One);
        rig.Queue.Hold(ByHand);
        rig.Queue.PauseNew();
        Assert.Equal([One, ByHand], rig.Queue.Holds.Select(h => h.Of));
        // The widest is what it waits for
        Assert.Equal((QueueHold.Everything, QueueHold.Everything), (a.HeldBy, b.HeldBy));

        rig.Queue.ResumeNew();
        Assert.Equal((One, ByHand), (a.HeldBy, b.HeldBy));
        rig.Queue.Release(ByHand);
        Assert.Equal((ItemPhase.Held, ItemPhase.Waiting), (a.Phase, b.Phase));
        rig.Queue.Release(Two);
        Assert.Equal(ItemPhase.Held, a.Phase);
        rig.Queue.Release(One);
        Assert.Equal(ItemPhase.Waiting, a.Phase);
    }

    [Fact]
    public void Everything_is_the_pause_of_the_whole_queue_and_a_folder_keeps_its_own()
    {
        using var rig = new Rig();
        rig.Queue.Hold(QueueHold.Everything);
        Assert.True(rig.Queue.NewPaused);
        Assert.Empty(rig.Queue.Holds);
        rig.Queue.Release(QueueHold.Everything);
        Assert.False(rig.Queue.NewPaused);
        Assert.Throws<ArgumentException>(() => rig.Queue.Hold(new("ch1", "p1")));
    }

    [Fact]
    public async Task Pauses_are_kept_over_a_restart_also_with_no_file_left()
    {
        var rig = new Rig();
        using var _ = rig;
        rig.Queue.Add([rig.File("a.mp4", 0), rig.File("b.mp4", 1, channel: "ch2")]);
        rig.Queue.Hold(One, Channel);
        rig.Queue.Hold(new("ch2", QueueHold.ByHand));
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        Assert.Equal([One, new("ch2", QueueHold.ByHand)], rig.Queue.Holds.Select(h => h.Of));
        // Its name is known without its files, its owner isn't kept
        Assert.Equal(("دروس", null), (rig.Queue.Holds[0].Channel!.NameFor(arabic: true), rig.Queue.Holds[0].Channel!.OwnerEmail));
        Assert.All(rig.Queue.Items, AssertHeld);
        rig.Queue.RemoveAll();
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        var next = rig.File("c.mp4");
        rig.Queue.Add([next]);
        AssertHeld(next);
        rig.Queue.Release(One);
        rig.ReleaseUpload("c.mp4");
        await rig.Until(() => next.Phase == ItemPhase.Done);
        rig.Queue.Dispose();

        rig.Queue = rig.Open();
        Assert.Equal([new("ch2", QueueHold.ByHand)], rig.Queue.Holds.Select(h => h.Of));
    }

    /// <summary>A queue saved before channels could be paused: every file, its order, its progress and the old pause stay.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_queue_saved_by_an_older_version_is_read_whole_and_in_order(bool newPaused)
    {
        var rig = new Rig();
        using var _ = rig;
        string?[] channels = ["ch2", "ch1", "ch3"];
        var files = Enumerable.Range(0, 30).Select(i => rig.File($"{(i * 7) % 30:00}.mp4", -i, channel: channels[i % 3]!, pair: i % 4 == 0 ? "p1" : null)).ToList();
        Step(files[3], ImportStepKind.Hash).Status = StepStatus.Done;
        rig.Queue.Add(files);
        rig.Queue.SetParallel(ImportStepKind.Upload, 2);
        if (newPaused) rig.Queue.PauseNew();
        rig.Queue.Pause(files[5].Id);
        rig.Queue.Dispose();
        var header = JsonNode.Parse(Header(rig.Path))!.AsObject();
        header.Remove("holds");
        Header(rig.Path, header.ToJsonString());

        rig.Queue = rig.Open();
        Assert.Equal(files.Select(f => (f.Id, f.ChannelId, f.PairId)), rig.Queue.Items.Select(f => (f.Id, f.ChannelId, f.PairId)));
        Assert.Equal(StepStatus.Done, Step(rig.Queue.Items[3], ImportStepKind.Hash).Status);
        Assert.Equal(ItemPhase.Paused, rig.Queue.Items[5].Phase);
        Assert.Equal(newPaused, rig.Queue.NewPaused);
        Assert.Empty(rig.Queue.Holds);
        Assert.Equal(newPaused ? ItemPhase.Held : ItemPhase.Waiting, rig.Queue.Items[0].Phase);

        // Pausing and resuming a channel moves nothing either
        rig.Queue.Hold(Two);
        rig.Queue.Release(Two);
        rig.Queue.Dispose();
        rig.Queue = rig.Open();
        Assert.Equal(files.Select(f => f.Id), rig.Queue.Items.Select(f => f.Id));
    }

    private static string Header(string path, string? json = null)
    {
        using var connection = new SqliteConnection($"Data Source={path}.db;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = json is null ? "SELECT json FROM header" : "UPDATE header SET json = $json RETURNING json";
        if (json is not null) command.Parameters.AddWithValue("$json", System.Text.Encoding.UTF8.GetBytes(json));
        return System.Text.Encoding.UTF8.GetString((byte[])command.ExecuteScalar()!);
    }
}
