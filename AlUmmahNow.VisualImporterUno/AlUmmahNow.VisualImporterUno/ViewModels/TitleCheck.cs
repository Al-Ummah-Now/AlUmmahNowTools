using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>What the check of a folder's titles asks of the folder and of the site.</summary>
internal interface ITitleSite
{
    /// <summary>The folder's files that are on its channel, with those that were deleted from the folder since.</summary>
    IReadOnlyList<FolderFile> OnChannel(string pair);
    IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct);
    Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct);
    Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel);
    /// <summary>The site refuses when the title there is another than the one that was found.</summary>
    Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title);
}

internal sealed class TitleSite(ImportApiClient api, FolderPairs? folders) : ITitleSite
{
    internal static bool IsUp(FolderFile file) => file.State == FolderFileState.OnChannel;

    public IReadOnlyList<FolderFile> OnChannel(string pair) => folders?.Files(pair, IsUp) ?? [];
    public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) => folders?.Read(pair, paths, ct) ?? new Dictionary<string, ScannedVideo>();
    public Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct) => api.FindPlaceholderTitleAsync(channel, sha256, ct);
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel) => api.SuggestTitleAsync(excerpt, video, channel, CancellationToken.None);
    public Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title) => api.UpdatePlaceholderTitleAsync(target.ItemId, target.Title!, target.Snapshot!, title, CancellationToken.None);
}

/// <summary>
/// Looks for videos of one folder that are on the channel with only a number or a video's ID as their title. Only ever on a
/// person's request, as the site is asked once per video. It changes nothing: each new title is a person's.
/// </summary>
internal sealed class TitleCheck(ITitleSite site, FolderPair pair, Action changed) : IFolderAsks
{
    /// <summary>Tells the page that shows it, which is another one once the language changed.</summary>
    public Action Changed { get; set; } = changed;

    private const int ReadAtOnce = 50;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<FolderFile> _found = [];
    private readonly Dictionary<string, (ScannedVideo Video, ExistingPlaceholderTitle Target)> _targets = new(StringComparer.Ordinal);

    public int Total { get; private set; }
    public int Done { get; private set; }
    /// <summary>Not readable just now.</summary>
    public int Away { get; private set; }
    /// <summary>Recognized without being read whole, which a full recheck does.</summary>
    public int NeedRecheck { get; private set; }
    /// <summary>The site can't say which video it is: not uploaded with Tools, or known only by name and length.</summary>
    public int Elsewhere { get; private set; }
    /// <summary>No longer in the folder, so nothing is known of their titles here.</summary>
    public int Gone { get; private set; }
    /// <summary>Their files have a title, which says nothing about the one on the site. Asking about each would be a request for every video.</summary>
    public int Titled { get; private set; }
    public int NotChecked => Away + NeedRecheck + Elsewhere + Gone;
    public bool IsRunning { get; private set; } = true;
    public Exception? Error { get; private set; }

    public IReadOnlyList<FolderFile> Found { get { lock (_gate) return _found.ToList(); } }

    public ExistingPlaceholderTitle? TargetOf(string path) { lock (_gate) return _targets.TryGetValue(path, out var known) ? known.Target : null; }

    public bool IsFor(FolderPair now) => (now.ChannelId, now.Folder) == (pair.ChannelId, pair.Folder);

    // ---------------------------------------------------------------- The page that shows it

    private object? _page;
    private TaskCompletionSource? _paused;

    /// <summary>The page in another language has it now: the one before it has no say any more.</summary>
    public void Take(object page) { lock (_gate) _page = page; }

    /// <summary>The page was left: nothing more is asked until somebody is back.</summary>
    public void Pause(object page)
    {
        lock (_gate)
            if (_page == page) _paused ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume(object page)
    {
        lock (_gate)
        {
            _page = page;
            _paused?.TrySetResult();
            _paused = null;
        }
    }

    public void Stop(object page)
    {
        lock (_gate)
            if (_page != page) return;
        _stop.Cancel();
    }

    private Task HereAsync(CancellationToken ct)
    {
        lock (_gate) return _paused?.Task.WaitAsync(ct) ?? Task.CompletedTask;
    }

    public async Task RunAsync()
    {
        var ct = _stop.Token;
        try
        {
            // One that was given a title here went up with it
            var files = site.OnChannel(pair.Id).Where(f => f.Answer is not { TitleAr: not null } and not { TitleEn: not null }).ToList();
            Total = files.Count;
            Changed();
            foreach (var chunk in files.Chunk(ReadAtOnce))
            {
                await HereAsync(ct).ConfigureAwait(false);
                var read = site.Read(pair.Id, chunk.Where(f => !f.Gone).Select(f => f.Path).ToList(), ct);
                foreach (var file in chunk)
                {
                    await HereAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (file.Gone) Gone++;
                    else if (!read.TryGetValue(file.Path, out var video)) Away++;
                    else if (!video.HasPlaceholderTitle) Titled++;
                    else if (file.Sha256 is not { Length: > 0 } hash)
                    {
                        // A full recheck reads only what has the size of a video on the channel
                        if (file.Matched == MatchedBy.NameLength || file.Matched == MatchedBy.Person && file.MatchedSize != file.Size) Elsewhere++;
                        else NeedRecheck++;
                    }
                    else if (await BulkImportViewModel.RetryTitleCallAsync(() => site.FindAsync(pair.ChannelId, hash, ct), ct).ConfigureAwait(false) is not { } target) Elsewhere++;
                    // Without a title: somebody wrote a real one there
                    else if (target is { Title.Length: > 0, Snapshot.Length: > 0 }) Add(file, video, target);
                    Done++;
                    Changed();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] The titles on the channel could not be checked");
            Error = ex;
        }
        IsRunning = false;
        if (!ct.IsCancellationRequested) Changed();
    }

    private void Add(FolderFile file, ScannedVideo video, ExistingPlaceholderTitle target)
    {
        // For the list it is a video that needs a title, like those that wait for one
        var asks = new FolderFile { Path = file.Path, Size = file.Size, ModifiedMs = file.ModifiedMs, State = FolderFileState.New, Ask = new() { Title = true, Seen = target.Snapshot } };
        lock (_gate)
        {
            // Two copies of one file are one video on the channel
            if (_targets.Values.Any(t => t.Target.VideoId == target.VideoId)) return;
            _found.Add(asks);
            _targets[file.Path] = (video, target);
        }
    }

    // ---------------------------------------------------------------- What the list needs

    public IReadOnlyDictionary<string, ScannedVideo> Read(string id, IReadOnlyCollection<string> paths)
    {
        lock (_gate) return paths.Where(_targets.ContainsKey).ToDictionary(path => path, path => _targets[path].Video);
    }

    public async Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct)
    {
        try
        {
            return await CaptionTitles.ReadExcerptAsync(video, SourceAccess.Default, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Serilog.Log.Warning(ex, "[Folders] A caption file could not be read, so the site's own captions are used");
            return "";
        }
    }

    /// <summary>The site keeps what it suggested for a video, so nothing is stored here.</summary>
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channelId) => site.SuggestAsync(excerpt, TargetOf(path)!.VideoId, pair.ChannelId);

    public void Remember(string id, string path, string seen, TitleSuggestion? title, string? refused) { }

    public async Task AnswerAsync(string id, IReadOnlyDictionary<string, FolderAnswer> answers)
    {
        foreach (var (path, answer) in answers) await site.UpdateAsync(TargetOf(path)!, new(answer.TitleAr ?? "", answer.TitleEn ?? "")).ConfigureAwait(false);
    }

    public void LeaveOut(string id, string path) { }
}
