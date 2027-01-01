using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Which files the channel has already: from its list at once, and by as little reading as says it for the few in doubt.</summary>
public partial class FolderPairsTests
{
    private const int Mib = 1 << 20;

    private static byte[] Box(string kind, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        System.Text.Encoding.ASCII.GetBytes(kind).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    /// <summary>A file that says how long it is, as an MP4 does; the rest of it is noise.</summary>
    private static string Video(Rig rig, string name, int seconds, int length, int seed)
    {
        var path = rig.Bytes(name, length, seed);
        var header = new byte[100];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), 1_000);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), seconds * 1_000);
        var start = Box("ftyp", "isom"u8.ToArray()).Concat(Box("moov", Box("mvhd", header), Box("trak", Box("mdia", Box("hdlr", new byte[8], "vide"u8.ToArray(), new byte[13]))))).ToArray();
        var rest = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(rest, length - start.Length);
        "mdat"u8.CopyTo(rest.AsSpan(4));
        using var file = File.OpenWrite(path);
        file.Write(start);
        file.Write(rest);
        return path;
    }

    private static async Task<string> EdgesOf(string path)
    {
        await using var file = File.OpenRead(path);
        return await FileHasher.EdgesAsync(file, file.Length, CancellationToken.None);
    }

    private static (Rig Rig, CountingDisk Disk) Counting()
    {
        var disk = new CountingDisk();
        var rig = new Rig { Disk = disk };
        rig.Close();
        rig.Open();
        return (rig, disk);
    }

    private static (int There, int New, int Comparing, int Unclear) Found(Rig rig) =>
        rig.View.Pair.Result is { } r ? (r.There.Files, r.New.Files, r.Comparing, r.Unclear.Files) : default;

    [Fact]
    public async Task A_folder_the_channel_has_is_known_from_the_two_lists_without_reading_it()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        const int length = 4 * Mib;
        for (var n = 0; n < 12; n++)
        {
            var path = rig.Bytes($"lesson {n}.mp4", length + n, n);
            // Imported, or uploaded on the site itself
            if (n % 2 == 0) rig.Site.Has(Channel, path);
            else rig.Site.HasWeb(path);
        }
        rig.Site.HasWeb(rig.At("lesson 0.mp4"), "another.mp4").Size = 77;
        rig.Bytes("new.mp4", 3 * Mib, 99);
        rig.Pair();
        await rig.Folders.TickAsync();
        var result = rig.View.Pair.Result!;
        Assert.Equal((13, 13, 12, 1, 0), (result.OnChannel, result.InFolder, result.There.Files, result.New.Files, result.Comparing));
        Assert.Empty(rig.Hashed);
        Assert.Equal(0, disk.Read.Values.Sum());
        await rig.SettleAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.Equal(0, disk.Read.Where(f => f.Key != "new.mp4").Sum(f => f.Value));
        // It was recognised, and nothing says that it was read
        Assert.All(rig.Folders.Files(rig.View.Pair.Id, f => f.Path != "new.mp4"), f => Assert.Equal((MatchedBy.Name, null), (f.Matched, f.Sha256)));
    }

    [Fact]
    public async Task A_file_under_another_name_is_known_by_its_first_and_last_MiB()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        const int length = 8 * Mib;
        var renamed = rig.Bytes("renamed.mp4", length, 1);
        rig.Site.HasWeb(renamed, "the first name.mp4").Edges = await EdgesOf(renamed);
        var other = rig.Bytes("same size.mp4", length + 1, 2);
        rig.Site.HasWeb(other, "something else.mp4").Edges = new string('b', 64);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["same size.mp4"], rig.Site.Made);
        Assert.Equal((MatchedBy.Edges, null), (rig.File("renamed.mp4").Matched, rig.File("renamed.mp4").Sha256));
        Assert.Empty(rig.Hashed);
        Assert.InRange(disk.Read["renamed.mp4"], 1, 2 * Mib);
    }

    [Fact]
    public async Task The_site_finds_out_the_hash_of_its_own_original()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        var renamed = rig.Bytes("renamed.mp4", 8 * Mib, 1);
        rig.Site.HasWeb(renamed, "the first name.mp4").Original = await EdgesOf(renamed);
        rig.Site.HashesTake = 2;
        rig.Pair();
        await rig.SettleAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal(MatchedBy.Edges, rig.File("renamed.mp4").Matched);
        Assert.InRange(disk.Read["renamed.mp4"], 1, 2 * Mib);
    }

    [Fact]
    public async Task Without_an_original_the_size_and_duration_say_it_and_a_person_may_know_better()
    {
        using var rig = new Rig();
        rig.Site.HasWeb(Video(rig, "lesson.mp4", 600, 3 * Mib, 1), "first name.mp4").Seconds = 600.4;
        rig.Site.HasWeb(Video(rig, "longer.mp4", 900, 3 * Mib + 1, 2), "another.mp4").Seconds = 600;
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["longer.mp4"], rig.Site.Made);
        Assert.Equal((FolderFileState.OnChannel, MatchedBy.Duration), (rig.File("lesson.mp4").State, rig.File("lesson.mp4").Matched));
        Assert.Empty(rig.Hashed);

        rig.Folders.Decide(rig.View.Pair.Id, ["lesson.mp4"], upload: true);
        await rig.RunAsync();
        Assert.Equal(["longer.mp4", "lesson.mp4"], rig.Site.Made);
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal(2, rig.Site.Made.Count);
        Assert.Equal((FolderFileState.OnChannel, MatchedBy.None), (rig.File("lesson.mp4").State, rig.File("lesson.mp4").Matched));
    }

    [Fact]
    public async Task What_nothing_can_tell_is_a_persons_to_decide()
    {
        using var rig = new Rig();
        // Neither side says how long it is
        rig.Site.HasWeb(rig.Bytes("a.mp4", 3 * Mib, 1), "first.mp4");
        // The channel does not know a size: the title, and a duration that agrees or is missing
        rig.Site.Webs.Add(new() { Id = "old-1", Title = "The night journey", Seconds = 604 });
        rig.Site.Webs.Add(new() { Id = "old-2", Title = "Patience" });
        rig.Site.Webs.Add(new() { Id = "old-3", Title = "Gratitude", Seconds = 100 });
        Video(rig, "The night journey.mp4", 600, 3_000, 2);
        Video(rig, "Patience.mp4", 600, 3_100, 3);
        Video(rig, "Gratitude.mp4", 600, 3_200, 4);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["Gratitude.mp4"], rig.Site.Made);
        Assert.Equal(["a.mp4", "Patience.mp4", "The night journey.mp4"], rig.Folders.Files(rig.View.Pair.Id, f => f.State == FolderFileState.Unclear).Select(f => f.Path));
        Assert.Equal((3, 3), (rig.View.ToDecide, rig.View.Pair.Result!.Unclear.Files));

        rig.Folders.Decide(rig.View.Pair.Id, ["a.mp4"], upload: true);
        rig.Folders.Decide(rig.View.Pair.Id, ["Patience.mp4", "The night journey.mp4"], upload: false);
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(["Gratitude.mp4", "a.mp4"], rig.Site.Made);
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal((2, 0), (rig.Site.Made.Count, rig.View.ToDecide));
    }

    private static void Old(Rig rig, string id, string title, double? seconds, string? name = null) => rig.Site.Webs.Add(new() { Id = id, Title = title, Seconds = seconds, Name = name });

    [Fact]
    public async Task Of_a_video_of_unknown_size_the_same_name_and_length_say_that_it_is_there()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        Old(rig, "old-1", "Zakat on trade goods", 600);
        Old(rig, "old-2", "أحكام الصيام", 700);
        Old(rig, "old-3", "Something else", 800, "Lesson-07_Patience.mov");
        Video(rig, "Zakat  on trade-goods (1).mp4", 600, 6 * Mib, 1);
        Video(rig, "احكام الصِّيام.mp4", 701, 6 * Mib + 1, 2);
        Video(rig, "lesson 07 patience.mp4", 800, 6 * Mib + 2, 3);
        Video(rig, "new.mp4", 300, 6 * Mib + 3, 4);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.Equal((3, 1, 0, 0), Found(rig));
        Assert.Equal(3, rig.View.Pair.Result!.ByLength.Files);
        var file = rig.File("Zakat  on trade-goods (1).mp4");
        Assert.Equal((FolderFileState.OnChannel, MatchedBy.NameLength, "old-1", "Zakat on trade goods", 600.0), (file.State, file.Matched, file.VideoId, file.LikeName, file.LikeSeconds));
        // A few bytes said it
        Assert.DoesNotContain(rig.Hashed, f => f != "new.mp4");
        Assert.InRange(disk.Read["lesson 07 patience.mp4"], 1, 1_000);

        // It stays so, and a person may know better
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Single(rig.Site.Made);
        rig.Folders.Decide(rig.View.Pair.Id, ["Zakat  on trade-goods (1).mp4"], upload: true);
        Assert.Equal((3, 1, 2), (rig.View.Pair.Result!.There.Files, rig.View.Pair.Result!.New.Files, rig.View.Pair.Result!.ByLength.Files));
        await rig.RunAsync();
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal(["new.mp4", "Zakat  on trade-goods (1).mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task What_may_be_a_video_of_unknown_size_never_goes_up_by_itself()
    {
        using var rig = new Rig();
        Old(rig, "length", "The first title", 600);
        Old(rig, "two-1", "Friday questions", 700);
        Old(rig, "two-2", "Friday Questions", 700);
        Old(rig, "files", "Opening words", 800);
        Old(rig, "unknown", "Rights of the neighbour", null);
        Old(rig, "nearly", "Visiting the sick", 904);
        Video(rig, "renamed.mp4", 600, 3_001, 1);
        Video(rig, "Friday questions.mp4", 700, 3_002, 2);
        Video(rig, "a/Opening words.mp4", 800, 3_003, 3);
        Video(rig, "b/Opening words.mp4", 800, 3_004, 4);
        Video(rig, "The rights of the neighbour.mp4", 1_000, 3_005, 5);
        Video(rig, "Visiting the sick.mp4", 900, 3_006, 6);
        rig.Bytes("does not say.mp4", 3_007, 7);
        Video(rig, "new.mp4", 1_200, 3_008, 8);
        rig.Pair();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        (Likeness, string?) Why(string path) => (rig.File(path).MayBe, rig.File(path).VideoId);
        Assert.Equal((Likeness.Length, "length"), Why("renamed.mp4"));
        Assert.Equal(Likeness.Several, Why("Friday questions.mp4").Item1);
        Assert.Equal((Likeness.Several, "files"), Why("a/Opening words.mp4"));
        Assert.Equal((Likeness.Several, "files"), Why("b/Opening words.mp4"));
        Assert.Equal((Likeness.NoLength, "unknown"), Why("The rights of the neighbour.mp4"));
        Assert.Equal((Likeness.NearLength, "nearly"), Why("Visiting the sick.mp4"));
        Assert.Equal((Likeness.FileNoLength, null), Why("does not say.mp4"));
        Assert.Equal((7, 7), (rig.View.ToDecide, rig.View.Pair.Result!.Unclear.Files));

        // One answer for many: they are there, and stay so
        rig.Folders.Decide(rig.View.Pair.Id, rig.Folders.Files(rig.View.Pair.Id, f => f.NeedsDecision).Select(f => f.Path).ToList(), upload: false);
        Assert.Equal((0, 6, 1), (rig.View.ToDecide, rig.View.Pair.Result!.There.Files, rig.View.LeftOut));
        Assert.Equal(MatchedBy.Person, rig.File("renamed.mp4").Matched);
        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal((1, 0), (rig.Site.Made.Count, rig.View.ToDecide));
    }

    [Fact]
    public async Task A_video_that_another_file_is_holds_nothing_else_back()
    {
        using var rig = new Rig();
        Old(rig, "old", "Opening words", 600);
        Video(rig, "another of the same length.mp4", 600, 3_001, 1);
        Video(rig, "Opening words.mp4", 600, 3_002, 2);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["another of the same length.mp4"], rig.Site.Made);
        Assert.Equal(MatchedBy.NameLength, rig.File("Opening words.mp4").Matched);
        // One that comes later with that name and length, or a copy of that file, is not certain
        Video(rig, "later/Opening words.mp4", 600, 3_003, 3);
        File.Copy(rig.At("Opening words.mp4"), rig.At("copied under another name.mp4"));
        await rig.PassAsync(TimeSpan.FromMinutes(6));
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Single(rig.Site.Made);
        Assert.Equal(["copied under another name.mp4", "later/Opening words.mp4"], rig.Folders.Files(rig.View.Pair.Id, f => f.State == FolderFileState.Unclear).Select(f => f.Path));
    }

    /// <summary>500 old videos of about ten minutes; the numbers a person would see.</summary>
    [Fact]
    public async Task An_old_channel_leaves_few_questions_when_most_names_are_the_same()
    {
        using var rig = new Rig();
        var random = new Random(7);
        for (var n = 0; n < 500; n++)
        {
            var seconds = random.Next(300, 901);
            Old(rig, $"old-{n:000}", $"Lesson {n:000}", seconds);
            Video(rig, n % 10 == 0 ? $"Recording {n}.mp4" : $"lesson_{n:000}.mp4", seconds, 3_000 + n, n);
        }
        for (var n = 0; n < 40; n++) Video(rig, $"new {n}.mp4", random.Next(300, 901), 4_000 + n, 1_000 + n);
        rig.Pair();
        await rig.SettleAsync();
        var result = rig.View.Pair.Result!;
        Assert.Equal(450, result.ByLength.Files);
        // The 50 with another name, and the few new ones that happen to be as long as one of those
        Assert.InRange(result.Unclear.Files, 50, 65);
        Assert.Equal(540, result.There.Files + result.Unclear.Files + result.New.Files);
        Assert.All(rig.Site.Made, name => Assert.StartsWith("new ", name));
    }

    [Theory]
    [InlineData("Lesson 1.mp4", "lesson_1", true)]
    [InlineData("Lesson 1 1.mp4", "Lesson 11", false)]
    [InlineData("Lesson ٣.mp4", "lesson 3", true)]
    [InlineData("Lesson 3. Patience", "Lesson 3 - Patience.mov", true)]
    [InlineData("talk (1).mp4", "talk", true)]
    [InlineData("talk (1).mp4", "talk (2).mp4", false)]
    [InlineData("talk [dQw4w9WgXcQ].mp4", "Talk", true)]
    [InlineData("إلى مكّة المكرمـة.mp4", "الي مكه المكرمه", true)]
    [InlineData("سؤال.mp4", "سوال", true)]
    [InlineData("Café.mp4", "CAFE", true)]
    [InlineData("???.mp4", "!!!", false)]
    public void Names_are_compared_by_their_letters_and_digits(string file, string title, bool same) =>
        Assert.Equal(same, VideoNames.Same(VideoNames.Forms(file), VideoNames.Forms(title)));

    [Theory]
    [InlineData("The rights of the neighbour", "Rights of the neighbour", true)]
    [InlineData("Fiqh of fasting, lesson 1", "Fiqh of fasting, lesson 2", false)]
    [InlineData("Patience", "Gratitude", false)]
    [InlineData("Making up missed prayers", "Making up missed prayer", true)]
    public void Similar_names_have_the_same_numbers(string one, string other, bool alike) =>
        Assert.Equal(alike, VideoNames.Alike(VideoNames.Forms(one), VideoNames.Forms(other)));

    [Fact]
    public async Task The_same_size_with_other_content_and_the_same_name_with_another_size_are_new()
    {
        using var rig = new Rig();
        rig.Site.Has(Channel, rig.Bytes("size.mp4", 5_000, 1), sha: new string('a', 64)).Name = "other.mp4";
        rig.Site.Has(Channel, rig.Bytes("name.mp4", 6_000, 2), sha: new string('b', 64)).Size = 6_001;
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal(["name.mp4", "size.mp4"], rig.Site.Made.Order());
        // Only the one with the size of something there was read
        Assert.Equal(["size.mp4"], rig.Hashed);
    }

    [Fact]
    public async Task Two_files_with_one_size_and_name_are_not_guessed_between()
    {
        using var rig = new Rig();
        var one = rig.Bytes("one/lesson.mp4", 5_000, 1);
        rig.Bytes("two/lesson.mp4", 5_000, 2);
        rig.Site.Has(Channel, one);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((FolderFileState.OnChannel, MatchedBy.None), (rig.File("one/lesson.mp4").State, rig.File("one/lesson.mp4").Matched));
        Assert.Single(rig.Site.Made);
        Assert.Equal(["one/lesson.mp4", "two/lesson.mp4"], rig.Hashed.Order());
    }

    [Theory]
    [InlineData("deleted", 0, FolderFileState.Deleted)]
    [InlineData("needs_file", 1, FolderFileState.OnChannel)]
    [InlineData("unfinished", 1, FolderFileState.OnChannel)]
    public async Task A_record_that_is_not_there_is_never_matched_by_size_and_name(string video, int made, FolderFileState state)
    {
        using var rig = new Rig();
        rig.Site.Has(Channel, rig.Bytes("a.mp4", 5_000, 1), video);
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((made, state), (rig.Site.Made.Count, rig.File("a.mp4").State));
        Assert.Equal(MatchedBy.None, rig.File("a.mp4").Matched);
    }

    [Fact]
    public async Task A_site_that_cannot_list_every_video_gets_nothing_until_it_can()
    {
        using var rig = new Rig();
        rig.Site.NoVideos = true;
        // Uploaded on the site: the list of imported files does not have it
        rig.Site.HasWeb(rig.Bytes("a.mp4", 5_000, 1));
        rig.Bytes("new.mp4", 6_000, 2);
        rig.Pair();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal((FolderProblem.ServerOld, false), (rig.View.Problem, rig.View.CountsKnown));
        Assert.Empty(rig.Site.Made);
        Assert.Empty(rig.Queue.Items);
        rig.Site.NoVideos = false;
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal((FolderProblem.None, true), (rig.View.Problem, rig.View.CountsKnown));
        Assert.Equal(["new.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_list_that_fails_or_has_gaps_lets_nothing_new_go_up()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        var web = rig.Site.HasWeb(rig.Bytes("a.mp4", 5_000, 1));
        rig.Bytes("new.mp4", 6_000, 2);
        rig.Site.RefuseVideos = (HttpStatusCode.ServiceUnavailable, "busy");
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromMinutes(2));
        Assert.Equal((FolderProblem.SiteUnreachable, 0), (rig.View.Problem, rig.Queue.Items.Count));

        (rig.Site.RefuseVideos, web.Is) = (null, "unknown");
        await rig.PassAsync(TimeSpan.FromMinutes(2));
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal((FolderProblem.ListIncomplete, 0), (rig.View.Problem, rig.Queue.Items.Count));

        web.Is = "there";
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(FolderProblem.None, rig.View.Problem);
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.Equal(MatchedBy.Name, rig.File("a.mp4").Matched);
    }

    [Fact]
    public async Task A_file_that_comes_later_is_compared_with_what_the_channel_has_by_then()
    {
        using var rig = new Rig();
        rig.Pair();
        await rig.SettleAsync();
        var lists = rig.Site.Lists;
        await rig.RegularAsync();
        // Nothing new, nothing asked
        Assert.Equal(lists, rig.Site.Lists);
        rig.Site.HasWeb(rig.Bytes("uploaded on the site.mp4", 5_000, 1));
        rig.Bytes("new.mp4", 6_000, 2);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.Equal(lists + 1, rig.Site.Lists);
        Assert.Equal(FolderFileState.OnChannel, rig.File("uploaded on the site.mp4").State);
        // What the first check found stays as it was
        Assert.Equal((0, 0, 0, 0), Found(rig));
    }

    [Fact]
    public async Task What_an_earlier_version_queued_is_compared_before_it_goes_up()
    {
        using var rig = new Rig();
        var there = rig.Bytes("there.mp4", 5_000, 1);
        rig.Bytes("new.mp4", 6_000, 2);
        rig.Pair();
        await rig.RunAsync();
        rig.Clock.Pass(TimeSpan.FromSeconds(61));
        await rig.Folders.TickAsync();
        Assert.Equal((2, 0), (rig.Queue.Items.Count, rig.Site.Made.Count));
        var id = rig.View.Pair.Id;
        // As that version left it: queued, not begun, and nothing says it was compared
        rig.Close();
        rig.ForgetChecked();
        rig.Site.HasWeb(there);
        rig.Open();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.Equal(MatchedBy.Name, rig.Folders.Files(id, f => f.Path == "there.mp4").Single().Matched);
    }

    [Fact]
    public async Task A_first_check_an_earlier_version_left_half_done_gives_its_numbers_at_once_and_reads_nothing_again()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        // Under other names, so that only their content says it
        for (var n = 1; n <= 4; n++) rig.Site.Has(Channel, rig.Bytes($"{n}.mp4", 5 * Mib + n, n)).Name = $"first {n}.mp4";
        for (var n = 5; n <= 6; n++) rig.Site.Has(Channel, rig.Bytes($"{n}.mp4", 5 * Mib + n, n));
        rig.Bytes("new.mp4", 4 * Mib, 9);
        disk.Stop = ("3.mp4", 3 * Mib);
        rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        rig.Close();
        await check;
        rig.HalfDoneBefore();
        rig.Hashed.Clear();
        disk.Read.Clear();
        disk.Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Open();
        Assert.False(rig.View.Pair.FirstCheckDone);
        Assert.Equal(2, rig.Folders.Files(rig.View.Pair.Id, f => f.Sha256 is not null).Count);

        // It stands still at the third file again: the numbers are there by then
        check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(rig.View.CountsKnown);
        Assert.Equal((4, 1, 2, 0), Found(rig));
        Assert.Equal(["3.mp4"], rig.Hashed);
        rig.Close();
        await check;
        disk.Stop = null;
        rig.Open();
        await rig.SettleAsync();
        Assert.Equal((6, 0, 0), (rig.View.Pair.Result!.There.Files, rig.View.Comparing, rig.View.ToDecide));
        Assert.Equal(["new.mp4"], rig.Site.Made);
        Assert.DoesNotContain(rig.Hashed, f => f is not ("3.mp4" or "4.mp4"));
        Assert.All(new[] { "1.mp4", "2.mp4", "5.mp4", "6.mp4" }, f => Assert.False(disk.Read.ContainsKey(f), f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_an_earlier_version_uploaded_stays_on_the_channel(bool recheck)
    {
        using var rig = new Rig();
        for (var n = 1; n <= 4; n++) rig.Bytes($"{n}.mp4", 5_000 + n, n);
        rig.Pair(askTitles: false);
        await rig.SettleAsync();
        Assert.Equal(4, rig.Site.Made.Count);
        var id = rig.View.Pair.Id;
        rig.Close();
        rig.ForgetChecked();
        rig.Hashed.Clear();
        // The site knows less of three of them by now: no size and no name, and of one not even that it was imported
        rig.Site.Of(rig.At("2.mp4"))!.Bare = true;
        rig.Site.Of(rig.At("3.mp4"))!.Name = "";
        var gone = rig.Site.Of(rig.At("4.mp4"))!;
        rig.Site.Items.Remove(gone);
        rig.Site.Webs.Add(new() { Id = gone.Video });
        rig.Open();
        if (recheck) rig.Folders.FullRecheck();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.All(rig.Folders.Files(id, _ => true), f => Assert.Equal((FolderFileState.OnChannel, false), (f.State, f.InDoubt)));
        Assert.Equal((4, 4, 0, 0), (rig.Site.Made.Count, rig.View.Uploaded, rig.View.Waiting, rig.View.ToDecide));
        Assert.Empty(rig.Hashed);
        if (recheck) Assert.Equal((4, 0, 0, 0), Found(rig));
    }

    [Fact]
    public async Task While_the_list_has_gaps_uploads_that_were_going_carry_on_and_it_recovers_by_itself()
    {
        using var rig = new Rig { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        for (var n = 1; n <= 6; n++) rig.Bytes($"going {n}.mp4", 5_000 + n, n);
        rig.Pair();
        await rig.SettleAsync();
        // Some go up, and the others wait for their turn
        Assert.Equal(6, rig.Queue.Items.Count);
        Assert.Contains(rig.Queue.Items, i => i.Phase == ItemPhase.Running);
        var web = rig.Site.HasWeb(rig.Bytes("on the site.mp4", 7_000, 7));
        web.Is = "unknown";
        rig.Bytes("later.mp4", 8_000, 8);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Equal((FolderProblem.ListIncomplete, 6), (rig.View.Problem, rig.Queue.Items.Count));

        rig.Gate.SetResult();
        rig.Gate = null;
        await rig.DrainAsync();
        for (var n = 0; n < 5; n++) await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(FolderProblem.ListIncomplete, rig.View.Problem);
        Assert.Equal(Enumerable.Range(1, 6).Select(n => $"going {n}.mp4"), rig.Site.Made.Order());
        Assert.Equal(6, rig.View.Uploaded);

        web.Is = "there";
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(FolderProblem.None, rig.View.Problem);
        Assert.Equal(7, rig.Site.Made.Count);
        Assert.Contains("later.mp4", rig.Site.Made);
        Assert.Equal(MatchedBy.Name, rig.File("on the site.mp4").Matched);
    }

    [Fact]
    public async Task What_is_new_goes_up_while_the_doubtful_ones_are_still_read()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        rig.Site.Has(Channel, rig.Bytes("doubtful.mp4", 6 * Mib, 1), sha: new string('a', 64)).Name = "other.mp4";
        rig.Bytes("new.mp4", 5_000, 2);
        disk.Stop = ("doubtful.mp4", 3 * Mib);
        rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The numbers are there, and only the one is being compared
        Assert.True(rig.View.CountsKnown);
        Assert.Equal((0, 1, 1, 0), Found(rig));
        Assert.Equal((1, 1), (rig.View.Waiting, rig.View.Comparing));
        rig.Clock.Pass(TimeSpan.FromSeconds(61));
        // The check gives way by itself
        await check.WaitAsync(TimeSpan.FromSeconds(60));
        disk.Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await rig.DrainAsync();
        Assert.Equal(["new.mp4"], rig.Site.Made);
        disk.Stop = null;
        await rig.Folders.PauseAsync(rig.View.Pair.Id);
        await check;
        rig.Folders.Resume(rig.View.Pair.Id);
        await rig.RunAsync();
        Assert.Equal(["new.mp4", "doubtful.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_doubtful_file_that_cannot_be_read_does_not_go_up()
    {
        using var rig = new Rig();
        var path = rig.Bytes("a.mp4", 5_000, 1);
        rig.Site.Has(Channel, path).Name = "other.mp4";
        var busy = new BusyDisk { Busy = "a.mp4" };
        rig.Close();
        rig.Disk = busy;
        rig.Open();
        rig.Pair();
        await rig.SettleAsync();
        await rig.RegularAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal((1, 0), (rig.View.Comparing, rig.View.Waiting));
        busy.Busy = null;
        await rig.RegularAsync();
        Assert.Equal((0, 0, 1), (rig.Site.Made.Count, rig.View.Comparing, rig.View.Uploaded));
    }

    /// <summary>A file another program holds.</summary>
    private sealed class BusyDisk : AlUmmahNow.ToolsCore.Import.Sources.ISourceFileSystem
    {
        private readonly AlUmmahNow.ToolsCore.Import.Sources.SourceFileSystem _disk = new();
        public string? Busy;
        public AlUmmahNow.ToolsCore.Import.Sources.SourceStat Stat(string path) => _disk.Stat(path);
        public bool RootAnswers(string path) => _disk.RootAnswers(path);
        public bool FolderExists(string path) => _disk.FolderExists(path);
        public AlUmmahNow.ToolsCore.Import.Sources.OpenedSource Open(string path) => Path.GetFileName(path) == Busy ? throw new IOException("Used by another process", unchecked((int)0x80070020)) : _disk.Open(path);
    }

    [Fact]
    public async Task A_full_recheck_reads_whole_what_was_only_recognised_and_tells_the_site_the_hash()
    {
        using var rig = new Rig();
        var item = rig.Site.Has(Channel, rig.Bytes("a.mp4", 5 * Mib, 1));
        rig.Site.Has(Channel, rig.Bytes("b.mp4", 5 * Mib + 1, 2), sha: new string('b', 64));
        rig.Pair();
        await rig.SettleAsync();
        Assert.Equal((MatchedBy.Name, MatchedBy.Name), (rig.File("a.mp4").Matched, rig.File("b.mp4").Matched));
        Assert.Empty(rig.Hashed);

        rig.Folders.FullRecheck();
        await rig.SettleAsync();
        Assert.Equal(["a.mp4", "b.mp4"], rig.Hashed.Order());
        Assert.Equal((MatchedBy.None, Temp.Sha(rig.At("a.mp4"))), (rig.File("a.mp4").Matched, rig.File("a.mp4").Sha256));
        Assert.Equal((item.Id, item.Sha, await EdgesOf(rig.At("a.mp4"))), Assert.Single(rig.Site.Told));
        // The same size and name, and another video after all
        Assert.Equal(["b.mp4"], rig.Site.Made);
    }

    [Fact]
    public async Task A_recognised_file_that_moves_stays_known_and_one_that_changes_is_asked_about()
    {
        using var rig = new Rig();
        rig.Site.HasWeb(rig.Bytes("a.mp4", 5_000, 1));
        rig.Site.HasWeb(rig.Bytes("b.mp4", 6_000, 2));
        rig.Pair();
        await rig.SettleAsync();
        File.Move(rig.At("a.mp4"), rig.At("renamed.mp4"));
        rig.Bytes("b.mp4", 6_500, 3);
        await rig.RegularAsync();
        await rig.PassAsync(TimeSpan.FromSeconds(61));
        Assert.Empty(rig.Site.Made);
        Assert.Equal((FolderFileState.OnChannel, FolderFileState.Changed), (rig.File("renamed.mp4").State, rig.File("b.mp4").State));
    }

    [Fact]
    public async Task A_restart_in_the_middle_keeps_what_was_read_and_matches_the_rest()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        for (var n = 1; n <= 3; n++) rig.Site.Has(Channel, rig.Bytes($"{n}.mp4", 5 * Mib, n)).Name = $"first {n}.mp4";
        rig.Site.HasWeb(rig.Bytes("known.mp4", 4 * Mib, 9));
        disk.Stop = ("2.mp4", 3 * Mib);
        rig.Pair();
        var check = rig.Folders.TickAsync();
        await disk.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        rig.Close();
        await check;
        disk.Stop = null;
        rig.Open();
        await rig.SettleAsync();
        Assert.Empty(rig.Site.Made);
        Assert.Equal((4, 0, 0, 0), Found(rig));
        Assert.Single(rig.Hashed, "1.mp4");
        Assert.False(disk.Read.ContainsKey("known.mp4"));
    }

    /// <summary>Before: a file of a size the channel has was read whole. The numbers are for whoever compares versions.</summary>
    [Fact]
    public async Task A_large_folder_is_compared_in_the_time_of_two_lists()
    {
        var (rig, disk) = Counting();
        using var _ = rig;
        const int count = 2_000;
        for (var n = 0; n < count; n++)
        {
            var path = rig.At($"lesson {n:0000}.mp4");
            using (var file = File.Create(path)) file.SetLength(1_500L * Mib + n);
            rig.Site.Webs.Add(new() { Id = $"web-{n:0000}", Size = 1_500L * Mib + n, Name = Path.GetFileName(path) });
        }
        rig.Pair();
        var watch = Stopwatch.StartNew();
        await rig.Folders.TickAsync();
        Assert.Equal((count, 0, 0, 0), Found(rig));
        Assert.Equal(0, disk.Read.Values.Sum());
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(1), $"It took {watch.Elapsed}");
    }

    [Theory]
    [InlineData(600)]
    [InlineData(7_265)]
    public async Task An_MP4_says_how_long_it_is(int seconds)
    {
        using var rig = new Rig();
        await using var file = File.OpenRead(Video(rig, "a.mp4", seconds, 100_000, 1));
        Assert.Equal(seconds, await VideoLength.ReadAsync(file, file.Length, CancellationToken.None));
    }

    [Fact]
    public async Task A_Matroska_file_says_how_long_it_is_and_noise_does_not()
    {
        static byte[] Element(byte[] id, byte[] content) => [.. id, (byte)(0x80 | content.Length), .. content];
        var duration = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(duration, 90_500);
        byte[] file = [.. Element([0x1A, 0x45, 0xDF, 0xA3], [1, 2, 3]), .. Element([0x18, 0x53, 0x80, 0x67], Element([0x15, 0x49, 0xA9, 0x66], [.. Element([0x2A, 0xD7, 0xB1], [0x0F, 0x42, 0x40]), .. Element([0x44, 0x89], duration)]))];
        Assert.Equal(90.5, await VideoLength.ReadAsync(new MemoryStream(file), file.Length, CancellationToken.None));
        foreach (var broken in new[] { file[..20], new byte[40], [1, 2, 3], [] })
            Assert.Null(await VideoLength.ReadAsync(new MemoryStream(broken), broken.Length, CancellationToken.None));
    }
}
