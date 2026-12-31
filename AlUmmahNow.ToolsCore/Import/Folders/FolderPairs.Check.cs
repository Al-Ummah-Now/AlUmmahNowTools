using System.Text;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import.Folders;

public sealed partial class FolderPairs
{
    /// <summary>What a check changed, written in one go.</summary>
    private sealed class Edits
    {
        public readonly HashSet<FolderFile> Changed = new();
        public readonly HashSet<string> Removed = new();
        public readonly List<string> LeaveQueue = new();
    }

    private async Task CheckAsync(Live live, CancellationToken ct)
    {
        var pair = live.Pair;
        var started = _time.GetTimestamp();
        bool full, whole;
        HashSet<string>? only = null;
        lock (_gate)
        {
            full = live.WorkIsFull = !pair.FirstCheckDone || pair.FullCheckWanted;
            whole = full || live.Wanted || live.Stirred || live.NextCheck is not { } next || _time.GetUtcNow() >= next;
            // Only to see whether files stand still: their own folders
            if (!whole) only = live.Files.Values.Where(f => !f.Gone && f.State is FolderFileState.Arriving or FolderFileState.Changing).Select(f => FolderOf(f.Path)).ToHashSet();
            live.Wanted = live.Stirred = false;
        }
        var finished = false;
        try
        {
            live.Network = await _source.IsNetworkAsync(pair.Folder, ct).ConfigureAwait(false);
            // The channel is there and takes files: said before a long check, not after it
            if (full || pair.BatchId is null) await BatchAsync(live, ct).ConfigureAwait(false);
            // From before the listing, so what changes meanwhile is told
            Watch(live);
            Show(live, FolderWork.Listing);
            var listing = await ListAsync(live, pair, only, ct).ConfigureAwait(false);
            // A share that was just mounted, or a drive that is not there on Linux, answers with nothing
            lock (_gate)
            {
                if (whole && listing.Videos.Count == 0 && !live.FoundEmpty && live.Files.Values.Any(f => !f.Gone))
                {
                    live.FoundEmpty = true;
                    throw new FolderEmptyException();
                }
                live.FoundEmpty = false;
            }

            await CompareAsync(live, listing, only, ct).ConfigureAwait(false);
            if (full) await FullAsync(live, listing, ct).ConfigureAwait(false);
            else await ChangedFilesAsync(live, null, ct).ConfigureAwait(false);
            await QueueAsync(live, listing, ct).ConfigureAwait(false);
            await DatesAsync(live, listing, ct).ConfigureAwait(false);
            finished = true;
        }
        finally
        {
            lock (_gate)
            {
                if (finished)
                {
                    var now = _time.GetUtcNow();
                    if (whole)
                    {
                        live.Took = _time.GetElapsedTime(started);
                        live.NextCheck = now + Longer(live.Network || (live.Watcher is null && WatchFolders) ? NetworkEvery : RegularEvery, live.Took * 10);
                    }
                    live.Pair = live.Pair with { LastCheckAt = now };
                    if (!live.Removed) _store.SavePair(live.Pair);
                }
                else live.Wanted = true;
            }
        }
    }

    /// <summary>A folder that had files answers with none: not believed until a second look says the same.</summary>
    private sealed class FolderEmptyException() : DirectoryNotFoundException("The folder is empty");

    private static string FolderOf(string path) => path.LastIndexOf('/') is var at and > 0 ? path[..at] : "";
    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string FullPath(FolderPair pair, string path) => Path.Combine(pair.Folder, path.Replace('/', Path.DirectorySeparatorChar));

    private void Show(Live live, FolderWork work, FolderProgress? progress = null)
    {
        (live.Work, live.Progress, live.ProgressAt) = (work, progress, _time.GetTimestamp());
        Changed?.Invoke(live.Pair.Id);
    }

    /// <summary>On a thread of its own. A share that says nothing for long is away, and the thread is left behind.</summary>
    private async Task<FolderListing> ListAsync(Live live, FolderPair pair, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var last = _time.GetTimestamp();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        var listing = Task.Factory.StartNew(() => FolderLister.List(_source, pair.Folder, pair.Subfolders, only, count =>
        {
            Interlocked.Exchange(ref last, _time.GetTimestamp());
            if (!token.IsCancellationRequested) Show(live, FolderWork.Listing, new FolderProgress.Found(count));
        }, token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = listing.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        while (await Task.WhenAny(listing, Task.Delay(1000, ct)).ConfigureAwait(false) != listing)
        {
            ct.ThrowIfCancellationRequested();
            if (_time.GetElapsedTime(Interlocked.Read(ref last)) <= _source.Stall) continue;
            stop.Cancel();
            throw new TimeoutException();
        }
        return await listing.ConfigureAwait(false);
    }

    private void Save(Live live, Edits edits)
    {
        // A path that was freed and taken again in one check is written, not removed
        edits.Removed.RemoveWhere(live.Files.ContainsKey);
        _store.SaveFiles(live.Pair.Id, edits.Changed.Where(f => live.Files.GetValueOrDefault(f.Path) == f).ToList(), edits.Removed);
    }

    // ---------------------------------------------------------------- The folder against what is known

    private async Task CompareAsync(Live live, FolderListing listing, HashSet<string>? only, CancellationToken ct)
    {
        SyncQueue();
        var now = _time.GetUtcNow();
        var ms = now.ToUnixTimeMilliseconds();
        var edits = new Edits();
        List<FolderFile> away;
        List<ListedVideo> fresh;
        lock (_gate)
        {
            away = live.Files.Values.Where(f => !listing.Videos.ContainsKey(f.Path) && (f.Gone || only is null || only.Contains(FolderOf(f.Path)))).ToList();
            fresh = listing.Videos.Values.Where(v => !live.Files.ContainsKey(v.Path)).ToList();
        }
        var moved = await MovesAsync(live.Pair, away, fresh, ct).ConfigureAwait(false);
        var relocated = new List<(FolderFile File, string Id)>();
        lock (_gate)
        {
            foreach (var (file, to) in moved)
            {
                live.Files.Remove(file.Path);
                edits.Removed.Add(file.Path);
                (file.Path, file.Gone) = (to.Path, false);
                live.Files[file.Path] = file;
                edits.Changed.Add(file);
                if (file.QueueId is { } id) relocated.Add((file, id));
            }
            foreach (var file in away)
            {
                if (file.Gone || moved.ContainsKey(file)) continue;
                var item = file.QueueId is { } id ? _queue.Find(id) : null;
                if (item is not null && IsUp(item) || file.State is FolderFileState.OnChannel or FolderFileState.Changing or FolderFileState.Deleted or FolderFileState.Changed or FolderFileState.LeftOut)
                {
                    // Known by its content, should it come back under another name
                    file.Gone = true;
                    edits.Changed.Add(file);
                    continue;
                }
                if (file.State == FolderFileState.Queued && item is not null) edits.LeaveQueue.Add(item.Id);
                if (file.QueueId is { } queued) Unlink(live, file, queued);
                live.Files.Remove(file.Path);
                edits.Removed.Add(file.Path);
            }
            foreach (var video in listing.Videos.Values)
            {
                if (!live.Files.TryGetValue(video.Path, out var file))
                {
                    live.Files[video.Path] = file = new FolderFile { Path = video.Path, Size = video.Size, ModifiedMs = video.ModifiedMs, SideSeen = video.Near };
                    if (video.Unusable is null) Restart(file, now);
                    else (file.State, file.Reason) = (FolderFileState.Unusable, video.Unusable);
                    edits.Changed.Add(file);
                }
                else if (Meets(live, file, video, now, ms, edits)) edits.Changed.Add(file);
            }
            Save(live, edits);
        }
        if (edits.LeaveQueue.Count > 0) _queue.RemoveAll(edits.LeaveQueue);
        foreach (var (file, id) in relocated)
        {
            if (Scan(live.Pair, FolderOf(file.Path), new HashSet<string> { NameOf(file.Path) }, ct) is not [var video]) continue;
            // What was read before the move holds, a date to come with it
            _queue.Relocate(id, video.Unread is not null && _queue.Find(id) is { } item ? video with { Metadata = item.Video.Metadata } : video);
        }
        Changed?.Invoke(live.Pair.Id);
    }

    /// <summary>A known file as it is in the folder now.</summary>
    /// <returns>Something about it changed</returns>
    private bool Meets(Live live, FolderFile file, ListedVideo video, DateTimeOffset now, long ms, Edits edits)
    {
        var same = file.Size == video.Size && file.ModifiedMs == video.ModifiedMs;
        var back = file.Gone;
        file.Gone = false;
        if (video.Unusable is { } reason)
        {
            // An unfinished download took the place of what was there, or it is still unusable
            if (file.State == FolderFileState.Unusable && file.Reason == reason && same) return back;
            if (file.State is not (FolderFileState.Unusable or FolderFileState.Arriving or FolderFileState.New)) return back;
            (file.State, file.Reason, file.Size, file.ModifiedMs, file.Sha256, file.Edges) = (FolderFileState.Unusable, reason, video.Size, video.ModifiedMs, null, null);
            return true;
        }
        if (same && file.State is (FolderFileState.Arriving or FolderFileState.Changing))
        {
            // Complete once it stands still, which the next part of the check looks at
            if (file.SideSeen == video.Near) return back;
            // A side or info file came, or is being written: there may be more
            (file.SideSeen, file.Since) = (video.Near, ms);
            return true;
        }
        if (same && file.IsHeld && file.SideSeen != video.Near)
        {
            // Its info file is another one now, and may still be on its way
            file.SideSeen = video.Near;
            Restart(file, now);
            return true;
        }
        var from = file.State == FolderFileState.LeftOut ? file.LeftFrom ?? FolderFileState.TakenOut : file.State;
        switch (from)
        {
            case FolderFileState.Queued:
                var item = _queue.Find(file.QueueId ?? "");
                // What it is on the channel is taken in next, and what it is here by the check after that
                if (item is not null && IsUp(item)) return back;
                var failed = item is { Phase: ItemPhase.Failed } && IsFileFailure(item.CurrentStep?.LastErrorCode) && file.Tries < FileTries;
                if (same && !failed) break;
                if (failed) file.Tries++;
                if (file.QueueId is { } id)
                {
                    edits.LeaveQueue.Add(id);
                    Unlink(live, file, id);
                }
                Take(video);
                return true;
            case FolderFileState.OnChannel or FolderFileState.Changing or FolderFileState.Changed when !same:
                // What was uploaded stays known, until the two were compared
                (file.State, file.LeftFrom, file.Since) = (FolderFileState.Changing, null, ms);
                (file.Size, file.ModifiedMs, file.SideSeen) = (video.Size, video.ModifiedMs, video.Near);
                return true;
            case FolderFileState.Deleted or FolderFileState.TakenOut when !same:
                // Another file than the one that was left out: it is asked about again
                (file.State, file.LeftFrom, file.Sha256, file.Edges) = (from, null, null, null);
                (file.Size, file.ModifiedMs, file.SideSeen) = (video.Size, video.ModifiedMs, video.Near);
                return true;
            case FolderFileState.Unusable when !same || file.Reason is "empty" or "unfinished" or "type":
            case FolderFileState.Arriving or FolderFileState.New when !same:
                Take(video);
                return true;
        }
        if (file.SideSeen == video.Near) return back;
        file.SideSeen = video.Near;
        return true;

        void Take(ListedVideo v)
        {
            if (!same) (file.Sha256, file.Edges) = (null, null);
            (file.Size, file.ModifiedMs, file.SideSeen) = (v.Size, v.ModifiedMs, v.Near);
            Restart(file, now);
        }
    }

    /// <summary>
    /// Files that are the ones which are no longer where they were: the same size and date, and the same content as far as it is known
    /// (the first and last MiB, so a folder that was renamed is not read whole).
    /// </summary>
    private async Task<Dictionary<FolderFile, ListedVideo>> MovesAsync(FolderPair pair, List<FolderFile> away, List<ListedVideo> fresh, CancellationToken ct)
    {
        var moves = new Dictionary<FolderFile, ListedVideo>();
        if (away.Count == 0 || fresh.Count == 0) return moves;
        // One that is still here comes before one that went long ago
        var old = away.Where(f => f.State is not (FolderFileState.Unusable or FolderFileState.Changing)).OrderBy(f => f.Gone).ToLookup(f => (f.Size, f.ModifiedMs));
        foreach (var same in fresh.Where(v => v.Unusable is null).GroupBy(v => (v.Size, v.ModifiedMs)))
        {
            var candidates = old[same.Key].ToList();
            if (candidates.Count == 0) continue;
            var alone = candidates.Count == 1 && same.Count() == 1;
            foreach (var video in same)
            {
                string? edges = null;
                if (candidates.Any(c => c.Edges is not null))
                {
                    try
                    {
                        await using var stream = _source.Open(FullPath(pair, video.Path), video.Size, video.ModifiedMs, null);
                        edges = await FileHasher.EdgesAsync(stream, video.Size, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StepFailedException)
                    {
                        // A new file then; the channel still knows its content
                        continue;
                    }
                }
                var match = candidates.Find(c => c.Edges is null ? alone : c.Edges == edges);
                if (match is null) continue;
                candidates.Remove(match);
                moves[match] = video;
            }
        }
        return moves;
    }

    // ---------------------------------------------------------------- Against the channel

    /// <summary>Everything against the channel's own list: only what a file's content is comes from memory.</summary>
    private async Task FullAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        Show(live, FolderWork.ReadingChannel);
        var channel = new Dictionary<string, ChannelFile>();
        string? after = null;
        do
        {
            var page = await _api.ListChannelFilesAsync(pair.ChannelId, after, ct: ct).ConfigureAwait(false);
            foreach (var file in page.Files) channel[file.Sha256] = file;
            after = page.Next;
            Show(live, FolderWork.ReadingChannel, new FolderProgress.Found(channel.Count));
        } while (after is not null);
        var sizes = channel.Values.Select(f => f.FileSize).ToHashSet();

        await ChangedFilesAsync(live, channel, ct).ConfigureAwait(false);

        // Only a file of a size the channel has can be on it: the others are read once, by the queue
        List<FolderFile> read;
        (int Files, long Bytes) before;
        lock (_gate)
        {
            var denied = live.Files.Values.Where(f => f is { Gone: false, State: FolderFileState.Unusable, Reason: "file_denied" }).ToList();
            foreach (var file in denied) Restart(file, _time.GetUtcNow());
            _store.SaveFiles(pair.Id, denied, []);
            var fit = live.Files.Values.Where(f => !f.Gone && sizes.Contains(f.Size)
                && f.State is FolderFileState.Arriving or FolderFileState.New or FolderFileState.TakenOut or FolderFileState.Deleted or FolderFileState.LeftOut).ToLookup(f => f.Sha256 is null);
            read = fit[true].ToList();
            // Read already, by this check before it was stopped or by an earlier one: done, not left out of the count
            before = (fit[false].Count(), fit[false].Sum(f => f.Size));
        }
        await HashAsync(live, read, before, ct).ConfigureAwait(false);

        var retry = new List<string>();
        var changed = new List<FolderFile>();
        var edited = new Dictionary<string, MetadataCsv?>();
        lock (_gate)
        {
            foreach (var file in live.Files.Values)
            {
                if (file.Gone)
                {
                    if (file.Found != FolderFound.None || file.SideFound || file.InfoFound || file.SideSend != SideSend.None || file.DateWanted) changed.Add(file);
                    (file.Found, file.SideFound, file.InfoFound, file.SideSend, file.DateWanted) = (FolderFound.None, false, false, SideSend.None, false);
                    continue;
                }
                changed.Add(file);
                var known = file.Sha256 is { } sha && channel.TryGetValue(sha, out var there) ? there : null;
                var onChannel = known?.Video == "there";
                switch (file.State)
                {
                    case FolderFileState.OnChannel when known is null or { Video: "needs_file" or "unfinished" } && file.QueueId is null:
                        // It never got there whole, or the channel does not know it
                        (file.State, file.ItemId, file.VideoId) = (FolderFileState.New, null, null);
                        break;
                    case FolderFileState.OnChannel when known is { Video: "deleted" }:
                    case FolderFileState.Arriving or FolderFileState.New when known is { Video: "deleted" } && !file.AllowDeleted:
                        file.State = FolderFileState.Deleted;
                        (file.ItemId, file.VideoId) = (known.ItemId, known.VideoId);
                        break;
                    case FolderFileState.OnChannel or FolderFileState.Arriving or FolderFileState.New or FolderFileState.Deleted or FolderFileState.TakenOut when onChannel:
                    case FolderFileState.LeftOut when onChannel && file.LeftFrom != FolderFileState.Changed:
                        // Another video than the one that got its date
                        if ((file.ItemId, file.VideoId) != (known!.ItemId, known.VideoId)) (file.DateInfo, file.DateSent) = (null, null);
                        (file.State, file.LeftFrom, file.ItemId, file.VideoId) = (FolderFileState.OnChannel, null, known.ItemId, known.VideoId);
                        break;
                    case FolderFileState.Queued when _queue.Find(file.QueueId ?? "") is { Phase: ItemPhase.Failed } failed:
                        file.Tries = 0;
                        retry.Add(failed.Id);
                        break;
                }
                if (file.State is not (FolderFileState.New or FolderFileState.Unusable)) file.Reason = null;
                file.Found = file.State switch
                {
                    FolderFileState.OnChannel or FolderFileState.Changing => FolderFound.There,
                    FolderFileState.Unusable => FolderFound.Unusable,
                    FolderFileState.Deleted => FolderFound.Deleted,
                    FolderFileState.Changed => FolderFound.Changed,
                    FolderFileState.LeftOut or FolderFileState.TakenOut => FolderFound.None,
                    _ => FolderFound.New,
                };
                (file.SideFound, file.InfoFound, file.SideSend, file.DateWanted) = (false, false, SideSend.None, false);
                if (file.State != FolderFileState.OnChannel || !listing.Videos.TryGetValue(file.Path, out var video)) continue;
                if (video.Side == "") file.Side = "";
                else if (file.Side != video.Side) (file.SideFound, file.SideSend) = (true, SideSend.Wanted);
                var info = InfoOf(pair, listing, video, edited);
                file.InfoFound = file.Info is not null && file.Info != info;
                file.Info = info;
                (file.DateWanted, file.DateTries) = (file.ItemId is not null && info.Length > 0 && info != file.DateInfo, 0);
                // One that waits in the queue reads the info files again when it is sent
                if (file.DateWanted && _queue.Find(file.QueueId ?? "")?.DateToSend is not null) file.DateWanted = false;
            }
            _store.SaveFiles(pair.Id, changed, []);
            FolderCount Count(Func<FolderFile, bool> which)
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
            FolderCount Found(FolderFound found) => Count(f => f.Found == found);
            live.Pair = live.Pair with
            {
                Result = new FolderResult(_time.GetUtcNow(), !live.Pair.FirstCheckDone, Found(FolderFound.New), Found(FolderFound.There), Found(FolderFound.Unusable),
                    Found(FolderFound.Deleted), Found(FolderFound.Changed), Count(f => f.SideFound), Count(f => f.InfoFound)),
                FirstCheckDone = true,
                FullCheckWanted = false,
            };
            _store.SavePair(live.Pair);
        }
        // Also one that failed on its captions alone
        retry.AddRange(_queue.Items.Where(i => i.PairId == pair.Id && i.Phase == ItemPhase.Failed && !retry.Contains(i.Id)).Select(i => i.Id));
        if (retry.Count > 0) _queue.RetryMany(retry);
        Changed?.Invoke(pair.Id);
    }

    /// <summary>The info files next to a video, and its own row of the folder's table: another video's row does not count.</summary>
    private static string InfoOf(FolderPair pair, FolderListing listing, ListedVideo video, Dictionary<string, MetadataCsv?> tables)
    {
        if (!listing.Csv.TryGetValue(FolderOf(video.Path), out var path)) return video.Info;
        if (!tables.TryGetValue(path, out var table))
        {
            try { table = MetadataCsv.Parse(File.ReadAllText(FullPath(pair, path), Encoding.UTF8)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { table = null; }
            tables[path] = table;
        }
        return table?.For(NameOf(video.Path)) is { } row ? FolderLister.Hash(video.Info + JsonSerializer.Serialize(row)) : video.Info;
    }

    /// <summary>Files that changed after they were uploaded and stand still now: the same content, or a person's to decide.</summary>
    private async Task ChangedFilesAsync(Live live, Dictionary<string, ChannelFile>? channel, CancellationToken ct)
    {
        List<FolderFile> changed;
        lock (_gate) changed = live.Files.Values.Where(f => f.State == FolderFileState.Changing && Still(f)).ToList();
        await ReadEachAsync(live, FolderWork.Rereading, changed, live.Reread, (file, seen, read) =>
        {
            lock (_gate)
            {
                if (file.State != FolderFileState.Changing || (file.Path, file.Size, file.ModifiedMs) != seen) return;
                if (read.Sha256 == file.Sha256 || (channel?.GetValueOrDefault(read.Sha256) is { Video: "there" }))
                    (file.State, file.Sha256, file.Edges) = (FolderFileState.OnChannel, read.Sha256, read.Edges);
                else file.State = FolderFileState.Changed;
                live.Reread = (live.Reread.Files + 1, live.Reread.Bytes + file.Size);
                _store.SaveFiles(live.Pair.Id, [file], []);
            }
        }, ct).ConfigureAwait(false);
        live.Reread = default;
    }

    private bool Still(FolderFile file) => _time.GetUtcNow().ToUnixTimeMilliseconds() - file.Since >= (long)StandsStill.TotalMilliseconds;

    private Task HashAsync(Live live, List<FolderFile> files, (int Files, long Bytes) before, CancellationToken ct) => ReadEachAsync(live, FolderWork.Comparing, files, before, (file, seen, read) =>
    {
        lock (_gate)
        {
            if ((file.Path, file.Size, file.ModifiedMs) != seen) return;
            (file.Sha256, file.Edges) = read;
            _store.SaveFiles(live.Pair.Id, [file], []);
        }
    }, ct);

    /// <summary>Reads files whole, one after the other, and says which one it is at and how much of all of them was read.</summary>
    /// <param name="read">What was read before, when this check goes on from where it was stopped</param>
    /// <param name="take">Gets each file that could be read, as it was when its reading began, and what it holds</param>
    private async Task ReadEachAsync(Live live, FolderWork work, List<FolderFile> files, (int Files, long Bytes) read, Action<FolderFile, (string Path, long Size, long ModifiedMs), (string Sha256, string Edges)> take, CancellationToken ct)
    {
        // By name, so a check that goes on after a pause goes on with the file it was at
        files = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var (done, total, videos) = (read.Bytes, read.Bytes + files.Sum(f => f.Size), read.Files + files.Count);
        var speed = new ReadingSpeed(_time);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var seen = (file.Path, file.Size, file.ModifiedMs);
            var (before, number) = (done, read.Files + i + 1);
            void At(long bytes, bool known = true) =>
                Show(live, work, new FolderProgress.Reading(number, videos, new(before + bytes), new(total), known ? speed.Left(total - before - bytes) : null));
            // Another folder's file may be read first, for who knows how long
            At(HalfReadOf(live, seen)?.Offset ?? 0, known: _hashes.CurrentCount > 0);
            var holds = await ReadAsync(live, seen.Path, seen.Size, seen.ModifiedMs, ct, part =>
            {
                var bytes = (long)(seen.Size * part);
                speed.At(before + bytes);
                At(bytes);
            }).ConfigureAwait(false);
            done += seen.Size;
            // What was not read says nothing about the speed
            if (holds is { } known) take(file, seen, known);
            else speed.Restart();
        }
    }

    private const long SayEvery = 64L << 20;

    /// <summary>Reads a file whole, one at a time in the app; null: it cannot be read now, or it is being written.</summary>
    /// <remarks>Goes on where it was when the check that read it before was stopped.</remarks>
    private async Task<(string Sha256, string Edges)?> ReadAsync(Live live, string path, long size, long modifiedMs, CancellationToken ct, Action<double>? progress = null)
    {
        var pair = live.Pair;
        await _hashes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Hashing?.Invoke(path);
            if (HalfReadOf(live, (path, size, modifiedMs)) is not { } state)
            {
                live.ForgetHalfRead();
                live.HalfRead = (path, state = new HashSoFar(size, modifiedMs));
            }
            var last = -1.0;
            await using var stream = _source.Open(FullPath(pair, path), size, modifiedMs, null);
            var read = await FileHasher.HashAsync(stream, state, progress is null ? null : new Every(part =>
            {
                // Often enough for a speed, also of a large file on a slow share
                if (part - last < 0.01 && (part - last) * size < SayEvery) return;
                last = part;
                progress(part);
            }), ct).ConfigureAwait(false);
            live.ForgetHalfRead();
            return read;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StepFailedException)
        {
            // The folder went away with it: that is the pair's
            if (await LookAsync(pair, ct).ConfigureAwait(false) is not null) throw;
            live.ForgetHalfRead();
            return null;
        }
        finally { _hashes.Release(); }
    }

    private static HashSoFar? HalfReadOf(Live live, (string Path, long Size, long ModifiedMs) file) =>
        live.HalfRead is { } half && (half.Path, half.State.Size, half.State.ModifiedMs) == file ? half.State : null;

    private sealed class Every(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    // ---------------------------------------------------------------- To the queue

    private IReadOnlyList<ScannedVideo> Scan(FolderPair pair, string folder, IReadOnlySet<string> names, CancellationToken ct)
    {
        var at = folder.Length == 0 ? pair.Folder : FullPath(pair, folder);
        try { return FolderScanner.ScanFiles(_source, at, names, ct).Videos; }
        catch (SourceReadException ex) when (folder.Length > 0 && ex.Failure.Code is "file_missing" or "file_denied") { return []; }
    }

    /// <summary>
    /// What the info files of a queued video say now is what is sent, and written down as sent. Every date of such a video comes from
    /// them (nothing else sets one), so they may also take it away. Not known when they or the folder cannot be read: what was sent
    /// until then needs no file here, and a schedule is not lost to a file that is half written.
    /// </summary>
    private (bool Known, string? Date) DateNow(QueueItem item, CancellationToken ct)
    {
        FolderPair pair;
        string path;
        lock (_gate)
        {
            if (Find(item.PairId) is not { } live || !live.ByQueue.TryGetValue(item.Id, out var file) || file.Gone) return default;
            (pair, path) = (live.Pair, file.Path);
        }
        ScanResult found;
        try { found = FolderScanner.ScanFiles(_source, FolderOf(path) is { Length: > 0 } folder ? FullPath(pair, folder) : pair.Folder, new HashSet<string> { NameOf(path) }, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
        if (found.Videos is not [var video] || video.Unread is not null) return default;
        lock (_gate)
        {
            if (Find(item.PairId) is { } live && live.ByQueue.TryGetValue(item.Id, out var file) && file.Path == path && file.DateSent != OriginalDate(video))
            {
                file.DateSent = OriginalDate(video);
                _store.SaveFiles(pair.Id, [file], []);
            }
        }
        return (true, video.Metadata.PublishAt);
    }

    private async Task<string> BatchAsync(Live live, CancellationToken ct)
    {
        if (live.Pair.BatchId is { } id) return id;
        var name = Path.GetFileName(live.Pair.Folder);
        var batch = await _api.CreateBatchAsync(live.Pair.ChannelId, name.Length > 0 ? name : null, ct).ConfigureAwait(false);
        lock (_gate)
        {
            live.Pair = live.Pair with { BatchId = batch.Id };
            if (!live.Removed) _store.SavePair(live.Pair);
        }
        return batch.Id;
    }

    /// <summary>What stands still and is not on the channel goes to the import queue, and other side files of what is.</summary>
    private async Task QueueAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        List<FolderFile> ready;
        lock (_gate)
        {
            ready = live.Files.Values.Where(f => !f.Gone && listing.Videos.ContainsKey(f.Path)
                && (f.State == FolderFileState.New || (f.State == FolderFileState.Arriving && Still(f)) || (f is { State: FolderFileState.OnChannel, SideSend: SideSend.Wanted, ItemId: not null, QueueId: null }))).ToList();
        }
        if (ready.Count == 0) return;
        var batch = await BatchAsync(live, ct).ConfigureAwait(false);
        var tables = new Dictionary<string, MetadataCsv?>();
        var (serverEncodes, model) = Settings();
        var transcribe = pair.Choices.Transcribe && model is not null ? new TranscribeChoice(pair.Choices.SpokenLanguage, model) : null;
        var done = 0;
        foreach (var chunk in ready.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Chunk(AddAtOnce))
        {
            ct.ThrowIfCancellationRequested();
            Show(live, FolderWork.Adding, new FolderProgress.Counted(done, ready.Count));
            done += chunk.Length;
            var scanned = new Dictionary<string, ScannedVideo>();
            foreach (var folder in chunk.GroupBy(f => FolderOf(f.Path)))
            {
                foreach (var video in Scan(pair, folder.Key, folder.Select(f => NameOf(f.Path)).ToHashSet(), ct))
                    scanned[folder.Key.Length == 0 ? video.FileName : folder.Key + "/" + video.FileName] = video;
            }
            var opens = new Dictionary<FolderFile, string?>();
            foreach (var file in chunk)
                if (file.State != FolderFileState.OnChannel && scanned.GetValueOrDefault(file.Path)?.Unread is null) opens[file] = await OpensAsync(pair, file.Path, ct).ConfigureAwait(false);

            var now = _time.GetUtcNow();
            var items = new List<QueueItem>();
            var changed = new List<FolderFile>();
            lock (_gate)
            {
                foreach (var file in chunk)
                {
                    if (!scanned.TryGetValue(file.Path, out var video) || file.Gone) continue;
                    var listed = listing.Videos[file.Path];
                    changed.Add(file);
                    if (file.State == FolderFileState.OnChannel)
                    {
                        var side = QueueItem.For(video, batch, pair.ChannelId, now.AddMilliseconds(items.Count), serverEncodes);
                        (side.PairId, side.RefuseDeleted, side.AlreadyImported) = (pair.Id, true, true);
                        (side.Sha256, side.FingerprintHash, side.ServerItemId, side.VideoId) = (file.Sha256, file.Edges, file.ItemId, file.VideoId);
                        side.AttachToExisting();
                        var date = OriginalDate(video);
                        if (date is not null && date == file.DateSent) side.Steps.Single(s => s.Kind == ImportStepKind.ExistingDate).Status = StepStatus.Skipped;
                        (file.Side, file.SideSend, file.QueueId) = (listed.Side, SideSend.Queueing, side.Id);
                        // One that cannot be read now is not settled: it stays wanted
                        if (video.Unread is null) (file.DateInfo, file.DateSent, file.DateWanted) = (InfoOf(pair, listing, listed, tables), date, false);
                        items.Add(side);
                        continue;
                    }
                    if (video.Unread is { } unread)
                    {
                        // Its date, who may see it and its title are not known: not uploaded until they are
                        (file.State, file.Reason) = (FolderFileState.New, unread);
                        continue;
                    }
                    if (opens[file] is { } refused || video.Size != file.Size || video.LastModifiedMs != file.ModifiedMs)
                    {
                        if (opens[file] == "file_denied") (file.State, file.Reason) = (FolderFileState.Unusable, "file_denied");
                        else Restart(file, now);
                        continue;
                    }
                    var item = QueueItem.For(video, batch, pair.ChannelId, now.AddMilliseconds(items.Count), serverEncodes, transcribe, pair.Choices.Translate);
                    (item.PairId, item.RefuseDeleted) = (pair.Id, !file.AllowDeleted);
                    (file.State, file.QueueId, file.Reason) = (FolderFileState.Queueing, item.Id, null);
                    (file.Side, file.SideSend, file.Info) = (listed.Side, SideSend.None, InfoOf(pair, listing, listed, tables));
                    (file.DateInfo, file.DateSent, file.DateWanted) = (file.Info, OriginalDate(video), false);
                    items.Add(item);
                }
                foreach (var file in changed)
                    if (file.QueueId is { } id) live.ByQueue[id] = file;
                _store.SaveFiles(pair.Id, changed, []);
            }
            BeforeAdding?.Invoke();
            _queue.Add(items);
            AfterAdding?.Invoke();
            lock (_gate)
            {
                foreach (var file in changed)
                {
                    if (file.State == FolderFileState.Queueing) file.State = FolderFileState.Queued;
                    if (file.SideSend == SideSend.Queueing) file.SideSend = SideSend.None;
                }
                _store.SaveFiles(pair.Id, changed, []);
            }
            // Some may have ended before they were marked
            QueueChanged(null);
        }
    }

    private const int DatesAtOnce = 4;
    private const int DateTriesMost = 3;

    /// <summary>
    /// The original dates a full check found next to videos that are on the channel already. Not through the queue: there can be
    /// thousands, and each is one small request. What is sent is written down, so it is sent once; what a check that ended early
    /// left is sent by the next one. The site keeps a date that a person chose there.
    /// </summary>
    private async Task DatesAsync(Live live, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        List<FolderFile> wanted;
        // One the site failed on goes last, so it does not stand in the way of the others
        lock (_gate) wanted = live.Files.Values.Where(f => f is { Gone: false, DateWanted: true, State: FolderFileState.OnChannel, ItemId: not null } && listing.Videos.ContainsKey(f.Path))
            .OrderBy(f => f.DateTries).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var tables = new Dictionary<string, MetadataCsv?>();
        var done = 0;
        foreach (var chunk in wanted.Chunk(AddAtOnce))
        {
            var dates = new Dictionary<string, string?>();
            var unknown = new HashSet<string>();
            foreach (var folder in chunk.GroupBy(f => FolderOf(f.Path)))
            {
                foreach (var video in Scan(pair, folder.Key, folder.Select(f => NameOf(f.Path)).ToHashSet(), ct))
                {
                    var path = folder.Key.Length == 0 ? video.FileName : folder.Key + "/" + video.FileName;
                    dates[path] = OriginalDate(video);
                    if (video.Unread is not null) unknown.Add(path);
                }
            }
            lock (_gate)
            {
                var gone = chunk.Where(f => !dates.ContainsKey(f.Path)).ToList();
                foreach (var file in gone) file.DateWanted = false;
                _store.SaveFiles(pair.Id, gone, []);
            }
            foreach (var part in chunk.Where(f => dates.ContainsKey(f.Path)).Chunk(5 * DatesAtOnce))
            {
                ct.ThrowIfCancellationRequested();
                Show(live, FolderWork.Dates, new FolderProgress.Counted(done, wanted.Count));
                done += part.Length;
                var (sent, kept, refused) = (0, 0, 0);
                Exception? stop = null;
                try
                {
                    await Parallel.ForEachAsync(part, new ParallelOptions { MaxDegreeOfParallelism = DatesAtOnce, CancellationToken = ct }, async (file, token) =>
                    {
                        lock (_gate)
                        {
                            if (stop is not null) return;
                            if (unknown.Contains(file.Path))
                            {
                                // It may have one: the next full recheck reads the info files again
                                file.DateWanted = false;
                                refused++;
                                return;
                            }
                        }
                        var date = dates[file.Path];
                        try
                        {
                            var isNew = date is not null && date != file.DateSent;
                            var outcome = isNew ? await _api.AttachExistingDateAsync(file.ItemId!, Guid.NewGuid().ToString("N"), date!, token).ConfigureAwait(false) : null;
                            lock (_gate)
                            {
                                (file.DateInfo, file.DateSent, file.DateWanted, file.DateTries) = (InfoOf(pair, listing, listing.Videos[file.Path], tables), date ?? file.DateSent, false, 0);
                                if (outcome == "kept") kept++;
                                else if (isNew) sent++;
                            }
                        }
                        catch (ImportApiException ex)
                        {
                            var isPair = await ProblemOfAsync(pair, ex, token).ConfigureAwait(false) is not null;
                            lock (_gate)
                            {
                                // No answer says nothing about this video; an error on it alone does, after some tries
                                if (isPair && (ex.Status < 500 || ++file.DateTries < DateTriesMost)) stop ??= ex;
                                else
                                {
                                    // The next full recheck asks again
                                    file.DateWanted = false;
                                    refused++;
                                }
                            }
                        }
                    }).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        if (!live.Removed)
                        {
                            _store.SaveFiles(pair.Id, part, []);
                            if (sent + kept + refused > 0 && live.Pair.Result is { } result)
                            {
                                live.Pair = live.Pair with { Result = result with { Dates = result.Dates + sent, DatesKept = result.DatesKept + kept, DatesFailed = result.DatesFailed + refused } };
                                _store.SavePair(live.Pair);
                            }
                        }
                    }
                }
                if (stop is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(stop);
            }
        }
    }

    /// <summary>A copy that is still running may hold the file closed to others. Null: it opens; else why not.</summary>
    private async Task<string?> OpensAsync(FolderPair pair, string path, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var at in await _source.CandidatesAsync(FullPath(pair, path), ct).ConfigureAwait(false))
        {
            try
            {
                var opened = await _source.CallAsync(() => _source.Files.Open(at), true, ct).ConfigureAwait(false);
                await opened.Stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException) { last = ex; }
        }
        if (await LookAsync(pair, ct).ConfigureAwait(false) is not null) throw last!;
        return ImportQueue.ErrorCode(last!) == "file_denied" ? "file_denied" : "busy";
    }
}
