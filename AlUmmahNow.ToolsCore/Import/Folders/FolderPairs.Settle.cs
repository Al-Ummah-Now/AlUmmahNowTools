using System.Text;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>
/// Which files of a folder the channel has already. Its list and the folder's say it for most of them at once, by size and name.
/// Only files that stay in doubt are looked at further, with as little reading as says it, while the others go up.
/// </summary>
public sealed partial class FolderPairs
{
    /// <summary>The site has so long to find out the hashes it was asked for</summary>
    private static readonly TimeSpan SiteWait = TimeSpan.FromMinutes(10);
    internal TimeSpan AskAgainEvery { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>The site has no route for hashes from here: it is an older one</summary>
    private bool _tellsNothing;

    // ---------------------------------------------------------------- From the two lists alone

    private async Task<ChannelIndex> ChannelAsync(Live live, CancellationToken ct)
    {
        var id = live.Pair.ChannelId;
        var (files, videos) = (new List<ChannelFile>(), new List<ChannelVideo>());
        void Say() => Show(live, FolderWork.ReadingChannel, new FolderProgress.Found(Math.Max(files.Count, videos.Count)));

        async Task FilesAsync()
        {
            string? after = null;
            do
            {
                var page = await _api.ListChannelFilesAsync(id, after, ct: ct).ConfigureAwait(false);
                lock (files) files.AddRange(page.Files);
                after = page.Next;
                Say();
            } while (after is not null);
        }

        async Task VideosAsync()
        {
            string? after = null;
            do
            {
                var page = await _api.ListChannelVideosAsync(id, after, ct: ct).ConfigureAwait(false);
                // One the site could not read just now is asked for once more
                if (page.Videos.Any(v => v.Video == "unknown")) page = await _api.ListChannelVideosAsync(id, after, ct: ct).ConfigureAwait(false);
                videos.AddRange(page.Videos);
                after = page.Next;
                Say();
            } while (after is not null);
        }

        await Task.WhenAll(FilesAsync(), VideosAsync()).ConfigureAwait(false);
        ChannelIndex index;
        lock (_gate)
        {
            var ours = live.Files.Values.Where(f => f is { State: FolderFileState.OnChannel, Matched: MatchedBy.None, Sha256: not null, VideoId: not null }).GroupBy(f => f.VideoId!).ToDictionary(g => g.Key, g => g.First());
            index = new ChannelIndex(files, videos, ours);
        }
        // Taken for new, a file could go up a second time
        if (index.IsIncomplete) throw new ListIncompleteException();
        lock (_gate) live.Listed = (index, _time.GetUtcNow());
        return index;
    }

    /// <summary>For so long the channel's list counts for files that come one after the other</summary>
    private static readonly TimeSpan ListedFor = TimeSpan.FromMinutes(5);

    /// <summary>
    /// After the first check: files that came since are compared with what the channel has by now, also what was uploaded on the site,
    /// before they go up. Nothing is asked while nothing new is ready.
    /// </summary>
    private async Task NewFilesAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        bool Asks(FolderFile f) => !f.Gone && !WaitsForTitle(live.Pair, f) && listing.Videos.ContainsKey(f.Path)
            && (f.InDoubt ? f.IsCompared && live.Channel is null : !f.Checked && (f.State == FolderFileState.New || f.State == FolderFileState.Arriving && Still(f)));

        ChannelIndex? index;
        lock (_gate)
        {
            if (!live.Files.Values.Any(Asks)) return;
            index = live.Listed is { } listed && _time.GetUtcNow() - listed.At < ListedFor ? listed.Index : null;
        }
        index ??= await ChannelAsync(live, ct).ConfigureAwait(false);
        var tables = new Dictionary<string, MetadataCsv?>();
        lock (_gate)
        {
            var here = Here(live);
            var asked = live.Files.Values.Where(Asks).ToList();
            foreach (var file in asked)
            {
                Look(live.Pair, file, index, here);
                Describe(live, file, listing, tables);
            }
            if (live.Files.Values.Any(f => f.IsCompared)) live.Channel = index;
            live.Doubts = live.Files.Values.Count(f => f.InDoubt);
            _store.SaveFiles(live.Pair.Id, asked, []);
            Recount(live);
        }
        Changed?.Invoke(live.Pair.Id);
    }

    /// <summary>The numbers of a full check that has not ended; an earlier one's stay as they were found.</summary>
    private void Recount(Live live)
    {
        if (!live.Pair.FullCheckWanted || live.Pair.Result is not { } result) return;
        live.Pair = live.Pair with { Result = Count(live, result) };
        _store.SavePair(live.Pair);
    }

    /// <summary>How many files here have the same size and name: which of them the channel has would be a guess</summary>
    private static Dictionary<(long, string?), int> Here(Live live) =>
        live.Files.Values.Where(f => !f.Gone && f.State != FolderFileState.Unusable).GroupBy(Twin).ToDictionary(g => g.Key, g => g.Count());

    private static readonly FolderFileState[] MayBeThere =
        [FolderFileState.Arriving, FolderFileState.New, FolderFileState.TakenOut, FolderFileState.Deleted, FolderFileState.LeftOut, FolderFileState.Unclear];

    /// <summary>The folder against the channel, without reading a file: what is known then is shown, and what is new goes up.</summary>
    private async Task FullAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        Show(live, FolderWork.ReadingChannel);
        var index = await ChannelAsync(live, ct).ConfigureAwait(false);

        var retry = new List<string>();
        var changed = new List<FolderFile>();
        var tables = new Dictionary<string, MetadataCsv?>();
        lock (_gate)
        {
            foreach (var file in live.Files.Values.Where(f => f is { Gone: false, State: FolderFileState.Unusable, Reason: "file_denied" })) Restart(file, _time.GetUtcNow());
            var here = Here(live);
            foreach (var file in live.Files.Values)
            {
                if (file.Gone)
                {
                    if (file.Found != FolderFound.None || file.SideFound || file.InfoFound || file.SideSend != SideSend.None || file.DateWanted || file.InDoubt) changed.Add(file);
                    (file.Found, file.SideFound, file.InfoFound, file.SideSend, file.DateWanted, file.InDoubt) = (FolderFound.None, false, false, SideSend.None, false, false);
                    continue;
                }
                changed.Add(file);
                file.InDoubt = false;
                if (file.State == FolderFileState.Queued)
                {
                    if (_queue.Find(file.QueueId ?? "") is { Phase: ItemPhase.Failed } failed)
                    {
                        file.Tries = 0;
                        retry.Add(failed.Id);
                    }
                }
                else if (file.State == FolderFileState.OnChannel || MayBeThere.Contains(file.State)) Look(live.Pair, file, index, here);
                Describe(live, file, listing, tables);
            }
            _store.SaveFiles(pair.Id, changed, []);
            var first = !live.Pair.FirstCheckDone || live.Pair.FirstCheckOpen;
            live.Channel = index;
            live.Doubts = live.Files.Values.Count(f => f.InDoubt);
            live.Pair = live.Pair with
            {
                Result = Count(live, new FolderResult(_time.GetUtcNow(), first, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None, FolderCount.None)
                    { OnChannel = index.Total }),
                FirstCheckDone = true,
                FirstCheckOpen = first,
                // Until nothing is in doubt any more, also across a restart
                FullCheckWanted = true,
            };
            _store.SavePair(live.Pair);
        }
        // Also one that failed on its captions alone
        retry.AddRange(_queue.Items.Where(i => i.PairId == pair.Id && i.Phase == ItemPhase.Failed && !retry.Contains(i.Id)).Select(i => i.Id));
        if (retry.Count > 0) _queue.RetryMany(retry);
        Changed?.Invoke(pair.Id);
    }

    private static (long, string?) Twin(FolderFile file) => (file.Size, ChannelIndex.NameOf(file.Path));

    /// <summary>Until a person answers, or the file answers by itself.</summary>
    private static bool WaitsForTitle(FolderPair pair, FolderFile file) => pair.AskTitles && file.AsksTitle && !file.AskIsOld;

    /// <summary>A file by what the channel's list says of it.</summary>
    private static void Look(FolderPair pair, FolderFile file, ChannelIndex index, Dictionary<(long, string?), int> here)
    {
        // The question does not stand any more
        if (file.Ask is { Title: true } && (file.AskIsOld || !pair.AskTitles)) file.Ask = null;
        // One that waits for a title may wait for weeks: whatever lets it go, it is compared again before it goes up
        file.Checked = file.Ask is not { Title: true };
        if (index.BySha(file.Sha256) is { } known)
        {
            Settle(file, known, MatchedBy.None);
            return;
        }
        if (file.IsMatched)
        {
            var there = index.ByVideo(file.VideoId);
            // The list of all videos does not have it any more
            if (there is null or { Is: "deleted" })
            {
                Settle(file, new ChannelEntry { Is = "deleted", ItemId = file.ItemId, VideoId = file.VideoId }, MatchedBy.None);
                return;
            }
            if (there.Counts && (there.Size == 0 || there.Size == file.MatchedSize)) return;
        }
        // It was uploaded from here, and the site no longer says of what file the video is
        else if (file.State == FolderFileState.OnChannel && index.ByVideo(file.VideoId) is { IsThere: true, Sha256: null } video && (video.Size == 0 || video.Size == file.Size)) return;
        // A changed file that was left: the channel has the earlier one
        if (file is { State: FolderFileState.LeftOut, LeftFrom: FolderFileState.Changed }) return;
        var may = MayBe(file, index);
        if (may.Find(e => e.IsThere && e.Edges is not null && e.Edges == file.Edges) is { } same)
        {
            Settle(file, same, MatchedBy.Edges);
            return;
        }
        var name = ChannelIndex.NameOf(file.Path);
        if (may.Where(e => e.Name == name).ToList() is [{ IsThere: true } only] && here.GetValueOrDefault(Twin(file)) == 1)
        {
            Settle(file, only, MatchedBy.Name);
            return;
        }
        Settle(file, null, MatchedBy.None);
        // How long it is takes a few bytes of the file, and says whether it can be a video of an unknown size
        file.InDoubt = may.Count > 0 || !IsDecided(file) && index.Unsized.Count > 0;
    }

    /// <summary>Files of the channel that this one may be.</summary>
    private static List<ChannelEntry> MayBe(FolderFile file, ChannelIndex index) => file.UploadAnyway ? [] : index.OfSize(file.Size).Where(e =>
        !(file.Sha256 is not null && e.Sha256 is not null)
        && !(file.AllowDeleted && e.Is == "deleted")
        && !(file.Edges is not null && e.Edges is not null && file.Edges != e.Edges)).ToList();

    /// <summary>A person said that it goes up.</summary>
    private static bool IsDecided(FolderFile file) => file.UploadAnyway || file.AllowDeleted;

    /// <summary>What a file is on the channel; null: nothing. The channel's list says it, or a comparison.</summary>
    private static void Settle(FolderFile file, ChannelEntry? entry, MatchedBy how)
    {
        file.InDoubt = false;
        switch (entry?.Is)
        {
            case "there" when file is { State: FolderFileState.LeftOut, LeftFrom: FolderFileState.Changed }:
                break;
            case "there":
                // Another video than the one that got its date
                if ((file.ItemId, file.VideoId) != (entry.ItemId, entry.VideoId)) (file.DateInfo, file.DateSent) = (null, null);
                (file.State, file.LeftFrom, file.ItemId, file.VideoId) = (FolderFileState.OnChannel, null, entry.ItemId, entry.VideoId);
                (file.Matched, file.MatchedSize) = (how, how == MatchedBy.None ? 0 : file.Size);
                (file.MayBe, file.LikeName, file.LikeSeconds) = (Likeness.None, how == MatchedBy.NameLength ? entry.Title ?? entry.Name : null, how == MatchedBy.NameLength ? entry.Seconds : null);
                if (how == MatchedBy.Edges) file.Edges = entry.Edges;
                break;
            case "deleted" when file.State is FolderFileState.OnChannel or FolderFileState.Unclear || file.State is FolderFileState.Arriving or FolderFileState.New && !file.AllowDeleted:
                file.State = FolderFileState.Deleted;
                (file.ItemId, file.VideoId, file.Matched, file.MatchedSize) = (entry.ItemId, entry.VideoId, MatchedBy.None, 0);
                break;
            // It never got there whole, or the channel does not know it
            case null when file.State is FolderFileState.OnChannel or FolderFileState.Unclear:
            case "needs_file" or "unfinished" when file.State is FolderFileState.OnChannel && file.QueueId is null || file.State is FolderFileState.Unclear:
                (file.State, file.ItemId, file.VideoId, file.Matched, file.MatchedSize) = (FolderFileState.New, null, null, MatchedBy.None, 0);
                break;
        }
    }

    /// <summary>What a full check says a file is, and what of it is still to be sent.</summary>
    private void Describe(Live live, FolderFile file, FolderListing listing, Dictionary<string, MetadataCsv?> tables)
    {
        if (file.State is not (FolderFileState.New or FolderFileState.Unusable)) file.Reason = null;
        file.Found = file.State switch
        {
            _ when file.IsCompared => FolderFound.None,
            FolderFileState.OnChannel or FolderFileState.Changing => FolderFound.There,
            FolderFileState.Unusable => FolderFound.Unusable,
            FolderFileState.Deleted => FolderFound.Deleted,
            FolderFileState.Changed => FolderFound.Changed,
            FolderFileState.Unclear => FolderFound.Unclear,
            FolderFileState.LeftOut or FolderFileState.TakenOut => FolderFound.None,
            _ => FolderFound.New,
        };
        (file.SideFound, file.InfoFound, file.SideSend, file.DateWanted) = (false, false, SideSend.None, false);
        // Only a video that was imported takes what is next to its file
        if (file.State != FolderFileState.OnChannel || file.ItemId is null || !listing.Videos.TryGetValue(file.Path, out var video)) return;
        if (video.Side == "") file.Side = "";
        else if (file.Side != video.Side) (file.SideFound, file.SideSend) = (true, SideSend.Wanted);
        var info = InfoOf(live.Pair, listing, video, tables);
        file.InfoFound = file.Info is not null && file.Info != info;
        file.Info = info;
        (file.DateWanted, file.DateTries) = (info.Length > 0 && info != file.DateInfo, 0);
        // One that waits in the queue reads the info files again when it is sent
        if (file.DateWanted && _queue.Find(file.QueueId ?? "")?.DateToSend is not null) file.DateWanted = false;
    }

    private static FolderResult Count(Live live, FolderResult result)
    {
        FolderCount Of(Func<FolderFile, bool> which)
        {
            var (files, bytes) = (0, 0L);
            foreach (var file in live.Files.Values)
            {
                if (file.Gone || !which(file)) continue;
                files++;
                bytes += file.Size;
            }
            return new FolderCount(files, bytes);
        }
        FolderCount Found(FolderFound found) => Of(f => f.Found == found);
        return result with
        {
            New = Found(FolderFound.New), There = Found(FolderFound.There), Unusable = Found(FolderFound.Unusable), Deleted = Found(FolderFound.Deleted),
            Changed = Found(FolderFound.Changed), Unclear = Found(FolderFound.Unclear), ByLength = Of(f => f.Found == FolderFound.There && f.Matched == MatchedBy.NameLength), SideFiles = Of(f => f.SideFound), InfoFiles = Of(f => f.InfoFound),
            Comparing = Of(f => f.IsCompared).Files, InFolder = Of(f => f.State != FolderFileState.Unusable).Files,
        };
    }

    // ---------------------------------------------------------------- What takes longer

    /// <summary>
    /// Files that changed, and those in doubt. It gives way when something else is due: the next check comes at once and goes on here,
    /// also in the middle of a file.
    /// </summary>
    private async Task SlowAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var began = _time.GetTimestamp();
        async Task Work()
        {
            await ChangedFilesAsync(live, stop.Token).ConfigureAwait(false);
            if (live.Channel is { } index) await DoubtsAsync(live, index, listing, stop.Token).ConfigureAwait(false);
        }
        var work = Work();
        while (await Task.WhenAny(work, Task.Delay(500, ct)).ConfigureAwait(false) != work)
            if (_time.GetElapsedTime(began) > Longer(TimeSpan.FromSeconds(10), live.Took) && IsDue(live)) stop.Cancel();
        try { await work.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            lock (_gate) live.Wanted = true;
        }
    }

    /// <summary>Something new is ready for the queue, the folder said something, or a person asked.</summary>
    internal bool IsDue(string id)
    {
        lock (_gate) return Find(id) is { } live && IsDue(live);
    }

    private bool IsDue(Live live)
    {
        lock (_gate)
            return NextOf(live) is { } next && next <= _time.GetUtcNow()
                || live.Files.Values.Any(f => f is { Gone: false, InDoubt: false, State: FolderFileState.New, Reason: null, QueueId: null, AsksTitle: false } or { Gone: false, DateWanted: true, State: FolderFileState.OnChannel });
    }

    /// <summary>Files that changed after they were uploaded and stand still now: the same content, or a person's to decide.</summary>
    private async Task ChangedFilesAsync(Live live, CancellationToken ct)
    {
        List<FolderFile> changed;
        lock (_gate) changed = live.Files.Values.Where(f => f.State == FolderFileState.Changing && !f.Gone && Still(f)).ToList();
        await ReadEachAsync(live, FolderWork.Rereading, changed, live.Reread, (file, seen, read) =>
        {
            lock (_gate)
            {
                if (file.State != FolderFileState.Changing || (file.Path, file.Size, file.ModifiedMs) != seen) return;
                // One that was not read whole before is still what it was recognised by, or not
                var same = file.Matched == MatchedBy.None ? read.Sha256 == file.Sha256 : file.Size == file.MatchedSize && (file.Edges is null || read.Edges == file.Edges);
                var known = live.Channel?.BySha(read.Sha256);
                if (same || known is { IsThere: true })
                {
                    (file.State, file.Sha256, file.Edges) = (FolderFileState.OnChannel, read.Sha256, read.Edges);
                    if (known is { IsThere: true }) Settle(file, known, MatchedBy.None);
                }
                else file.State = FolderFileState.Changed;
                live.Reread = (live.Reread.Files + 1, live.Reread.Bytes + file.Size);
                _store.SaveFiles(live.Pair.Id, [file], []);
            }
        }, ct).ConfigureAwait(false);
        live.Reread = default;
    }

    private bool Still(FolderFile file) => _time.GetUtcNow().ToUnixTimeMilliseconds() - file.Since >= (long)StandsStill.TotalMilliseconds;

    private enum Needs
    {
        Nothing, Edges, Site, Whole, Length,
        /// <summary>Another file here is more likely the video this one may be: that one comes first</summary>
        Others,
        /// <summary>It cannot be read now: it stays in doubt</summary>
        Later,
    }

    /// <summary>What one run over the files in doubt knows.</summary>
    private sealed class Doubts
    {
        /// <summary>Videos whose hash the site is finding out</summary>
        public readonly HashSet<string> Pending = new();
        /// <summary>Files here by what they are called</summary>
        public ILookup<string, FolderFile> Named = Array.Empty<FolderFile>().ToLookup(_ => "");
        public readonly Dictionary<FolderFile, IReadOnlyList<string>> Names = new();
        /// <summary>Which file here is which video of the channel</summary>
        public readonly Dictionary<string, FolderFile> Owners = new();
        /// <summary>Nothing more is waited for</summary>
        public bool Last;
        /// <summary>They cannot be read now</summary>
        public readonly HashSet<FolderFile> Unread = new();
    }

    /// <summary>What says whether a file in doubt is on the channel, the cheapest first; with nothing needed: what it is there.</summary>
    private static (Needs Needs, Likeness MayBe, ChannelEntry? Entry, MatchedBy How) Weigh(FolderFile file, ChannelIndex index, Doubts doubts)
    {
        if (index.BySha(file.Sha256) is { } known) return (Needs.Nothing, Likeness.None, known, MatchedBy.None);
        if (doubts.Unread.Contains(file)) return (Needs.Later, Likeness.None, null, default);
        var may = MayBe(file, index);
        if (may.Count == 0) return WeighUnsized(file, index, doubts);
        if (may.Any(e => e.Edges is not null))
        {
            if (file.Edges is null) return (Needs.Edges, Likeness.None, null, default);
            if (may.Find(e => e.IsThere && e.Edges == file.Edges) is { } same) return (Needs.Nothing, Likeness.None, same, MatchedBy.Edges);
        }
        if (may.Any(e => e.Edges is null && e.VideoId is { } id && doubts.Pending.Contains(id))) return (Needs.Site, Likeness.None, null, default);
        if (file.Sha256 is null && may.Any(e => e.Sha256 is not null)) return (Needs.Whole, Likeness.None, null, default);
        may.RemoveAll(e => !e.IsThere);
        if (may.Count == 0) return WeighUnsized(file, index, doubts);
        if (file.Seconds is not { } seconds) return (Needs.Length, Likeness.None, null, default);
        if (may.Find(e => Near(e, seconds)) is { } near) return (Needs.Nothing, Likeness.None, near, MatchedBy.Duration);
        return may.Find(e => seconds == 0 || e.Seconds is null) is { } unclear ? (Needs.Nothing, Likeness.Size, unclear, default) : WeighUnsized(file, index, doubts);
    }

    /// <summary>
    /// The same against the videos of which nobody knows how large their file was. The same name and length say that it is there, when
    /// nothing else here or there has them; the same length alone, or a length nobody knows, that it may be. Only a file whose length
    /// fits none of them is a new one.
    /// </summary>
    private static (Needs Needs, Likeness MayBe, ChannelEntry? Entry, MatchedBy How) WeighUnsized(FolderFile file, ChannelIndex index, Doubts doubts)
    {
        if (IsDecided(file) || index.Unsized.Count == 0) return default;
        if (file.Seconds is not { } seconds) return (Needs.Length, Likeness.None, null, default);
        var names = doubts.Names.GetValueOrDefault(file) ?? VideoNames.Forms(NameOf(file.Path));
        bool Named(ChannelEntry e) => e.Names.Any(n => VideoNames.Same(names, n));
        bool Alike(ChannelEntry e) => e.Names.Any(n => VideoNames.Alike(names, n));
        (Needs, Likeness, ChannelEntry?, MatchedBy) Perhaps(Likeness why, ChannelEntry? entry) => (Needs.Nothing, why, entry, default);

        var may = index.Unsized.Where(e => (seconds == 0 || e.Seconds is null || Math.Abs(e.Seconds.Value - seconds) <= NearlySeconds)
            && !(file.Edges is not null && e.Edges is not null && file.Edges != e.Edges) && !IsAnothers(e)).ToList();
        if (may.Any(e => e.Edges is not null))
        {
            if (file.Edges is null) return (Needs.Edges, Likeness.None, null, default);
            if (may.Find(e => e.Edges == file.Edges) is { } same) return (Needs.Nothing, Likeness.None, same, MatchedBy.Edges);
        }
        if (seconds == 0) return may.Count == 0 ? default : Perhaps(Likeness.FileNoLength, may.Find(Named) ?? may.Find(Alike));

        var near = may.Where(e => Near(e, seconds)).ToList();
        var named = near.Where(Named).ToList();
        var unknown = may.Find(e => e.Seconds is null && Alike(e));
        if (named.Count > 0)
            return named.Count == 1 && unknown is null && !Rivals(named[0]).Any() ? (Needs.Nothing, Likeness.None, named[0], MatchedBy.NameLength) : Perhaps(Likeness.Several, named[0]);
        if (unknown is not null) return Perhaps(Likeness.NoLength, unknown);
        if (may.Find(e => e.Seconds is not null && Named(e)) is { } nearly) return Perhaps(Likeness.NearLength, nearly);
        if (near.Count == 0) return default;
        if (!doubts.Last && near.Any(e => Rivals(e).Any(f => f.InDoubt))) return (Needs.Others, Likeness.None, null, default);
        return Perhaps(Likeness.Length, near.MinBy(e => Math.Abs(e.Seconds!.Value - seconds)));

        // That video is a file here of another size, so it is not this one. By its name and length alone that is not certain
        // enough for a second file that has them too.
        bool IsAnothers(ChannelEntry e) => e.VideoId is { } id && doubts.Owners.GetValueOrDefault(id) is { State: FolderFileState.OnChannel } owner && owner != file && owner.VideoId == id
            && owner.Size != file.Size && (owner.Matched == MatchedBy.None || !Named(e));

        // Other files here that are called like that video and may be as long, or that were taken for it
        IEnumerable<FolderFile> Rivals(ChannelEntry e) => e.Names.SelectMany(n => n).Distinct().SelectMany(n => doubts.Named[n]).Distinct()
            .Where(f => f != file && !f.Gone && e.Names.Any(n => VideoNames.Same(doubts.Names[f], n))
                && (f.InDoubt && !IsDecided(f) && (f.Seconds is null or 0 || Near(e, f.Seconds)) || f.VideoId is not null && f.VideoId == e.VideoId && f.State is (FolderFileState.OnChannel or FolderFileState.Unclear)));
    }

    /// <summary>A video with the same name whose length is off by no more than this is not taken for another one by itself</summary>
    private const double NearlySeconds = 5;

    /// <summary>The site keeps whole seconds.</summary>
    private static bool Near(ChannelEntry entry, double? seconds) => entry.Seconds is { } there && seconds is > 0 and { } here && Math.Abs(there - here) <= 1;

    private async Task DoubtsAsync(Live live, ChannelIndex index, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        var doubts = new Doubts();
        var tables = new Dictionary<string, MetadataCsv?>();
        List<FolderFile> open;
        List<string[]> asked;
        lock (_gate)
        {
            open = live.Files.Values.Where(f => f is { Gone: false, InDoubt: true }).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var compare = live.Pair.ReadWhole ? open.Concat(live.Files.Values.Where(f => f.IsMatched && f.Sha256 is null)) : open;
            foreach (var file in live.Files.Values)
            {
                doubts.Names[file] = VideoNames.Forms(NameOf(file.Path));
                if (file is { State: FolderFileState.OnChannel, VideoId: { } video }) doubts.Owners[video] = file;
            }
            doubts.Named = doubts.Names.SelectMany(f => f.Value.Select(name => (Name: name, File: f.Key))).ToLookup(f => f.Name, f => f.File);
            asked = compare.SelectMany(f => MayBe(f, index)).Where(e => e is { HasOriginal: true, Edges: null, VideoId: not null }).Select(e => e.VideoId!)
                .Distinct().Order(StringComparer.Ordinal).Chunk(ImportApiClient.EdgeHashesMost).ToList();
        }
        Say();

        // How long each is, first: which file is which of the videos of an unknown size is only known from all of them together
        if (index.Unsized.Count > 0)
            foreach (var file in open.Where(f => f.Seconds is null && !IsDecided(f)).ToList())
            {
                ct.ThrowIfCancellationRequested();
                await LengthAsync(file).ConfigureAwait(false);
            }

        // Little by little: what the site knows, then the first and last MiB of a file, then how long it is
        var since = _time.GetTimestamp();
        var waitForOthers = new HashSet<FolderFile>();
        await AskAsync().ConfigureAwait(false);
        while (true)
        {
            var waits = false;
            var before = open.Count(f => f.InDoubt);
            var others = new HashSet<FolderFile>();
            foreach (var file in open.ToList())
            {
                ct.ThrowIfCancellationRequested();
                while (true)
                {
                    var needs = Decide(file);
                    if (needs == Needs.Edges) await EdgesAsync(file).ConfigureAwait(false);
                    else if (needs == Needs.Length) await LengthAsync(file).ConfigureAwait(false);
                    else
                    {
                        waits |= needs == Needs.Site;
                        if (needs == Needs.Others) others.Add(file);
                        break;
                    }
                }
            }
            waitForOthers = others;
            if (others.Count > 0 && open.Count(f => f.InDoubt) < before) continue;
            if (!waits && !(pair.ReadWhole && doubts.Pending.Count > 0)) break;
            if (_time.GetElapsedTime(since) > SiteWait) doubts.Pending.Clear();
            else
            {
                await Task.Delay(AskAgainEvery, ct).ConfigureAwait(false);
                await AskAsync().ConfigureAwait(false);
            }
        }

        // The last resort, and what a person asked for
        List<FolderFile> read;
        lock (_gate)
            read = live.Files.Values.Where(f => !f.Gone && f.Sha256 is null && !doubts.Unread.Contains(f)
                && (f.InDoubt && !waitForOthers.Contains(f) || live.Pair.ReadWhole && index.OfSize(f.Size).Any() && (f.State == FolderFileState.OnChannel || MayBeThere.Contains(f.State)))).ToList();
        var readBefore = live.Pair.ReadSoFar ?? FolderCount.None;
        await ReadEachAsync(live, FolderWork.Comparing, read, (readBefore.Files, readBefore.Bytes), (file, seen, holds) =>
        {
            lock (_gate)
            {
                if ((file.Path, file.Size, file.ModifiedMs) != seen) return;
                (file.Sha256, file.Edges) = holds;
                if (file.IsMatched) Verify(file);
                if (index.BySha(file.Sha256) is { IsThere: true, ItemId: { } item, Edges: null } known)
                {
                    known.Edges = file.Edges;
                    live.ToTell.Enqueue((item, holds.Sha256, holds.Edges));
                }
                var sofar = live.Pair.ReadSoFar ?? FolderCount.None;
                live.Pair = live.Pair with { ReadSoFar = new(sofar.Files + 1, sofar.Bytes + file.Size) };
                _store.SavePair(live.Pair);
                _store.SaveFiles(pair.Id, [file], []);
            }
            if (file.InDoubt) Decide(file);
        }, ct).ConfigureAwait(false);
        await TellAsync(live, ct).ConfigureAwait(false);

        // Those that no hash could settle, and then those that waited for them
        foreach (var file in open.Where(f => f.InDoubt).OrderBy(waitForOthers.Contains).ToList())
        {
            doubts.Last = waitForOthers.Contains(file);
            var needs = Decide(file);
            if (needs == Needs.Length)
            {
                await LengthAsync(file).ConfigureAwait(false);
                needs = Decide(file);
            }
            if (needs != Needs.Nothing) await DeniedAsync(file).ConfigureAwait(false);
        }
        lock (_gate)
        {
            live.Channel = null;
            foreach (var file in live.Files.Values.Where(f => f is { Gone: false, State: FolderFileState.Changed })) file.Found = FolderFound.Changed;
            Recount(live);
            // One that could not be read is compared again by the next check
            if (!live.Files.Values.Any(f => f.IsCompared)) live.Pair = live.Pair with { FullCheckWanted = false, ReadWhole = false, FirstCheckOpen = false, ReadSoFar = null };
            _store.SavePair(live.Pair);
            // What was settled goes up now, and dates with it
            live.Wanted |= open.Any(f => !f.InDoubt);
        }

        void Say() => Show(live, FolderWork.Settling, new FolderProgress.Counted(Math.Max(0, live.Doubts - open.Count(f => f.InDoubt)), live.Doubts));

        Needs Decide(FolderFile file)
        {
            lock (_gate)
            {
                // It changed or went away meanwhile: it is another file now
                if (file.Gone || !file.InDoubt) return Needs.Nothing;
                var (needs, perhaps, entry, how) = Weigh(file, index, doubts);
                if (needs != Needs.Nothing) return needs;
                if (perhaps == Likeness.None)
                {
                    Settle(file, entry, how);
                    if (file is { State: FolderFileState.OnChannel, VideoId: { } video }) doubts.Owners[video] = file;
                }
                else
                {
                    file.InDoubt = false;
                    if (file.State is FolderFileState.Arriving or FolderFileState.New)
                        (file.State, file.ItemId, file.VideoId, file.MayBe, file.LikeName, file.LikeSeconds) = (FolderFileState.Unclear, entry?.ItemId, entry?.VideoId, perhaps, entry?.Title ?? entry?.Name, entry?.Seconds);
                }
                Describe(live, file, listing, tables);
                Recount(live);
                _store.SaveFiles(pair.Id, [file], []);
            }
            if (live.Work == FolderWork.Settling) Say();
            else Changed?.Invoke(pair.Id);
            return Needs.Nothing;
        }

        // A file that was recognised, now that all of it was read
        void Verify(FolderFile file)
        {
            if (index.BySha(file.Sha256) is { IsThere: true } known)
            {
                Settle(file, known, MatchedBy.None);
                return;
            }
            var entry = index.ByVideo(file.VideoId);
            if (entry is not { Sha256: not null } && (entry?.Edges is null || entry.Edges == file.Edges)) return;
            // It is another one after all
            (file.State, file.ItemId, file.VideoId, file.Matched, file.MatchedSize, file.InDoubt) = (FolderFileState.New, null, null, MatchedBy.None, 0, true);
            open.Add(file);
        }

        async Task AskAsync()
        {
            doubts.Pending.Clear();
            for (var i = 0; i < asked.Count; i++)
            {
                IReadOnlyList<EdgeHashAnswer> answers;
                try { answers = await _api.AskEdgeHashesAsync(pair.ChannelId, asked[i], ct).ConfigureAwait(false); }
                // The other ways are still there
                catch (ImportApiException ex) when (ex.Status is not (401 or 403)) { continue; }
                foreach (var answer in answers)
                {
                    if (answer is { State: "known", EdgeHash: { } hash } && index.ByVideo(answer.VideoId) is { } entry) entry.Edges ??= hash;
                    else if (answer.State == "pending") doubts.Pending.Add(answer.VideoId);
                }
            }
        }

        async Task EdgesAsync(FolderFile file)
        {
            var seen = (file.Path, file.Size, file.ModifiedMs);
            (string? Sha256, string Edges)? holds = null;
            // All of a small file is as quick, and says more
            if (seen.Size <= 2L * FileHasher.FingerprintEdgeBytes) holds = await ReadAsync(live, seen.Path, seen.Size, seen.ModifiedMs, ct).ConfigureAwait(false) is { } all ? (all.Sha256, all.Edges) : null;
            else if (await PartsAsync(seen, stream => FileHasher.EdgesAsync(stream, seen.Size, ct)).ConfigureAwait(false) is { } edges) holds = (null, edges);
            lock (_gate)
            {
                if ((file.Path, file.Size, file.ModifiedMs) != seen) return;
                if (holds is not { } known) doubts.Unread.Add(file);
                else
                {
                    (file.Sha256, file.Edges) = (known.Sha256 ?? file.Sha256, known.Edges);
                    _store.SaveFiles(pair.Id, [file], []);
                }
            }
        }

        async Task LengthAsync(FolderFile file)
        {
            var seen = (file.Path, file.Size, file.ModifiedMs);
            var length = await PartsAsync(seen, async stream => new Known(await VideoLength.ReadAsync(stream, seen.Size, ct).ConfigureAwait(false))).ConfigureAwait(false);
            lock (_gate)
            {
                if (length is null) doubts.Unread.Add(file);
                else
                {
                    file.Seconds = length.Seconds ?? 0;
                    _store.SaveFiles(pair.Id, [file], []);
                }
            }
        }

        // One that nobody may read is not compared for ever
        async Task DeniedAsync(FolderFile file)
        {
            if (await OpensAsync(pair, file.Path, ct).ConfigureAwait(false) != "file_denied") return;
            lock (_gate)
            {
                if (file.Gone || !file.InDoubt) return;
                (file.State, file.Reason, file.InDoubt, file.Found) = (FolderFileState.Unusable, "file_denied", false, FolderFound.Unusable);
                Recount(live);
                _store.SaveFiles(pair.Id, [file], []);
            }
        }

        // A few bytes of a file; null: it cannot be read now
        async Task<T?> PartsAsync<T>((string Path, long Size, long ModifiedMs) seen, Func<Stream, Task<T>> use) where T : class
        {
            try
            {
                await using var stream = _source.Open(FullPath(pair, seen.Path), seen.Size, seen.ModifiedMs, null);
                return await use(stream).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StepFailedException)
            {
                if (await LookAsync(pair, ct).ConfigureAwait(false) is not null) throw;
                return null;
            }
        }
    }

    private sealed record Known(double? Seconds);

    /// <summary>A hint for the next comparison, on whichever computer: nothing depends on it.</summary>
    private async Task TellAsync(Live live, CancellationToken ct)
    {
        while (live.ToTell.TryDequeue(out var told))
        {
            if (_tellsNothing) continue;
            try { await _api.TellEdgeHashAsync(told.ItemId, told.Sha256, told.Edges, ct).ConfigureAwait(false); }
            catch (ImportApiException ex) { _tellsNothing |= ex.IsRouteMissing; }
        }
    }
}
