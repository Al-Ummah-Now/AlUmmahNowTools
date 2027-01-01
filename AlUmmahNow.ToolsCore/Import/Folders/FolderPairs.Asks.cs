namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>
/// The corrections Bulk Import offers, for videos that go up by themselves. A video without a real title waits for a person; one
/// with a caption file in an unknown language goes up, and only that file waits: once its language is told it is added to the video.
/// </summary>
public sealed partial class FolderPairs
{
    private static string PathOf(string folder, ScannedVideo video) => folder.Length == 0 ? video.FileName : folder + "/" + video.FileName;

    /// <summary>The caption files nothing tells the language of, as they are now. Read before the lock is taken: a share may be slow.</summary>
    private Dictionary<string, CaptionMark> Marks(IEnumerable<ScannedVideo> videos, CancellationToken ct)
    {
        var marks = new Dictionary<string, CaptionMark>(StringComparer.Ordinal);
        foreach (var video in videos)
            foreach (var path in video.UnlabelledCaptionPaths)
            {
                ct.ThrowIfCancellationRequested();
                // One that cannot be looked at is asked about all the same
                var stat = new Sources.SourceStat(0, 0);
                foreach (var at in _source.Candidates(path))
                {
                    try
                    {
                        stat = _source.Files.Stat(at);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                marks[path] = new(CaptionMark.NameOf(video.Path, path), stat.Length, stat.ModifiedMs);
            }
        return marks;
    }

    /// <summary>The video with what a person said about it.</summary>
    private static ScannedVideo Said(ScannedVideo video, FolderAnswer? answer, IReadOnlyDictionary<string, CaptionMark> marks)
    {
        if (answer is null) return video;
        if (!answer.AsItIs) video = CaptionTitles.ApplyTyped(video, answer.TitleAr, answer.TitleEn);
        if (answer.Tags is { } tags) video = video with { Metadata = video.Metadata with { Tags = tags } };
        if (answer.Captions is not { Count: > 0 } captions) return video;
        return CaptionChoices.Apply(video, video.UnlabelledCaptionPaths.Select(path => (path, captions.FirstOrDefault(c => c.File == marks.GetValueOrDefault(path))?.Language)).ToList());
    }

    /// <summary>What is still missing of a video that has what was <see cref="Said"/>; null: nothing.</summary>
    private static FolderAsk? AskOf(ScannedVideo video, FolderAnswer? answer, IReadOnlyDictionary<string, CaptionMark> marks, string near, bool title) => new FolderAsk
    {
        Title = title && video.HasPlaceholderTitle && answer?.AsItIs != true,
        Captions = video.UnlabelledCaptionPaths.Select(path => marks.GetValueOrDefault(path)).OfType<CaptionMark>().Where(mark => answer?.Captions?.Any(c => c.File == mark) != true).ToList() is { Count: > 0 } open ? open : null,
        Languages = video.Captions.Count > 0 ? video.Captions.Select(c => c.Language).ToList() : null,
        Seen = near,
    }.OrNone;

    private static FolderAnswer? Sent(FolderAnswer? answer) =>
        answer?.Captions is { } captions ? answer with { Captions = captions.Select(c => c with { Sent = true }).ToList() } : answer;

    /// <summary>
    /// A person's answers, by path. Each is written down before anything is queued, so none is lost: the next check uploads the
    /// videos, and adds to those that are up already the caption files whose language was told.
    /// </summary>
    public void Answer(string id, IReadOnlyDictionary<string, FolderAnswer> answers) => Change(id, live =>
    {
        var changed = new List<FolderFile>();
        foreach (var (path, said) in answers)
        {
            if (!live.Files.TryGetValue(path, out var file) || !file.IsAsked) continue;
            var open = file.Ask!.Captions ?? [];
            // Only what is asked about now: the list may have been drawn before a file changed
            var captions = (said.Captions ?? []).Where(c => open.Contains(c.File) && (c.Language is null || CaptionChoices.Languages.Contains(c.Language))).Select(c => c with { Sent = false }).ToList();
            var titled = file.AsksTitle && said.HasTitle;
            if (!titled && captions.Count == 0) continue;
            file.Answer = (file.Answer ?? new()).With(said with { AsItIs = titled && said.AsItIs, TitleAr = titled ? said.TitleAr : null, TitleEn = titled ? said.TitleEn : null, Captions = captions });
            file.Ask = (file.Ask with { Title = file.Ask.Title && !titled, Captions = open.Where(mark => captions.All(c => c.File != mark)).ToList() is { Count: > 0 } left ? left : null }).OrNone;
            changed.Add(file);
        }
        if (changed.Count == 0) return;
        _store.SaveFiles(live.Pair.Id, changed, []);
        // What is in the queue and has not sent its captions takes them along
        var along = changed.Where(f => f is { State: FolderFileState.Queued, QueueId: not null, OwesCaptions: true } && TakesAlong(f)).ToList();
        foreach (var file in along) file.Answer = Sent(file.Answer);
        _store.SaveFiles(live.Pair.Id, along, []);
        live.Wanted = true;
    });

    private bool TakesAlong(FolderFile file)
    {
        var said = file.Answer!.Captions!;
        return _queue.ChooseCaptions(file.QueueId!, video => CaptionChoices.Apply(video,
            video.UnlabelledCaptionPaths.Select(path => (path, said.FirstOrDefault(c => c.File.Name == CaptionMark.NameOf(video.Path, path))?.Language)).ToList()));
    }

    /// <summary>Every video that waits for a title goes up under the one it has.</summary>
    public void UploadAsTheyAre(string id)
    {
        Dictionary<string, FolderAnswer> all;
        lock (_gate)
        {
            if (Find(id) is not { } live) return;
            all = live.Files.Values.Where(f => f.AsksTitle).ToDictionary(f => f.Path, _ => new FolderAnswer { AsItIs = true });
        }
        Answer(id, all);
    }

    /// <summary>What a suggestion cost is not paid twice, also when the service had none to give.</summary>
    /// <param name="seen">What was next to the video when its captions were read (<see cref="FolderAsk.Seen"/>)</param>
    public void Remember(string id, string path, string seen, TitleSuggestion? title, string? refused = null)
    {
        lock (_gate)
        {
            if (Find(id) is not { } live || !live.Files.TryGetValue(path, out var file) || file.Ask?.Seen != seen) return;
            file.Suggestion = new(seen, title?.Ar, title?.En, refused);
            _store.SaveFiles(id, [file], []);
        }
    }

    /// <summary>The videos at these paths with all that lies next to them, for the rows that are on screen. Not on the window's thread.</summary>
    public IReadOnlyDictionary<string, ScannedVideo> Read(string id, IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        FolderPair pair;
        lock (_gate)
        {
            if (Find(id) is not { } live) return new Dictionary<string, ScannedVideo>();
            pair = live.Pair;
        }
        var found = new Dictionary<string, ScannedVideo>(StringComparer.Ordinal);
        foreach (var folder in paths.GroupBy(FolderOf))
            foreach (var video in Scan(pair, folder.Key, folder.Select(NameOf).ToHashSet(), ct)) found[PathOf(folder.Key, video)] = video;
        return found;
    }

    /// <summary>
    /// What lies next to a video that is up, or on its way, is another than when its caption files were asked about: one may be gone,
    /// or be named with its language now, which answers the question too.
    /// </summary>
    private void LookAtAsks(Live live, FolderListing listing, CancellationToken ct)
    {
        var pair = live.Pair;
        List<FolderFile> stale;
        lock (_gate)
            stale = live.Files.Values.Where(f => f is { AsksCaptions: true, AsksTitle: false } && f.State != FolderFileState.Queueing
                && listing.Videos.TryGetValue(f.Path, out var listed) && listed.Near != f.Ask!.Seen).ToList();
        foreach (var chunk in stale.Chunk(AddAtOnce))
        {
            var scanned = new Dictionary<string, ScannedVideo>(StringComparer.Ordinal);
            foreach (var folder in chunk.GroupBy(f => FolderOf(f.Path)))
                foreach (var video in Scan(pair, folder.Key, folder.Select(f => NameOf(f.Path)).ToHashSet(), ct)) scanned[PathOf(folder.Key, video)] = video;
            var marks = Marks(scanned.Values, ct);
            var changed = new List<FolderFile>();
            lock (_gate)
            {
                foreach (var file in chunk)
                {
                    if (!file.AsksCaptions || file.AsksTitle || !scanned.TryGetValue(file.Path, out var video) || video.Unread is not null) continue;
                    var listed = listing.Videos[file.Path];
                    video = Said(video, file.Answer, marks);
                    var ask = AskOf(video, file.Answer, marks, listed.Near, title: false);
                    var named = video.Captions.Any(c => file.Ask!.Languages?.Contains(c.Language) != true);
                    if (named && file.State == FolderFileState.Queued)
                    {
                        // Too late for its upload: looked at again once that is over
                        if (!_queue.ChooseCaptions(file.QueueId ?? "", before => before with { Captions = video.Captions, UnlabelledCaptionPaths = video.UnlabelledCaptionPaths, Notes = video.Notes })) continue;
                        file.Side = listed.Side;
                    }
                    else if (named && file.Side != listed.Side) file.SideSend = SideSend.Wanted;
                    file.Ask = ask;
                    changed.Add(file);
                }
                _store.SaveFiles(pair.Id, changed, []);
            }
            if (changed.Count > 0) Changed?.Invoke(pair.Id);
        }
    }
}
