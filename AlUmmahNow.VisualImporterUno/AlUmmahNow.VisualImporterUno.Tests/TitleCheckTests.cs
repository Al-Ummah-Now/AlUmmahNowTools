using System.Collections.Concurrent;
using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>"Check titles on the channel": what the site is asked, what is changed there, and what never is.</summary>
[Collection("CultureSensitive")]
public sealed class TitleCheckTests : IDisposable
{
    private sealed class Site : ITitleSite
    {
        public List<FolderFile> Files = [];
        public readonly ConcurrentQueue<string> Asked = new();
        public readonly List<(string Item, string Expected, string Snapshot, string Ar, string En)> Updated = [];
        public Func<string, ExistingPlaceholderTitle?> Find = hash => new("item-" + hash, "video-" + hash, hash, "snapshot-" + hash);
        public Func<ExistingPlaceholderTitle, Exception?> Refuse = _ => null;
        public HashSet<string> Away = [];

        public IReadOnlyList<FolderFile> OnChannel(string pair) => Files;
        public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) => paths.Where(p => !Away.Contains(p)).ToDictionary(p => p, p =>
            new ScannedVideo("/f/" + p, 5, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = Path.GetFileNameWithoutExtension(p) }, []));
        public Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct)
        {
            Assert.Equal("ch_seerah", channel);
            Asked.Enqueue(sha256);
            return Task.FromResult(Find(sha256));
        }
        public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel) => throw new NotSupportedException();
        public Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title)
        {
            if (Refuse(target) is { } why) throw why;
            Updated.Add((target.ItemId, target.Title!, target.Snapshot!, title.Ar, title.En));
            return Task.CompletedTask;
        }
    }

    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly Site _site = new();
    private readonly BlockingCollection<Action> _window = new();
    private readonly FolderPairRow _row = new("pair");

    public TitleCheckTests() => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    public void Dispose() => CultureInfo.CurrentUICulture = _culture;

    private FolderAskList List => _row.Fixes;

    private static FolderFile File(string name, string? hash = null) => new() { Path = name + ".mp4", Size = 5, State = FolderFileState.OnChannel, Sha256 = hash ?? name };

    private void ShowRow()
    {
        var pair = new FolderPair { Id = "pair", ChannelId = "ch_seerah", Folder = "/f", FirstCheckDone = true };
        _row.Show(new FolderSnapshot(new FolderPairView(pair, FolderProblem.None, FolderWork.None, false, null, null, 9, 9, 0, 0, 0, 0, false, true), [], [], null, [], false));
    }

    private async Task<TitleCheck> CheckAsync()
    {
        List.Post = _window.Add;
        List.Resume();
        var check = new TitleCheck(_site, "pair", "ch_seerah", () => { });
        ShowRow();
        List.Show(check);
        Settle();
        await check.RunAsync();
        ShowRow();
        Settle();
        return check;
    }

    private void Settle()
    {
        while (_window.TryTake(out var act, List.IsIdle ? 50 : 3_000)) act();
    }

    private static string Plain(string text) => text.Replace('\u00A0', ' ');

    [Fact]
    public void Nothing_is_shown_before_it_is_asked_for()
    {
        ShowRow();
        Assert.Equal((false, true), (List.IsShown, _row.CanCheckTitles));
    }

    [Fact]
    public async Task The_site_is_asked_once_and_only_about_files_with_a_number_as_their_title()
    {
        var titled = File("0005");
        titled.Answer = new FolderAnswer { TitleEn = "Given here" };
        var unread = File("0003");
        unread.Sha256 = null;
        _site.Files = [File("0001"), File("Zakah on Gold"), File("0002"), unread, File("0004"), titled];
        _site.Away = ["0004.mp4"];
        // The title there was written by somebody: the site says so with no title
        _site.Find = hash => hash == "0002" ? new("item", "video", null, null) : new("item-" + hash, "video-" + hash, hash, "snapshot");
        var check = await CheckAsync();
        Assert.Equal(["0001", "0002"], _site.Asked);
        Assert.Equal((5, 5, 2, false), (check.Total, check.Done, check.NotChecked, check.IsRunning));
        Assert.Equal("0001.mp4", Assert.Single(List.Rows).File.Path);
        Assert.Equal("On the channel without a real title: 1", List.Title);
        Assert.Contains("Not checked: 2", Plain(List.Body));
        Assert.Empty(_site.Updated);
    }

    [Fact]
    public async Task A_title_needs_both_languages_and_is_sent_with_what_the_site_had()
    {
        _site.Files = [File("0001")];
        await CheckAsync();
        var row = Assert.Single(List.Rows);
        Assert.Equal(("Use this title", "Leave it as it is", false, false, false), (row.SendText, row.LeaveText, row.HasAsItIs, row.HasTags, List.CanUploadAll));
        row.Video.SuggestedTitleEn = "Zakah on Gold";
        Assert.Equal((false, "Fill in both titles, each in its own language, to use them."), (row.CanSend, Plain(row.Video.TitleHint)));
        row.Video.SuggestedTitleAr = "زكاة الذهب";
        Assert.True(row.CanSend);
        await List.SendAsync(row);
        Assert.Equal([("item-0001", "0001", "snapshot-0001", "زكاة الذهب", "Zakah on Gold")], _site.Updated);
        ShowRow();
        Assert.Empty(List.Rows);
        Assert.Equal(("No title on the channel needs a change", "Titles changed: 1"), (List.Title, Plain(List.Body)));
    }

    [Fact]
    public async Task A_title_written_on_the_site_meanwhile_stays_and_another_failure_gives_the_video_back()
    {
        _site.Files = [File("0001"), File("0002")];
        _site.Refuse = target => target.ItemId == "item-0001" ? new ImportApiException(409, "title_changed", "") : new ImportApiException(500, "server_error", "");
        await CheckAsync();
        foreach (var row in List.Rows) (row.Video.SuggestedTitleAr, row.Video.SuggestedTitleEn) = ("زكاة الذهب", "Zakah on Gold");
        await List.SendAsync(List.Rows[0]);
        Assert.False(List.HasError);
        Assert.Contains("changed on the site meanwhile: 1", Plain(List.Body));
        await List.SendAsync(List.Rows[0]);
        Settle();
        Assert.StartsWith("The title couldn’t be changed.", Plain(List.Error));
        Assert.Equal(("0002.mp4", "Zakah on Gold"), (Assert.Single(List.Rows).File.Path, List.Rows[0].Video.SuggestedTitleEn));
        Assert.Empty(_site.Updated);
    }

    [Fact]
    public async Task Left_as_it_is_changes_nothing_and_closing_takes_the_list_away()
    {
        _site.Files = [File("0001"), File("0002")];
        await CheckAsync();
        await List.LeaveOutAsync(List.Rows[0]);
        ShowRow();
        Settle();
        Assert.Equal("0002.mp4", Assert.Single(List.Rows).File.Path);
        Assert.Empty(_site.Updated);
        List.Show((TitleCheck?)null);
        Assert.Equal((false, 0), (List.IsShown, List.Rows.Count));
    }

    [Fact]
    public async Task A_check_that_the_site_ends_says_so_and_keeps_what_was_found()
    {
        _site.Files = [File("0001"), File("0002"), File("0003")];
        _site.Find = hash => hash == "0002" ? throw new ImportApiException(403, "forbidden", "") : new("item", "video", hash, "snapshot");
        var check = await CheckAsync();
        Assert.Equal((false, 1, 1), (check.IsRunning, check.Done, List.Rows.Count));
        Assert.NotNull(check.Error);
        Assert.Equal(2, _site.Asked.Count);
    }
}
