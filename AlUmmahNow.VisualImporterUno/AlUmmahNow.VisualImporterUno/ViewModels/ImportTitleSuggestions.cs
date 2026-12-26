using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

public sealed partial class BulkImportViewModel
{
    private readonly SemaphoreSlim _titleWorkers = new(2);
    private CancellationTokenSource? _titleRun;

    public string AcceptAllTitlesLabel => Loc.Get("ImportTitle_AcceptAll");

    partial void OnSelectedChannelChanged(ImportChannel? value)
    {
        ChannelMade = "";
        StartTitleSuggestions();
    }

    private void StopTitleSuggestions()
    {
        var run = _titleRun;
        _titleRun = null;
        run?.Cancel();
        run?.Dispose();
    }

    private void StartTitleSuggestions()
    {
        StopTitleSuggestions();
        if (!_attached || ReviewRows.Count == 0) return;
        _titleRun = new CancellationTokenSource();
        var ct = _titleRun.Token;
        var rows = ReviewRows.ToArray();
        var channelId = SelectedChannel?.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                    (row, token) => new ValueTask(LoadTitleAsync(row, channelId, token)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        });
    }

    private Task RetryTitleAsync(ReviewRow row)
    {
        if (_titleRun is null) return Task.CompletedTask;
        var ct = _titleRun.Token;
        var channelId = SelectedChannel?.Id;
        return Task.Run(() => LoadTitleAsync(row, channelId, ct), ct);
    }

    private void OnTitleUi(Action action, CancellationToken ct) =>
        _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, () => { if (!ct.IsCancellationRequested) action(); });

    private async Task LoadTitleAsync(ReviewRow row, string? channelId, CancellationToken ct)
    {
        if (!row.Video.HasPlaceholderTitle || row.LeftReview || ct.IsCancellationRequested) return;
        if (_workspace.IsDemo)
        {
            if (DemoImport.State == "title-suggestions")
                OnTitleUi(() =>
                {
                    if (row.Video.Captions.Count == 0 && row.Video.UnlabelledCaptionPaths.Count == 0)
                        row.SetTitleStatus("ImportTitle_NoCaptions");
                    else
                        row.ShowSuggestion(new("شرح كتاب الزكاة", "Explanation of the Book of Zakah"), null, channelId);
                }, ct);
            return;
        }

        var entered = false;
        try
        {
            await _titleWorkers.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            if (row.LeftReview) return;
            OnTitleUi(() => row.SetTitleStatus("ImportTitle_Loading"), ct);
            var video = row.Video;
            ExistingPlaceholderTitle? existing = null;
            if (channelId is not null && !video.Notes.Any(n => n.Code == ScanNoteCode.UnfinishedDownload))
            {
                var hash = await CaptionTitles.FileHashAsync(video, SourceAccess.Default, ct).ConfigureAwait(false);
                existing = await RetryTitleCallAsync(() => _workspace.Api.FindPlaceholderTitleAsync(channelId, hash, ct), ct).ConfigureAwait(false);
                if (existing is { Title: null })
                {
                    OnTitleUi(() => row.SetTitleStatus("ImportTitle_LiveTitleKept"), ct);
                    return;
                }
            }
            var excerpt = await CaptionTitles.ReadExcerptAsync(video, SourceAccess.Default, ct).ConfigureAwait(false);
            if (excerpt.Length == 0 && existing is null)
            {
                var hasSidecar = video.Captions.Count > 0 || video.UnlabelledCaptionPaths.Count > 0;
                OnTitleUi(() => row.SetTitleStatus(hasSidecar ? "ImportTitle_NoSpeech" : "ImportTitle_NoCaptions"), ct);
                return;
            }
            if (row.LeftReview) return;
            var pair = await RetryTitleCallAsync(() => _workspace.Api.SuggestTitleAsync(excerpt, existing?.VideoId, channelId, ct), ct).ConfigureAwait(false);
            OnTitleUi(() => row.ShowSuggestion(pair, existing, channelId), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ImportApiException ex)
        {
            OnTitleUi(() => row.SetTitleError(ex), ct);
        }
        catch (Exception)
        {
            OnTitleUi(() => row.SetTitleStatus("ImportTitle_Failed", failed: true), ct);
        }
        finally
        {
            if (entered) _titleWorkers.Release();
        }
    }

    private static async Task<T> RetryTitleCallAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await work().ConfigureAwait(false);
            }
            catch (ImportApiException ex) when (attempt < 2 && ex.IsRetryable && ex.Status != 429 && ex.Code is not ("budget_spent" or "translation_paused"))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), ct).ConfigureAwait(false);
            }
        }
    }

    [RelayCommand]
    private void AcceptAllTitles() => AcceptTitles(ReviewRows, SelectedChannel?.Id);

    internal static void AcceptTitles(IEnumerable<ReviewRow> rows, string? channelId)
    {
        foreach (var row in rows)
            if (row.Video.HasPlaceholderTitle && row.TitleChannelId == channelId && row.AcceptTitleCommand.CanExecute(null))
                row.AcceptTitleCommand.Execute(null);
    }
}

public sealed partial class ReviewRow
{
    internal volatile bool LeftReview;
    internal Func<ReviewRow, Task>? RequestTitleRetry { get; set; }
    internal ExistingPlaceholderTitle? TitleTarget { get; private set; }
    internal string? TitleChannelId { get; private set; }
    private TitleSuggestion? _acceptedTitle;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand))]
    private string _suggestedTitleAr = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand))]
    private string _suggestedTitleEn = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand))]
    private bool _hasTitleSuggestion;

    [ObservableProperty]
    private bool _titleFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitleStatus))]
    private string _titleStatus = "";

    [ObservableProperty]
    private string _livePlaceholderTitle = "";

    public bool HasTitleStatus => TitleStatus.Length > 0;
    public string AcceptTitleLabel => Loc.Get("ImportTitle_Accept");
    public string RetryTitleLabel => Loc.Get("ImportTitle_Retry");
    public string ArabicTitleLabel => Loc.Get("ImportTitle_Arabic");
    public string EnglishTitleLabel => Loc.Get("ImportTitle_English");
    public bool HasLivePlaceholderTitle => LivePlaceholderTitle.Length > 0;

    internal void SetTitleStatus(string key, bool failed = false)
    {
        if (LeftReview) return;
        TitleStatus = Loc.RightToLeftLine(Loc.Get(key));
        TitleFailed = failed;
        if (key == "ImportTitle_Loading") HasTitleSuggestion = false;
    }

    internal void SetTitleError(ImportApiException error)
    {
        var key = error.Code switch
        {
            "captions_unavailable" => "ImportTitle_NoCaptions",
            "captions_no_speech" => "ImportTitle_NoSpeech",
            "invalid_excerpt" => "ImportTitle_InvalidExcerpt",
            "title_suggestion_unusable" => "ImportTitle_Unusable",
            "title_changed" => "ImportTitle_LiveTitleKept",
            "budget_spent" => "ImportTitle_BudgetSpent",
            "translation_paused" or "feature_off" => "ImportTitle_Paused",
            "daily_limit" => "ImportTitle_DailyLimit",
            _ => "ImportTitle_Failed",
        };
        SetTitleStatus(key, failed: key == "ImportTitle_Failed" && error.IsRetryable);
    }

    internal void ShowSuggestion(TitleSuggestion suggestion, ExistingPlaceholderTitle? target, string? channelId)
    {
        if (LeftReview || !Video.HasPlaceholderTitle) return;
        if (!CaptionTitles.CanAccept(suggestion))
        {
            SetTitleStatus("ImportTitle_Failed", failed: true);
            return;
        }
        if (TitleChannelId != channelId || TitleTarget != target) _acceptedTitle = null;
        TitleChannelId = channelId;
        TitleTarget = target;
        LivePlaceholderTitle = target?.Title ?? "";
        OnPropertyChanged(nameof(HasLivePlaceholderTitle));
        SuggestedTitleAr = suggestion.Ar;
        SuggestedTitleEn = suggestion.En;
        HasTitleSuggestion = true;
        SetTitleStatus(target is null ? "ImportTitle_Ready" : "ImportTitle_Update");
    }

    /// <summary>The video as it goes to the queue: the accepted title, and the caption languages chosen here.</summary>
    internal (ScannedVideo Video, ExistingPlaceholderTitle? Target) ForQueue(string channelId)
    {
        var chosen = ChosenLanguages();
        if (TitleChannelId is not null && TitleChannelId != channelId) return (CaptionChoices.Apply(Video, chosen), null);
        var video = CaptionTitles.Apply(Video, _acceptedTitle);
        return (CaptionChoices.Apply(video, chosen), video == Video ? null : TitleTarget);
    }

    private bool CanAcceptTitle() => !LeftReview && HasTitleSuggestion && CaptionTitles.CanAccept(new(SuggestedTitleAr, SuggestedTitleEn));

    [RelayCommand(CanExecute = nameof(CanAcceptTitle))]
    private void AcceptTitle()
    {
        _acceptedTitle = new(SuggestedTitleAr, SuggestedTitleEn);
        SetTitleStatus("ImportTitle_Accepted");
    }

    [RelayCommand]
    private async Task RetryTitleAsync()
    {
        if (RequestTitleRetry is not { } retry) return;
        SetTitleStatus("ImportTitle_Loading");
        try { await retry(this); }
        catch (OperationCanceledException) { }
    }
}
