using System.Collections.ObjectModel;
using System.ComponentModel;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>What the list of questions needs of the rest of the app. None of it is called on the window's thread.</summary>
internal interface IFolderAsks
{
    IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths);
    Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct);
    /// <summary>Every call costs: once sent it is not cancelled, so that what was paid for is kept.</summary>
    Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channel);
    void Remember(string pair, string path, string seen, TitleSuggestion? title, string? refused);
    Task AnswerAsync(string pair, IReadOnlyDictionary<string, FolderAnswer> answers);
    void LeaveOut(string pair, string path);
}

internal sealed class FolderAsks(ImportWorkspace workspace) : IFolderAsks
{
    public IReadOnlyDictionary<string, ScannedVideo> Read(string pair, IReadOnlyCollection<string> paths) => workspace.Folders?.Read(pair, paths) ?? new Dictionary<string, ScannedVideo>();
    public Task<string> ExcerptAsync(ScannedVideo video, CancellationToken ct) => CaptionTitles.ReadExcerptAsync(video, SourceAccess.Default, ct);
    public Task<TitleSuggestion> SuggestAsync(string excerpt, string path, string channel) => workspace.Api.SuggestTitleAsync(excerpt, null, channel, CancellationToken.None);
    public void Remember(string pair, string path, string seen, TitleSuggestion? title, string? refused) => workspace.Folders?.Remember(pair, path, seen, title, refused);
    public Task AnswerAsync(string pair, IReadOnlyDictionary<string, FolderAnswer> answers)
    {
        workspace.Folders?.Answer(pair, answers);
        return Task.CompletedTask;
    }
    public void LeaveOut(string pair, string path) => workspace.Folders?.Decide(pair, [path], upload: false);
}

/// <summary>
/// The videos of a folder that wait for a title, and those with a caption file in an unknown language. Closed at first: nothing is
/// read and no title is asked for before a person opens it, and then only for the rows that are shown.
/// </summary>
public sealed partial class FolderAskList(FolderPairRow row, bool fixes = false) : ObservableObject
{
    /// <summary>The videos are up already, and their titles on the channel are changed (<see cref="TitleCheck"/>).</summary>
    internal bool Fixes { get; } = fixes;
    private int _kept;
    /// <summary>Their first try had no clear answer, so the title that is there now may be theirs.</summary>
    private int _perhaps;
    private readonly HashSet<string> _unsure = new(StringComparer.Ordinal);

    private const int FirstShown = 10;
    private const int MoreShown = 50;

    /// <summary>The service has no title for these captions: asking again would say the same.</summary>
    private static readonly string[] Final = ["captions_unavailable", "captions_no_speech", "invalid_excerpt", "title_suggestion_unusable"];
    private static readonly string[] Limits = ["daily_limit", "budget_spent", "translation_paused", "feature_off"];

    /// <summary>A request that failed is not sent again for so long by opening the list: each can count against the day's limit. The row has its Retry.</summary>
    private static readonly TimeSpan FailedFor = TimeSpan.FromHours(1);
    private readonly Dictionary<string, (Exception Error, DateTimeOffset At)> _failed = new(StringComparer.Ordinal);
    /// <summary>Tests: the next title may be asked for now</summary>
    internal Action? TurnGiven { get; set; }
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Two titles at once, over all folders.</summary>
    private static readonly SemaphoreSlim Workers = new(2);

    private readonly Dictionary<string, ScannedVideo?> _videos = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reading = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asking = new(StringComparer.Ordinal);
    /// <summary>Answered here, and perhaps still in what was read of the folder before that.</summary>
    private readonly HashSet<string> _answered = new(StringComparer.Ordinal);
    /// <summary>What was typed and chosen in rows that were hidden since.</summary>
    private readonly Dictionary<string, ReviewRow> _before = new(StringComparer.Ordinal);
    private IReadOnlyList<(string Key, FolderFile File)> _all = [];
    private int _limit = FirstShown;
    private int _count;
    private int _ready;
    private bool _anyAnswered;
    private CancellationTokenSource? _run;
    private string _stop = "";
    private volatile bool _stopped;

    internal IFolderAsks? Source { get; set; }
    internal Action<Action> Post { get; set; } = act => act();
    internal Action? Changed { get; set; }

    public FolderPairRow Row { get; } = row;
    public ObservableCollection<FolderAskRow> Rows { get; } = new();

    [ObservableProperty] private bool _isShown;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _body = "";
    /// <summary>Something waits, so there is a list to open.</summary>
    [ObservableProperty] private bool _hasAny;
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _toggleText = "";

    /// <summary>Why no more titles are suggested, said once for all rows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStopped))]
    private string _stoppedText = "";
    public bool HasStopped => StoppedText.Length > 0;

    /// <summary>Why the last answer was not saved.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = "";
    public bool HasError => Error.Length > 0;

    [ObservableProperty] private bool _isReading;
    [ObservableProperty] private bool _canUseAll;
    [ObservableProperty] private string _useAll = "";
    [ObservableProperty] private bool _canUploadAll;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore))]
    private string _more = "";
    public bool HasMore => More.Length > 0;

    /// <summary>How many wait for a title, shown or not.</summary>
    internal int Titles => Waiting.Count(f => f.File.AsksTitle);

    private IEnumerable<(string Key, FolderFile File)> Waiting => _all.Where(f => !_answered.Contains(f.Key));

    /// <summary>A file as it is asked about: once anything of it is another, its row is a new one.</summary>
    private static string KeyOf(FolderFile file) => string.Join("\n",
        [file.Path, file.Size.ToString(), file.ModifiedMs.ToString(), file.Ask?.Seen ?? "", file.AsksTitle ? "title" : "", .. (file.Ask?.Captions ?? []).Select(c => c.ToString())]);

    /// <param name="asked">The files, once the list is open</param>
    internal void Show(int count, IReadOnlyList<FolderFile>? asked)
    {
        var opens = asked is not null && !IsOpen;
        _count = count;
        // The ones that hold a video back come first
        _all = asked?.OrderBy(f => f.AsksTitle ? 0 : 1).Select(f => (KeyOf(f), f)).ToList() ?? [];
        _answered.IntersectWith(_all.Select(f => f.Key));
        if (opens)
        {
            // Opened again is asked again: the day, or the pause, may be over
            SetStop("");
            _answered.Clear();
        }
        IsOpen = asked is not null;
        if (!IsOpen)
        {
            foreach (var gone in Rows.ToList()) Remove(gone);
            _videos.Clear();
            _limit = FirstShown;
        }
        Place();
    }

    public void ShowMore()
    {
        _limit += MoreShown;
        Place();
    }

    // ---------------------------------------------------------------- The rows

    private void Place()
    {
        var wanted = Waiting.Take(_limit).ToList();
        var keys = wanted.Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in Rows.Where(r => !keys.Contains(r.Key)).ToList()) Remove(gone);
        foreach (var key in _videos.Keys.Where(k => !keys.Contains(k)).ToList()) _videos.Remove(key);

        var at = 0;
        foreach (var (key, file) in wanted)
        {
            if (!_videos.TryGetValue(key, out var video)) continue;
            var now = Rows.Skip(at).FirstOrDefault(r => r.Key == key);
            if (now is null)
            {
                Rows.Insert(at, now = Make(key, file, video));
                Ask(now);
            }
            else if (Rows.IndexOf(now) is var was && was != at) Rows.Move(was, at);
            at++;
        }
        Read(wanted.Where(w => !_videos.ContainsKey(w.Key) && !_reading.Contains(w.Key)).ToList());
        IsReading = wanted.Any(w => _reading.Contains(w.Key));
        ShowTexts();
    }

    private void Read(List<(string Key, FolderFile File)> files)
    {
        if (files.Count == 0 || Source is not { } source) return;
        foreach (var (key, _) in files) _reading.Add(key);
        var pair = Row.Id;
        _ = Task.Run(() =>
        {
            IReadOnlyDictionary<string, ScannedVideo> found;
            try
            {
                found = source.Read(pair, files.Select(f => f.File.Path).ToList());
            }
            catch (Exception ex)
            {
                // A share went away: what is known of the files is enough for an answer
                Serilog.Log.Warning(ex, "[Folders] The videos that wait for an answer could not be read");
                found = new Dictionary<string, ScannedVideo>();
            }
            Post(() =>
            {
                foreach (var (key, file) in files)
                {
                    _reading.Remove(key);
                    if (IsOpen) _videos[key] = found.GetValueOrDefault(file.Path);
                }
                Place();
            });
        });
    }

    private FolderAskRow Make(string key, FolderFile file, ScannedVideo? video)
    {
        var made = new FolderAskRow(this, key, file, video);
        if (_before.Remove(key, out var before)) made.Video.TakeChoices(before);
        made.Video.RequestTitleRetry = _ =>
        {
            Ask(made, again: true);
            return Task.CompletedTask;
        };
        made.PropertyChanged += RowChanged;
        return made;
    }

    private void Remove(FolderAskRow gone)
    {
        gone.PropertyChanged -= RowChanged;
        // Kept for when it is shown again, in the same words
        if (gone.Video.HasTypedTitle || gone.Video.HasTitleSuggestion || gone.Video.EditedTags is not null || gone.Video.LanguageChoices.Any(c => c.Language is not null)) _before[gone.Key] = gone.Video;
        gone.Video.LeftReview = true;
        gone.Leave();
        Rows.Remove(gone);
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderAskRow.CanSend)) CountSuggested();
    }

    private IEnumerable<FolderAskRow> Suggested => Rows.Where(r => r.AsksTitle && r.Video.HasTitleSuggestion && r.CanSend);

    private void CountSuggested()
    {
        var count = Suggested.Count();
        // The last words stay while the link goes away
        if (count >= 2) UseAll = Loc.Plural(Fixes ? "ImportTitle_AcceptAll" : "Folders_AskUse", count);
        CanUseAll = count >= 2;
    }

    private void ShowTexts()
    {
        if (Fixes) _count = Waiting.Count();
        HasAny = _count > 0;
        var done = !HasAny && _anyAnswered;
        IsShown = HasAny || done;
        if (Fixes) ShowCheck();
        else if (HasAny) (Title, Body) = (Loc.Format("Folders_AskTitle", _count), Loc.KeepLastWords(Loc.Get("Folders_AskBody")));
        else if (done) (Title, Body) = (Loc.Get("Folders_AskDone"), _ready > 0 ? Loc.Format("Folders_AskReady", _ready) : "");
        ToggleText = Loc.Get(IsOpen ? "Folders_AskHide" : "Folders_AskShow");
        var waiting = Waiting.Count();
        More = IsOpen && waiting > _limit ? Loc.Format("Folders_ShowMore", waiting - _limit) : "";
        CanUploadAll = !Fixes && IsOpen && Titles >= 2;
        StoppedText = _stop.Length == 0 || !IsOpen ? "" : Loc.KeepLastWords(Loc.Get(_stop));
        CountSuggested();
    }

    /// <summary>The check this list shows; null: none was asked for.</summary>
    internal TitleCheck? Check { get; private set; }

    internal void Show(TitleCheck? check)
    {
        if (check != Check)
        {
            Check?.Stop(this);
            (Check, Source) = (check, check);
            (_ready, _kept, _perhaps, _anyAnswered) = (0, 0, 0, false);
            ShowNotSaved(null);
            _before.Clear();
            _unsure.Clear();
            _failed.Clear();
            check?.Resume(this);
            Show(0, null);
        }
        if (check is not null) Show(0, check.Found);
    }

    private void ShowCheck()
    {
        IsShown = Check is not null;
        if (Check is not { } check) return;
        Title = check.IsRunning ? Loc.Get("Folders_TitlesChecking") : HasAny ? Loc.Format("Folders_TitlesFound", _count) : Loc.Get(check.Error is null && check.NotChecked == 0 ? "Folders_TitlesNone" : "Folders_TitlesStopped");
        var lines = new List<string>();
        if (check.IsRunning && check.Total > 0) lines.Add(Loc.Format("Folders_TitlesProgress", check.Done, check.Total));
        if (check.Error is { } error) lines.Add(error is ImportApiException api ? BulkImportViewModel.ErrorText(api) : Loc.Get("Folders_TitlesUnread"));
        if (HasAny) lines.Add(Loc.Get("Folders_TitlesBody"));
        if (_ready > 0) lines.Add(Loc.Format("Folders_TitlesChanged", _ready));
        if (_kept > 0) lines.Add(Loc.Format("Folders_TitlesKept", _kept));
        if (_perhaps > 0) lines.Add(Loc.Format("Folders_TitlesPerhaps", _perhaps));
        if (!check.IsRunning)
            foreach (var (key, count) in new[] { ("Folders_TitlesAway", check.Away), ("Folders_TitlesNeedRecheck", check.NeedRecheck), ("Folders_TitlesElsewhere", check.Elsewhere), ("Folders_TitlesGone", check.Gone), ("Folders_TitlesOwn", check.Titled) })
                if (count > 0) lines.Add(Loc.Format(key, count));
        Body = string.Join("\n", lines.SelectMany(l => l.Split('\n')).Select(Loc.KeepLastWords));
    }

    // ---------------------------------------------------------------- The suggested titles

    /// <summary>The page is on screen: titles may be asked for.</summary>
    internal void Resume()
    {
        _run ??= new CancellationTokenSource();
        Check?.Resume(this);
        foreach (var waits in Rows.Where(r => r.Pending).ToList()) Ask(waits);
    }

    /// <summary>The page was left: what has not been sent yet is not sent.</summary>
    internal void Pause()
    {
        _run?.Cancel();
        _run = null;
        Check?.Pause(this);
        if (!Fixes) (_anyAnswered, _ready) = (false, 0);
        ShowTexts();
    }

    /// <summary>Nothing is being read or asked for.</summary>
    internal bool IsIdle => _reading.Count == 0 && _asking.Count == 0;

    private void SetStop(string key) => (_stop, _stopped) = (key, key.Length > 0);

    private void Ask(FolderAskRow row, bool again = false)
    {
        var (file, video) = (row.File, row.Video);
        // What a person typed, or the title that came with the row from before, is not asked for again
        if (!row.AsksTitle || !again && (video.HasTypedTitle || video.HasTitleSuggestion)) return;
        row.Pending = false;
        if (!again && file.Suggestion is { } known && known.Of == (file.Ask?.Seen ?? ""))
        {
            if (known is { Ar: { } ar, En: { } en }) video.ShowSuggestion(new(ar, en), null, null);
            else video.SetTitleError(new ImportApiException(409, known.Refused ?? "", ""));
            return;
        }
        // Of a video that is up already the site may have captions of its own
        if (!Fixes && video.Video.Captions.Count == 0 && video.Video.UnlabelledCaptionPaths.Count == 0)
        {
            video.SetTitleStatus("ImportTitle_NoCaptions");
            return;
        }
        if (!again && _failed.TryGetValue(row.Key, out var failed) && Time.GetUtcNow() - failed.At < FailedFor)
        {
            ShowFailure(video, failed.Error);
            return;
        }
        if (_stopped)
        {
            video.SetTitleStatus("");
            return;
        }
        video.SetTitleStatus("ImportTitle_Loading");
        row.Pending = true;
        if (_run is { } run && Source is { } source && _asking.Add(row.Key)) _ = Task.Run(() => AskAsync(row, source, run.Token));
    }

    private async Task AskAsync(FolderAskRow row, IFolderAsks source, CancellationToken ct)
    {
        TitleSuggestion? title = null;
        Exception? error = null;
        var entered = false;
        try
        {
            await Workers.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            if (!_stopped && !row.Video.LeftReview)
            {
                var excerpt = await source.ExcerptAsync(row.Video.Video, ct).ConfigureAwait(false);
                // A turn may still be given while the page is being left
                ct.ThrowIfCancellationRequested();
                if (excerpt.Length == 0 && !Fixes) error = new ImportApiException(409, "captions_no_speech", "");
                else if (!_stopped && !row.Video.LeftReview)
                    title = await BulkImportViewModel.RetryTitleCallAsync(() => source.SuggestAsync(excerpt, row.File.Path, Row.Pair.ChannelId), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            // Before the next one has its turn: it would be sent as well
            if (error is ImportApiException { Code: var code } && Limits.Contains(code)) _stopped = true;
            if (entered) Workers.Release();
            TurnGiven?.Invoke();
        }
        try
        {
            if (title is not null && CaptionTitles.CanAccept(title)) source.Remember(Row.Id, row.File.Path, row.File.Ask?.Seen ?? "", title, null);
            else if (error is ImportApiException refused && Final.Contains(refused.Code)) source.Remember(Row.Id, row.File.Path, row.File.Ask?.Seen ?? "", null, refused.Code);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] A suggested title could not be kept");
        }
        Post(() => Take(row.Key, title, error));
    }

    private void Take(string key, TitleSuggestion? title, Exception? error)
    {
        _asking.Remove(key);
        if (error is ImportApiException limit && Limits.Contains(limit.Code))
        {
            SetStop(limit.Code is "daily_limit" or "budget_spent" ? "Folders_AskStopped" : "Folders_AskStoppedPaused");
            foreach (var waits in Rows.Where(r => r.Pending).ToList())
            {
                waits.Pending = false;
                waits.Video.SetTitleStatus("");
            }
            ShowTexts();
            return;
        }
        // One that never reached the site cost nothing: it is sent again with the next opening
        if (error is ImportApiException { Status: not 0 }) _failed[key] = (error, Time.GetUtcNow());
        else _failed.Remove(key);
        // The row may have been hidden and shown again since
        if (Rows.FirstOrDefault(r => r.Key == key) is not { Pending: true } row) return;
        if (title is null && error is null)
        {
            if (_run is not null) Ask(row, again: true);
            return;
        }
        row.Pending = false;
        if (title is not null) row.Video.ShowSuggestion(title, Check?.TargetOf(row.File.Path), null);
        else ShowFailure(row.Video, error!);
    }

    private static void ShowFailure(ReviewRow video, Exception error)
    {
        if (error is ImportApiException refused) video.SetTitleError(refused);
        else video.SetTitleStatus("ImportTitle_Failed", failed: true);
    }

    // ---------------------------------------------------------------- The answers

    /// <summary>Uploads the video under the title in its fields, or adds the caption files whose language was chosen.</summary>
    internal Task SendAsync(FolderAskRow row) => row.CanSend ? AnswerAsync([row], row.Answer(asItIs: false)) : Task.CompletedTask;

    internal Task SendAsItIsAsync(FolderAskRow row) => AnswerAsync([row], row.Answer(asItIs: true));

    /// <summary>The video, or of one that is up already its caption files.</summary>
    internal Task LeaveOutAsync(FolderAskRow row)
    {
        if (!row.AsksTitle) return AnswerAsync([row], new FolderAnswer { Captions = (row.File.Ask?.Captions ?? []).Select(mark => new CaptionAnswer(mark, null)).ToList() });
        return DoAsync([row.Key], 0, source =>
        {
            source.LeaveOut(Row.Id, row.File.Path);
            return Task.CompletedTask;
        });
    }

    internal async Task UseSuggestedAsync()
    {
        var rows = Suggested.ToList();
        if (Fixes)
        {
            // Each is a request of its own: those before one that fails are done
            var mine = Check;
            foreach (var one in rows)
            {
                await SendAsync(one).ConfigureAwait(true);
                // Meanwhile the page came in another language, or the list is that of another check: the rest is a person's to use
                if (HasError || _next is not null || Check != mine) return;
            }
            return;
        }
        var answers = rows.ToDictionary(r => r.File.Path, r => r.Answer(asItIs: false));
        if (rows.Count > 0) await DoAsync(rows.Select(r => r.Key).ToList(), rows.Count, source => source.AnswerAsync(Row.Id, answers)).ConfigureAwait(true);
    }

    /// <summary>The videos that wait for a title now, shown or not: what the person is asked about, and nothing that comes while they read it.</summary>
    internal IReadOnlyList<string> TitleKeys => Waiting.Where(f => f.File.AsksTitle).Select(f => f.Key).ToList();

    /// <summary>Under the title each has, or the one that was typed for it, with the tags and languages that were chosen.</summary>
    /// <param name="keys">The ones the person was asked about (<see cref="TitleKeys"/>)</param>
    internal Task UploadAllAsync(IReadOnlyList<string> keys)
    {
        var asked = keys.ToHashSet(StringComparer.Ordinal);
        var all = Waiting.Where(f => f.File.AsksTitle && asked.Contains(f.Key)).ToList();
        var answers = all.ToDictionary(f => f.File.Path, f =>
            (Rows.FirstOrDefault(r => r.Key == f.Key)?.Video ?? _before.GetValueOrDefault(f.Key)) is { } video
                ? FolderAskRow.AnswerOf(f.File, video, asItIs: !(video.HasOwnTitle && video.TitlesUsable))
                : new FolderAnswer { AsItIs = true, For = (f.File.Size, f.File.ModifiedMs) });
        return all.Count == 0 ? Task.CompletedTask : DoAsync(all.Select(f => f.Key).ToList(), all.Count, source => source.AnswerAsync(Row.Id, answers));
    }

    private Task AnswerAsync(IReadOnlyList<FolderAskRow> rows, FolderAnswer answer) =>
        DoAsync(rows.Select(r => r.Key).ToList(), rows.Count(r => r.AsksTitle), source => source.AnswerAsync(Row.Id, rows.ToDictionary(r => r.File.Path, _ => answer)));

    private async Task DoAsync(IReadOnlyList<string> keys, int uploads, Func<IFolderAsks, Task> answer)
    {
        if (Source is not { } source || keys.Any(_answered.Contains)) return;
        var check = Check;
        // Gone from the list at once: nothing is answered twice, and the next one is there for the keyboard
        _answered.UnionWith(keys);
        ShowNotSaved(null);
        Place();
        try
        {
            await Task.Run(() => answer(source)).ConfigureAwait(true);
            if (Latest is var list && list.Check == check) list.Done(keys, uploads);
        }
        catch (ImportApiException ex) when (Fixes && (ex.Code == "title_changed" || ex.Status == 404))
        {
            // Somebody wrote a title on the site meanwhile, or deleted the video: that stays
            if (Latest is var list && list.Check == check) list.Kept(keys, changed: ex.Status != 404);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] An answer could not be saved");
            if (Latest is var list && list.Check == check) list.NotSaved(keys, ex);
        }
        Latest.Changed?.Invoke();
    }

    private void Done(IReadOnlyList<string> keys, int uploads)
    {
        _anyAnswered = true;
        _ready += uploads;
        foreach (var key in keys) _before.Remove(key);
        if (Fixes) ShowTexts();
    }

    private void Kept(IReadOnlyList<string> keys, bool changed)
    {
        if (changed && keys.Any(_unsure.Contains)) _perhaps++;
        else _kept++;
        ShowTexts();
    }

    private void NotSaved(IReadOnlyList<string> keys, Exception ex)
    {
        _answered.ExceptWith(keys);
        // The site may have done it, and only its answer got lost
        if (ex is not ImportApiException { Status: >= 400 and < 500 }) _unsure.UnionWith(keys);
        ShowNotSaved(ex);
        Place();
    }

    private Exception? _notSaved;

    private void ShowNotSaved(Exception? ex)
    {
        _notSaved = ex;
        Error = ex is null ? "" : Loc.WithDetail(Loc.Get(Fixes ? "Folders_TitleNotChanged" : "Folders_AnswerNotSaved"), ex is ImportApiException api ? BulkImportViewModel.ErrorText(api) : null);
    }

    /// <summary>The same list on the page in another language: what comes back of an answer belongs there.</summary>
    private FolderAskList? _next;
    private FolderAskList Latest => _next?.Latest ?? this;

    // ---------------------------------------------------------------- The page in another language

    internal void TakeChoices(FolderAskList old)
    {
        old._next = this;
        _limit = old._limit;
        SetStop(old._stop);
        foreach (var (key, video) in old._before) _before[key] = video;
        foreach (var row in old.Rows) _before[row.Key] = row.Video;
        foreach (var (key, failed) in old._failed) _failed[key] = failed;
        (_anyAnswered, _ready, _kept, _perhaps) = (old._anyAnswered, old._ready, old._kept, old._perhaps);
        ShowNotSaved(old._notSaved);
        _unsure.UnionWith(old._unsure);
        if (Fixes)
        {
            (Check, Source) = (old.Check, old.Check);
            _answered.UnionWith(old._answered);
            _all = old._all;
            Check?.Take(this);
            if (_run is not null) Check?.Resume(this);
        }
        IsOpen = old.IsOpen;
    }
}

/// <summary>One video of the list, with the fields Bulk Import has for it and the answers below them.</summary>
public sealed partial class FolderAskRow : ObservableObject
{
    private readonly FolderAskList _list;

    internal FolderAskRow(FolderAskList list, string key, FolderFile file, ScannedVideo? video)
    {
        (_list, Key, File) = (list, key, file);
        Video = new ReviewRow(Shown(list.Row.Pair, file, video), file.Path, asks: true) { InFolder = true, NeedsBoth = list.Fixes,
            LiveTitle = list.Check?.TargetOf(file.Path)?.Title is { } live ? Loc.Format("Folders_TitleLive", live) : "" };
        _canSend = Sendable;
        Video.PropertyChanged += Edited;
        foreach (var choice in Video.LanguageChoices) choice.PropertyChanged += Edited;
    }

    internal string Key { get; }
    internal FolderFile File { get; }
    /// <summary>A title was asked for, or will be once the page is on screen.</summary>
    internal bool Pending { get; set; }

    public FolderAskList List => _list;
    public ReviewRow Video { get; }
    public bool AsksTitle => File.AsksTitle;
    /// <summary>The tags of a video that is up already are changed on the site.</summary>
    public bool HasTags => AsksTitle && !_list.Fixes;
    public bool HasAsItIs => AsksTitle && !_list.Fixes;
    public string Size => Loc.Bytes(File.Size);

    /// <summary>The video does not wait for its caption file.</summary>
    public string Note => AsksTitle ? "" : Loc.KeepLastWords(Loc.Get("Folders_AskCaptionNote"));
    public bool HasNote => !AsksTitle;

    public string SendText => Loc.Get(_list.Fixes ? "Folders_TitleUse" : AsksTitle ? "Folders_AskUpload" : "Folders_AskAddCaptions");
    public string AsItIsText => Loc.Get("Folders_AskAsItIs");
    public string LeaveText => Loc.Get(_list.Fixes ? "Folders_TitleLeave" : AsksTitle ? "Folders_AskLeave" : "Folders_AskLeaveCaptions");
    public string SendName => Loc.Format("Folders_ChoiceName", SendText, File.Path);
    public string AsItIsName => Loc.Format("Folders_ChoiceName", AsItIsText, File.Path);
    public string LeaveName => Loc.Format("Folders_ChoiceName", LeaveText, File.Path);

    [ObservableProperty] private bool _canSend;

    private bool Sendable => AsksTitle ? Video.ShowTitleFields && Video.TitlesUsable : Chosen.Count > 0;

    private void Edited(object? sender, PropertyChangedEventArgs e) => CanSend = Sendable;

    internal void Leave()
    {
        Video.PropertyChanged -= Edited;
        foreach (var choice in Video.LanguageChoices) choice.PropertyChanged -= Edited;
    }

    private IReadOnlyList<CaptionAnswer> Chosen => ChosenOf(File, Video);

    /// <summary>The caption files with a language the video has no captions in yet; the others go on waiting.</summary>
    private static IReadOnlyList<CaptionAnswer> ChosenOf(FolderFile file, ReviewRow video) => video.LanguageChoices.Where(c => c.Language is not null && !c.HasTaken)
        .Select(c => (file.Ask?.Captions?.FirstOrDefault(m => m.FileOf(file.Path) == c.FileName), c.Language))
        .Where(c => c.Item1 is not null).Select(c => new CaptionAnswer(c.Item1!, c.Language)).ToList();

    internal FolderAnswer Answer(bool asItIs) => AnswerOf(File, Video, asItIs);

    internal static FolderAnswer AnswerOf(FolderFile file, ReviewRow video, bool asItIs) => !file.AsksTitle ? new() { Captions = ChosenOf(file, video) } : new()
    {
        For = (file.Size, file.ModifiedMs),
        AsItIs = asItIs,
        TitleAr = asItIs || string.IsNullOrWhiteSpace(video.SuggestedTitleAr) ? null : video.SuggestedTitleAr.Trim(),
        TitleEn = asItIs || string.IsNullOrWhiteSpace(video.SuggestedTitleEn) ? null : video.SuggestedTitleEn.Trim(),
        Tags = video.EditedTags,
        Captions = ChosenOf(file, video),
    };

    /// <summary>The video as its row shows it: with what was answered before, and asking only what is still open.</summary>
    private static ScannedVideo Shown(FolderPair pair, FolderFile file, ScannedVideo? read)
    {
        var name = Path.GetFileName(file.Path);
        var asked = (file.Ask?.Captions ?? []).Select(m => m.FileOf(name)).ToHashSet(StringComparer.Ordinal);
        // It could not be read just now: its name is a title to answer about all the same
        if (read is null)
            return new(Path.Combine(pair.Folder, file.Path), file.Size, file.ModifiedMs, "", [], null, null, null, new ImportMetadata { FallbackTitle = Path.GetFileNameWithoutExtension(name) }, [])
            {
                UnlabelledCaptionPaths = asked.Select(caption => Path.Combine(pair.Folder, Path.GetDirectoryName(file.Path) ?? "", caption)).ToList(),
            };
        var said = (file.Answer?.Captions ?? []).ToList();
        var video = CaptionChoices.Apply(read, read.UnlabelledCaptionPaths.Select(path => (path, said.FirstOrDefault(c => c.File.FileOf(name) == Path.GetFileName(path) && !asked.Contains(Path.GetFileName(path)))?.Language)).ToList());
        if (file.Answer is { AsItIs: false } answer) video = CaptionTitles.ApplyTyped(video, answer.TitleAr, answer.TitleEn);
        return video with
        {
            UnlabelledCaptionPaths = video.UnlabelledCaptionPaths.Where(path => asked.Contains(Path.GetFileName(path))).ToList(),
            // The box below asks for the language itself
            Notes = video.Notes.Where(n => n.Code != ScanNoteCode.CaptionLanguageUnknown).ToList(),
        };
    }
}
