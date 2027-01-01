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
        rig.Folders.UploadAsTheyAre(pair.Id);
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
}
