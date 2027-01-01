using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>What a channel folder asks a person: a real title, which the video waits for, and a caption file's language, which only that file waits for.</summary>
public partial class FolderPairsTests
{
    /// <summary>Cues without a word nothing can tell the language of</summary>
    private const string Wordless = "1\n00:00:01,000 --> 00:00:02,000\n♪ 12 ♪\n";

    private static Rig Asking()
    {
        var rig = new Rig { Attaches = true };
        rig.Close();
        rig.Open();
        return rig;
    }

    private static void Say(Rig rig, string path, FolderAnswer answer) => rig.Folders.Answer(rig.View.Pair.Id, new Dictionary<string, FolderAnswer> { [path] = answer });

    private static FolderAnswer Language(Rig rig, string path, string? language) =>
        new() { Captions = rig.File(path).Ask!.Captions!.Select(mark => new CaptionAnswer(mark, language)).ToList() };

    /// <summary>The caption languages the site got, with an upload and after one</summary>
    private static (string[] With, string[] After) Captions(Rig rig)
    {
        string[] Of(string route) => rig.Site.Calls.Where(c => c.Path.EndsWith(route, StringComparison.Ordinal)).SelectMany(c => JsonNode.Parse(c.Body)!["captions"] switch
        {
            JsonArray many => many.Select(x => x!["language"]!.GetValue<string>()),
            JsonObject one => [one["language"]!.GetValue<string>()],
            _ => [],
        }).ToArray();
        return (Of("/sidecars"), Of("/existing-sidecar"));
    }

    [Fact]
    public async Task A_video_without_a_real_title_waits_and_the_others_do_not()
    {
        using var rig = Asking();
        rig.Bytes("0042.mp4", 5_000, 1);
        rig.Bytes("Patience.mp4", 5_100, 2);
        rig.Bytes("0043.mp4", 5_200, 3);
        Temp.Write(rig.Root, "0043.info.json", """{"id":"abc","title":"Gratitude"}""");
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["0043.mp4", "Patience.mp4"], rig.Site.Made.Order());
        Assert.Equal((1, 1, 0, 2), (rig.View.Asked, rig.View.ToDecide, rig.View.Waiting, rig.View.Uploaded));
        Assert.True(rig.File("0042.mp4") is { AsksTitle: true, AsksCaptions: false, State: FolderFileState.New });
        // It stays so, also over a full recheck and a restart
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        rig.Close();
        rig.Open();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal((2, 1), (rig.Site.Made.Count, rig.View.Asked));

        Say(rig, "0042.mp4", new() { TitleEn = "  Trust in Allah ", Tags = ["aqidah"] });
        Assert.Equal(0, rig.View.Asked);
        await rig.RunAsync();
        Assert.Equal(3, rig.Site.Made.Count);
        var video = rig.Queue.Items.Single(i => i.Video.FileName == "0042.mp4").Video.Metadata;
        Assert.Equal(("Trust in Allah", null, "aqidah"), (video.TitleEn, video.TitleAr, video.Tags.Single()));
    }

    [Theory]
    [InlineData("12", null)]
    [InlineData(null, "Lesson")]
    [InlineData("  ", "")]
    [InlineData(null, null)]
    public async Task A_title_that_is_none_is_no_answer(string? en, string? ar)
    {
        using var rig = new Rig();
        rig.Bytes("0042.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        Say(rig, "0042.mp4", new() { TitleEn = en, TitleAr = ar });
        await rig.RunAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal(1, rig.View.Asked);
    }

    [Fact]
    public async Task As_it_is_goes_for_one_or_for_all_and_a_folder_can_stop_asking()
    {
        using var rig = new Rig();
        for (var n = 1; n <= 3; n++) rig.Bytes($"{n}.mp4", 5_000 + n, n);
        var pair = rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(3, rig.View.Asked);
        Say(rig, "2.mp4", new() { AsItIs = true });
        await rig.RunAsync();
        Assert.Equal(["2.mp4"], rig.Site.Made);
        rig.Folders.Answer(pair.Id, new Dictionary<string, FolderAnswer> { ["1.mp4"] = new() { AsItIs = true }, ["3.mp4"] = new() { AsItIs = true } });
        await rig.RunAsync();
        Assert.Equal(["1.mp4", "2.mp4", "3.mp4"], rig.Site.Made.Order());

        rig.Bytes("4.mp4", 6_000, 4);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(1, rig.View.Asked);
        await rig.Folders.EditAsync(pair.Id, pair.Channel!, pair.Folder, true, pair.Choices, askTitles: false);
        await rig.RunAsync();
        Assert.Equal((4, 0), (rig.Site.Made.Count, rig.View.Asked));
    }

    [Fact]
    public async Task One_that_was_left_out_is_asked_about_again_when_it_comes_back()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        await rig.RegularAsync();
        Assert.Equal((0, 1), (rig.View.Asked, rig.View.LeftOut));
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: true);
        await rig.RunAsync();
        Assert.Equal((1, 0), (rig.View.Asked, rig.Site.Made.Count));
    }

    [Fact]
    public async Task Only_the_caption_file_waits_for_its_language_and_it_follows_the_video_that_is_up()
    {
        using var rig = Asking();
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.en.srt", Srt);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["Patience.mp4"], rig.Site.Made);
        Assert.Equal((1, 1, 0), (rig.View.Uploaded, rig.View.Asked, rig.View.Waiting));
        Assert.Equal(["en"], Captions(rig).With);
        Assert.Empty(Captions(rig).After);

        rig.Close();
        rig.Open();
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        Assert.Equal(0, rig.View.Asked);
        await rig.RunAsync();
        Assert.Equal(["ar"], Captions(rig).After);
        // Once, and nothing else of it goes again
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal((1, 1), (rig.Site.Sides, rig.Site.Made.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_crash_around_adding_a_late_caption_neither_loses_it_nor_sends_it_twice(bool before)
    {
        using var rig = Asking();
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        void Crash() => throw new InvalidOperationException("crash");
        if (before) rig.Folders.BeforeAdding = Crash;
        else rig.Folders.AfterAdding = Crash;
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        await rig.Folders.TickAsync();
        rig.Unexpected.Clear();
        rig.Close();
        rig.Open();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(["ar"], Captions(rig).After);
    }

    [Fact]
    public async Task A_language_told_while_the_video_goes_up_goes_with_it()
    {
        using var rig = Asking();
        rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((1, 1), (rig.View.Asked, rig.View.Waiting));
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.RunAsync();
        await rig.RegularAsync();
        var (with, after) = Captions(rig);
        Assert.Equal(["ar"], with);
        Assert.Empty(after);
    }

    [Fact]
    public async Task A_caption_file_can_be_left_out_or_named_with_its_language()
    {
        using var rig = Asking();
        foreach (var (name, seed) in new[] { ("Patience", 1), ("Gratitude", 2), ("Trust", 3) })
        {
            rig.Bytes(name + ".mp4", 5_000 + seed, seed);
            Temp.Write(rig.Root, name + ".srt", Wordless);
        }
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((3, 3), (rig.View.Uploaded, rig.View.Asked));
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", null));
        File.Move(rig.At("Gratitude.srt"), rig.At("Gratitude.ar.srt"));
        File.Delete(rig.At("Trust.srt"));
        await rig.RegularAsync();
        Assert.Equal(0, rig.View.Asked);
        Assert.Equal(["ar"], Captions(rig).After);
        Assert.Equal(3, rig.Site.Made.Count);
    }

    [Fact]
    public async Task An_answer_counts_for_the_file_it_was_given_for()
    {
        using var rig = Asking();
        rig.Bytes("7.mp4", 5_000, 1);
        Temp.Write(rig.Root, "7.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        Assert.True(rig.File("7.mp4") is { AsksTitle: true, AsksCaptions: true });
        // The caption file is another one by now, then the video
        var old = Language(rig, "7.mp4", "ar");
        Temp.Write(rig.Root, "7.srt", Wordless + "\n2\n00:00:03,000 --> 00:00:04,000\n♪ 13 ♪\n");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Say(rig, "7.mp4", old);
        Assert.Null(rig.File("7.mp4").Answer);
        rig.Folders.Remember(rig.View.Pair.Id, "7.mp4", rig.File("7.mp4").Ask!.Seen!, new("الصبر", "Patience"));
        Assert.Equal("Patience", rig.File("7.mp4").Suggestion!.En);
        rig.Bytes("7.mp4", 5_500, 2);
        await rig.RegularAsync();
        Assert.Null(rig.File("7.mp4").Suggestion);
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal((1, 0), (rig.View.Asked, rig.Site.Made.Count));
    }

    [Fact]
    public async Task A_title_that_comes_with_an_info_file_answers_by_itself()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(1, rig.View.Asked);
        Temp.Write(rig.Root, "7.info.json", """{"id":"abc","title":"Gratitude"}""");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["7.mp4"], rig.Site.Made);
        Assert.Equal("Gratitude", rig.Queue.Items.Single().Video.Metadata.TitleEn);
    }

    [Fact]
    public async Task A_renamed_video_keeps_its_answer_in_the_queue()
    {
        using var rig = Asking();
        rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bytes("7.mp4", 5_000, 1);
        Temp.Write(rig.Root, "7.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        Say(rig, "7.mp4", Language(rig, "7.mp4", "ar") with { TitleAr = "الصبر" });
        await rig.RunAsync();
        File.Move(rig.At("7.mp4"), rig.At("8.mp4"));
        File.Move(rig.At("7.srt"), rig.At("8.srt"));
        await rig.RegularAsync();
        var video = rig.Queue.Items.Single().Video;
        Assert.Equal(("8.mp4", "الصبر", "8.srt"), (video.FileName, video.Metadata.TitleAr, Path.GetFileName(video.Captions.Single().Path)));
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.RunAsync();
        Assert.Equal(["ar"], Captions(rig).With);
        Assert.Single(rig.Site.Made);
    }

    [Fact]
    public async Task Answers_given_while_the_folder_is_paused_wait_with_it()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        await rig.Folders.PauseAsync(pair.Id);
        Say(rig, "7.mp4", new() { TitleEn = "Patience" });
        await rig.RegularAsync();
        Assert.Empty(rig.Site.Made);
        rig.Close();
        rig.Open();
        rig.Folders.Resume(pair.Id);
        await rig.RunAsync();
        Assert.Equal("Patience", rig.Queue.Items.Single().Video.Metadata.TitleEn);
    }

    [Fact]
    public async Task Two_thousand_that_wait_are_not_read_again_by_every_check()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        for (var n = 1; n <= 2_000; n++) Temp.Write(rig.Root, $"{n}.mp4", "video " + n);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(2_000, rig.View.Asked);
        var (read, lists) = (disk.Read.Values.Sum(), rig.Site.Lists);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await rig.RegularAsync();
        Assert.Equal((read, lists), (disk.Read.Values.Sum(), rig.Site.Lists));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal((0, 0), (rig.View.Waiting, rig.Site.Made.Count));
    }

    [Fact]
    public async Task A_folder_of_an_earlier_version_asks_and_forgets_nothing()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        rig.Close();
        rig.ForgetAsks();
        rig.Open();
        Assert.True(rig.View.Pair.AskTitles);
        await rig.SettleAsync();
        Assert.Equal((1, 0), (rig.View.Asked, rig.Site.Made.Count));
    }

    [Theory]
    [InlineData("Patience.mp4", true)]
    [InlineData("8.mp4", false)]
    public async Task A_waiting_video_goes_up_once_it_is_renamed_to_a_real_title(string name, bool goes)
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(1, rig.View.Asked);
        File.Move(rig.At("7.mp4"), rig.At(name));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(goes ? [name] : [], rig.Site.Made);
        Assert.Equal(goes ? 0 : 1, rig.View.Asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_drops_a_question_that_was_answered_by_an_info_file_meanwhile(bool deleted)
    {
        using var rig = new Rig();
        var file = rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(1, rig.View.Asked);
        if (deleted)
        {
            rig.Site.Has(Channel, file, "deleted");
            rig.Folders.FullRecheck();
            await rig.SettleAsync();
            Assert.Equal(FolderFileState.Deleted, rig.File("7.mp4").State);
        }
        else rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        Temp.Write(rig.Root, "7.info.json", """{"id":"abc","title":"Gratitude"}""");
        await rig.RegularAsync();
        await rig.RegularAsync();
        Assert.Empty(rig.Site.Made);
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: true);
        // Also before the next check: nobody is asked the old question
        Assert.Equal(0, rig.View.Asked);
        await rig.RunAsync();
        Assert.Equal(["7.mp4"], rig.Site.Made);
        Assert.Equal("Gratitude", rig.Queue.Items.Single().Video.Metadata.TitleEn);
    }

    /// <summary>However a video that waits for a title is let go: the same file may have been uploaded on the site meanwhile.</summary>
    [Theory]
    [InlineData("title")]
    [InlineData("as it is")]
    [InlineData("title after a full recheck")]
    [InlineData("left out and back")]
    [InlineData("taken out and back")]
    [InlineData("question off")]
    [InlineData("info file")]
    [InlineData("renamed")]
    public async Task A_video_that_waited_is_compared_with_the_channel_again_before_it_goes_up(string how)
    {
        using var rig = new Rig();
        var file = rig.Bytes(how == "taken out and back" ? "Patience.mp4" : "7.mp4", 5_000, 1);
        if (how == "taken out and back") rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = rig.Pair();
        await rig.SettleAsync();
        if (how == "taken out and back")
        {
            rig.Queue.Remove(rig.Queue.Items.Single().Id);
            rig.Gate!.SetResult();
            rig.Gate = null;
            await rig.RunAsync();
            Assert.Equal(FolderFileState.TakenOut, rig.File("Patience.mp4").State);
            // What that upload had begun is not what this is about
            rig.Site.Items.Clear();
            rig.Site.Made.Clear();
        }
        else Assert.Equal(1, rig.View.Asked);
        if (how == "title after a full recheck")
        {
            rig.Folders.FullRecheck();
            await rig.SettleAsync();
        }
        if (how == "left out and back") rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        rig.Site.HasWeb(file).Sha = Temp.Sha(file);
        await rig.PassAsync(TimeSpan.FromDays(2));
        switch (how)
        {
            case "title" or "title after a full recheck": Say(rig, "7.mp4", new() { TitleEn = "Patience" }); break;
            case "as it is": Say(rig, "7.mp4", new() { AsItIs = true }); break;
            case "left out and back":
                rig.Folders.Decide(pair.Id, ["7.mp4"], upload: true);
                await rig.RunAsync();
                Say(rig, "7.mp4", new() { TitleEn = "Patience" });
                break;
            case "taken out and back": rig.Folders.Decide(pair.Id, ["Patience.mp4"], upload: true); break;
            case "question off": await rig.Folders.EditAsync(pair.Id, pair.Channel!, pair.Folder, true, pair.Choices, askTitles: false); break;
            case "info file": Temp.Write(rig.Root, "7.info.json", """{"id":"abc","title":"Gratitude"}"""); break;
            case "renamed": File.Move(file, rig.At("Gratitude.mp4")); break;
        }
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Empty(rig.Site.Made);
        Assert.Equal((1, 0, 0), (rig.View.Uploaded, rig.View.Asked, rig.View.Waiting));
    }

    [Theory]
    [InlineData("longer")]
    [InlineData("as long")]
    public async Task Another_video_in_the_place_of_one_that_was_left_out_is_a_persons_to_decide(string other)
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        await rig.RunAsync();
        rig.Bytes("7.mp4", other == "longer" ? 6_000 : 5_000, 2);
        File.SetLastWriteTimeUtc(rig.At("7.mp4"), new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await rig.RegularAsync();
        await rig.RegularAsync();
        Assert.Equal((1, 0, 0), (rig.View.ToDecide, rig.View.LeftOut, rig.Site.Made.Count));
        Assert.True(rig.File("7.mp4") is { Replaced: true, NeedsDecision: true });
        // Left out again, it is as before: a date alone says nothing
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        await rig.RunAsync();
        File.SetLastWriteTimeUtc(rig.At("7.mp4"), new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await rig.RegularAsync();
        await rig.RegularAsync();
        Assert.Equal((0, 1), (rig.View.ToDecide, rig.View.LeftOut));
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: true);
        await rig.RunAsync();
        Assert.Equal((1, false), (rig.View.Asked, rig.File("7.mp4").Replaced));
    }

    [Fact]
    public async Task A_caption_file_that_goes_along_with_one_that_was_renamed_is_not_sent_again_after_the_upload()
    {
        using var rig = Asking();
        rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        // It came after the video was queued, so its answer is owed
        Temp.Write(rig.Root, "Patience.vtt", Wordless);
        await rig.RegularAsync();
        Say(rig, "Patience.mp4", new() { Captions = [new(rig.File("Patience.mp4").Ask!.Captions!.Single(c => c.Name == ".vtt"), "en")] });
        File.Move(rig.At("Patience.srt"), rig.At("Patience.ar.srt"));
        await rig.RegularAsync();
        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.RunAsync();
        await rig.RegularAsync();
        var (with, after) = Captions(rig);
        Assert.Equal(["ar", "en"], with.Order());
        Assert.Empty(after);
    }

    [Fact]
    public async Task One_that_was_left_out_stays_out_when_only_its_date_changes()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: false);
        await rig.RunAsync();
        await rig.Folders.EditAsync(pair.Id, pair.Channel!, pair.Folder, true, pair.Choices, askTitles: false);
        await rig.RunAsync();
        File.SetLastWriteTimeUtc(rig.At("7.mp4"), new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal((1, 0, 0), (rig.View.LeftOut, rig.View.ToDecide, rig.Site.Made.Count));
        rig.Folders.Decide(pair.Id, ["7.mp4"], upload: true);
        await rig.RunAsync();
        Assert.Equal(["7.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_title_counts_only_for_the_file_it_was_given_for()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        var file = rig.File("7.mp4");
        Say(rig, "7.mp4", new() { TitleEn = "Patience", For = (file.Size + 1, file.ModifiedMs) });
        Say(rig, "7.mp4", new() { TitleEn = "Patience", For = (file.Size, file.ModifiedMs + 1) });
        await rig.RunAsync();
        Assert.Equal((1, 0), (rig.View.Asked, rig.Site.Made.Count));
        Say(rig, "7.mp4", new() { TitleEn = "Patience", For = (file.Size, file.ModifiedMs) });
        await rig.RunAsync();
        Assert.Equal((0, 1), (rig.View.Asked, rig.Site.Made.Count));
    }

    [Fact]
    public async Task A_caption_file_that_came_while_its_video_was_queued_follows_it_at_once()
    {
        using var rig = Asking();
        rig.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        await rig.SettleAsync();
        Temp.Write(rig.Root, "Patience.vtt", Wordless);
        await rig.RegularAsync();
        var open = rig.File("Patience.mp4").Ask!.Captions!;
        Assert.Equal([".srt", ".vtt"], open.Select(c => c.Name).Order(StringComparer.Ordinal));
        Say(rig, "Patience.mp4", new() { Captions = [new(open.Single(c => c.Name == ".srt"), "ar"), new(open.Single(c => c.Name == ".vtt"), "en")] });
        rig.Gate.SetResult();
        rig.Gate = null;
        // No other check is waited for
        await rig.RunAsync();
        var (with, after) = Captions(rig);
        Assert.Equal(["ar"], with);
        Assert.Equal(["en"], after);
        await rig.RegularAsync();
        Assert.Equal(1, rig.Site.Sides);
    }

    [Fact]
    public async Task A_language_told_after_the_captions_of_the_upload_were_sent_follows_it()
    {
        using var rig = Asking();
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.en.srt", Srt);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        rig.Pair();
        // The site refuses what goes with the upload: that step was tried, and what it sent may have arrived
        rig.Site.AttachesTaken = 0;
        await rig.SettleAsync();
        var tried = rig.Queue.Items.Single();
        Assert.Equal(ImportStepKind.Attach, tried.CurrentStep!.Kind);
        Assert.False(rig.Queue.ChooseCaptions(tried.Id, video => video with { Captions = [] }));
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        Assert.Equal(["en"], rig.Queue.Items.Single().Video.Captions.Select(c => c.Language));
        rig.Site.AttachesTaken = int.MaxValue;
        rig.Queue.Retry(tried.Id);
        await rig.RunAsync();
        var (with, after) = Captions(rig);
        Assert.DoesNotContain("ar", with);
        Assert.Equal(["ar"], after);
    }

    [Fact]
    public async Task A_late_caption_takes_neither_thumbnail_nor_dub_nor_date_along()
    {
        using var rig = Asking();
        rig.Bytes("Patience.mp4", 5_000, 1);
        rig.Bytes("Patience.jpg", 500, 2);
        Temp.Write(rig.Root, "Patience.en.srt", Srt);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        Temp.Write(rig.Root, "Patience.json", """{"publishAt":"2019-03-04T00:00:00Z"}""");
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((1, 0), (rig.View.Uploaded, rig.Site.Sides));
        // The date in the file is another one now, and a check has not settled that
        Temp.Write(rig.Root, "Patience.json", """{"publishAt":"2018-03-04T00:00:00Z"}""");
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        await rig.RunAsync();
        Assert.Equal(["ar"], Captions(rig).After);
        Assert.Equal((1, 0), (rig.Site.Sides, rig.Site.Dates.Count));
        var late = rig.Queue.Items.Single(i => i.AlreadyImported).Video;
        Assert.Equal((1, null, 0), (late.Captions.Count, late.ThumbnailPath, late.Dubs.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_caption_waits_while_the_info_file_cannot_be_read(bool othersToo)
    {
        using var rig = Asking();
        rig.Bytes("Patience.mp4", 5_000, 1);
        Temp.Write(rig.Root, "Patience.srt", Wordless);
        Temp.Write(rig.Root, "Patience.json", """{"title":"Patience"}""");
        var pair = rig.Pair();
        await rig.SettleAsync();
        await rig.Folders.PauseAsync(pair.Id);
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        using (Unreadable(rig, "Patience.json", "half written"))
        {
            if (othersToo)
            {
                // A full recheck has a thumbnail to send
                rig.Bytes("Patience.jpg", 500, 2);
                rig.Folders.FullRecheck(pair.Id);
            }
            rig.Folders.Resume(pair.Id);
            await rig.SettleAsync();
            await rig.RegularAsync();
        }
        Assert.Empty(Captions(rig).After);
        Assert.Equal(othersToo ? 1 : 0, rig.Site.Sides);
        Temp.Write(rig.Root, "Patience.json", """{"title":"Patience"}""");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["ar"], Captions(rig).After);
    }

    [Fact]
    public async Task A_suggestion_is_kept_only_for_the_captions_it_was_made_from()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        var seen = rig.File("7.mp4").Ask!.Seen!;
        Temp.Write(rig.Root, "7.ar.srt", Srt);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.NotEqual(seen, rig.File("7.mp4").Ask!.Seen);
        rig.Folders.Remember(pair.Id, "7.mp4", seen, new("الصبر", "Patience"));
        Assert.Null(rig.File("7.mp4").Suggestion);
    }

    [Fact]
    public async Task A_question_that_was_answered_while_the_video_was_compared_does_not_hold_it()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        rig.Bytes("7.mp4", 6 * Mib, 1);
        var pair = rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(1, rig.View.Asked);
        // The channel has one of that size now, and the file is read whole for it
        rig.Site.Has(Channel, rig.At("7.mp4"), sha: new string('a', 64)).Name = "other.mp4";
        disk.Stop = ("7.mp4", 3 * Mib);
        rig.Folders.FullRecheck();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(rig.File("7.mp4") is { InDoubt: true, Ask.Title: true });
        disk.Stop = null;
        await rig.Folders.PauseAsync(pair.Id);
        await check;
        Temp.Write(rig.Root, "7.info.json", """{"id":"abc","title":"Gratitude"}""");
        rig.Folders.Resume(pair.Id);
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(["7.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_video_that_waits_for_a_title_is_no_work_that_is_due()
    {
        using var rig = new Rig();
        rig.Bytes("7.mp4", 5_000, 1);
        rig.Pair();
        await rig.SettleAsync();
        // A long comparison of other files would give way to it again and again
        Assert.Equal((1, false), (rig.View.Asked, rig.Folders.IsDue(rig.View.Pair.Id)));
        rig.Clock.Pass(TimeSpan.FromMinutes(16));
        Assert.True(rig.Folders.IsDue(rig.View.Pair.Id));
    }

    [Fact]
    public async Task A_caption_file_that_was_left_out_can_be_asked_about_again()
    {
        using var rig = Asking();
        foreach (var (name, seed) in new[] { ("Patience", 1), ("Trust", 2) })
        {
            rig.Bytes(name + ".mp4", 5_000 + seed, seed);
            Temp.Write(rig.Root, name + ".srt", Wordless);
        }
        var pair = rig.Pair();
        await rig.SettleAsync();
        foreach (var name in new[] { "Patience.mp4", "Trust.mp4" }) Say(rig, name, Language(rig, name, null));
        await rig.RegularAsync();
        Assert.Equal((0, true, "Patience.srt"), (rig.View.Asked, rig.File("Patience.mp4").HasLeftCaptions, rig.File("Patience.mp4").LeftCaptions.Single()));
        File.Delete(rig.At("Trust.srt"));
        await rig.RegularAsync();
        rig.Folders.AskCaptionsAgain(pair.Id, ["Patience.mp4", "Trust.mp4"]);
        await rig.RunAsync();
        // The one whose file is gone has nothing to ask
        Assert.Equal((1, false, false), (rig.View.Asked, rig.File("Patience.mp4").HasLeftCaptions, rig.File("Trust.mp4").IsAsked));
        Say(rig, "Patience.mp4", Language(rig, "Patience.mp4", "ar"));
        await rig.RunAsync();
        Assert.Equal(["ar"], Captions(rig).After);
        Assert.Equal(2, rig.Site.Made.Count);
    }
}
