using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>What the check of a folder's titles asks of the folder and of the site.</summary>
internal interface ITitleSite
{
    /// <summary>The folder's files that are on its channel.</summary>
    IReadOnlyList<FolderFile> OnChannel(string pair);
    IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct);
    Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct);
    Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel);
    /// <summary>The site refuses when the title there is another than the one that was found.</summary>
    Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title);
}

internal sealed class TitleSite(ImportWorkspace workspace) : ITitleSite
{
    public IReadOnlyList<FolderFile> OnChannel(string pair) => workspace.Folders?.Files(pair, f => !f.Gone && f.State == FolderFileState.OnChannel) ?? [];
    public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths, CancellationToken ct) => workspace.Folders?.Read(pair, paths, ct) ?? new Dictionary<string, ScannedVideo>();
    public Task<ExistingPlaceholderTitle?> FindAsync(string channel, string sha256, CancellationToken ct) => workspace.Api.FindPlaceholderTitleAsync(channel, sha256, ct);
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string video, string channel) => workspace.Api.SuggestTitleAsync(excerpt, video, channel, CancellationToken.None);
    public Task UpdateAsync(ExistingPlaceholderTitle target, TitleSuggestion title) => workspace.Api.UpdatePlaceholderTitleAsync(target.ItemId, target.Title!, target.Snapshot!, title, CancellationToken.None);
}

/// <summary>
/// Looks for videos of one folder that are on the channel with only a number or a video's ID as their title. Only ever on a
/// person's request, as the site is asked once per video. It changes nothing: each new title is a person's.
/// </summary>
internal sealed class TitleCheck(ITitleSite site, string pair, string channel, Action changed) : IFolderAsks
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
    /// <summary>Recognized without being read whole, or not readable just now: the site can't be asked about them.</summary>
    public int NotChecked { get; private set; }
    public bool IsRunning { get; private set; } = true;
    public Exception? Error { get; private set; }

    public IReadOnlyList<FolderFile> Found { get { lock (_gate) return _found.ToList(); } }

    public ExistingPlaceholderTitle? TargetOf(string path) { lock (_gate) return _targets.TryGetValue(path, out var known) ? known.Target : null; }

    public void Stop() => _stop.Cancel();

    public async Task RunAsync()
    {
        var ct = _stop.Token;
        try
        {
            // One that was given a title here went up with it
            var files = site.OnChannel(pair).Where(f => f.Answer is not { TitleAr: not null } and not { TitleEn: not null }).ToList();
            Total = files.Count;
            Changed();
            foreach (var chunk in files.Chunk(ReadAtOnce))
            {
                var read = site.Read(pair, chunk.Select(f => f.Path).ToList(), ct);
                foreach (var file in chunk)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!read.TryGetValue(file.Path, out var video)) NotChecked++;
                    else if (video.HasPlaceholderTitle)
                    {
                        if (file.Sha256 is not { Length: > 0 } hash) NotChecked++;
                        else if (await BulkImportViewModel.RetryTitleCallAsync(() => site.FindAsync(channel, hash, ct), ct).ConfigureAwait(false) is { Title.Length: > 0, Snapshot.Length: > 0 } target)
                            Add(file, video, target);
                    }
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
            _found.Add(asks);
            _targets[file.Path] = (video, target);
        }
    }

    // ---------------------------------------------------------------- What the list needs

    public IReadOnlyDictionary<string, ScannedVideo> Read(string id, IReadOnlyCollection<string> paths)
    {
        lock (_gate) return paths.Where(_targets.ContainsKey).ToDictionary(path => path, path => _targets[path].Video);
    }

    public Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct) => CaptionTitles.ReadExcerptAsync(video, SourceAccess.Default, ct);

    /// <summary>The site keeps what it suggested for a video, so nothing is stored here.</summary>
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channelId) => site.SuggestAsync(excerpt, TargetOf(path)!.VideoId, channelId);

    public void Remember(string id, string path, string seen, TitleSuggestion? title, string? refused) { }

    public async Task AnswerAsync(string id, IReadOnlyDictionary<string, FolderAnswer> answers)
    {
        foreach (var (path, answer) in answers) await site.UpdateAsync(TargetOf(path)!, new(answer.TitleAr ?? "", answer.TitleEn ?? "")).ConfigureAwait(false);
    }

    public void LeaveOut(string id, string path) { }
}
