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

    /// <summary>How many ticked rows have a suggested title that can be used and is not used yet.</summary>
    private int _openTitles;
    private bool _updatingTitles;

    /// <summary>Only where it saves something: one suggestion has its own button in its row.</summary>
    public bool ShowAcceptAllTitles => _openTitles >= 2;

    public string AcceptAllTitlesLabel => Loc.Plural("ImportTitle_AcceptAll", _openTitles);

    /// <summary>"12 titles accepted", after the link was pressed.</summary>
    [ObservableProperty]
    private string _titlesAccepted = "";

    private void SetOpenTitles(int count)
    {
        if (count == _openTitles) return;
        var shown = ShowAcceptAllTitles;
        _openTitles = count;
        // The last label stays while the link goes away
        if (ShowAcceptAllTitles)
        {
            TitlesAccepted = "";
            OnPropertyChanged(nameof(AcceptAllTitlesLabel));
        }
        if (shown != ShowAcceptAllTitles) OnPropertyChanged(nameof(ShowAcceptAllTitles));
    }

    private void CountTitles()
    {
        var channelId = SelectedChannel?.Id;
        var open = 0;
        foreach (var row in ReviewRows)
            if (row.CountedTitle = CanUseTitle(row, channelId)) open++;
        SetOpenTitles(open);
    }

    /// <summary>One row changed: only it is looked at again, however long the list is.</summary>
    private void CountTitle(ReviewRow row)
    {
        var open = CanUseTitle(row, SelectedChannel?.Id);
        if (open == row.CountedTitle) return;
        row.CountedTitle = open;
        SetOpenTitles(_openTitles + (open ? 1 : -1));
    }

    partial void OnSelectedChannelChanged(ImportChannel? value)
    {
        ChannelMade = "";
        TitlesAccepted = "";
        CountTitles();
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
        return Task.Run(() => LoadTitleAsync(row, channelId, ct, asked: true), ct);
    }

    /// <summary>Tests: there is no window's thread, and the demo asks its server too</summary>
    internal Action<Action>? TitlePost { get; set; }

    private void OnTitleUi(Action action, CancellationToken ct)
    {
        void Run()
        {
            if (!ct.IsCancellationRequested) action();
        }
        if (TitlePost is { } post) post(Run);
        else _dispatcher?.TryEnqueue(DispatcherQueuePriority.Low, Run);
    }

    internal async Task LoadTitleAsync(ReviewRow row, string? channelId, CancellationToken ct, bool asked = false)
    {
        if (!row.Video.HasPlaceholderTitle || row.LeftReview || ct.IsCancellationRequested) return;
        // Coming back to the page never asks again for a title that is there, nor replaces what the person wrote in it
        if (row.HasTitleSuggestion && row.TitleChannelId == channelId || row.HasTypedTitle && !asked) return;
        if (_workspace.IsDemo && TitlePost is null)
        {
            if (DemoImport.State == "title-suggestions")
                OnTitleUi(() =>
                {
                    if (row.Video.Captions.Count == 0 && row.Video.UnlabelledCaptionPaths.Count == 0)
                        row.SetTitleStatus("ImportTitle_NoCaptions");
                    else
                        row.ShowSuggestion(DemoImport.SuggestedTitle(row.Video), null, channelId);
                }, ct);
            return;
        }

        var entered = false;
        ExistingPlaceholderTitle? existing = null;
        try
        {
            await _titleWorkers.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            if (row.LeftReview) return;
            OnTitleUi(() => row.SetTitleStatus("ImportTitle_Loading"), ct);
            var video = row.Video;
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
            OnTitleUi(() => row.SetTitleError(ex, type: existing is null), ct);
        }
        catch (Exception)
        {
            OnTitleUi(() => row.SetTitleStatus("ImportTitle_Failed", failed: true, type: existing is null), ct);
        }
        finally
        {
            if (entered) _titleWorkers.Release();
        }
    }

    /// <summary>Tests: how long it waits before another try</summary>
    internal static Func<int, TimeSpan>? RetryWait { get; set; }

    internal static async Task<T> RetryTitleCallAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await work().ConfigureAwait(false);
            }
            catch (ImportApiException ex) when (attempt < 2 && ex.IsRetryable && ex.Status != 429 && ex.Code is not ("budget_spent" or "translation_paused" or "suggestion_failed"))
            {
                await Task.Delay(RetryWait?.Invoke(attempt) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1)), ct).ConfigureAwait(false);
            }
        }
    }

    [RelayCommand]
    private void AcceptAllTitles()
    {
        var accepted = 0;
        _updatingTitles = true;
        try
        {
            accepted = AcceptTitles(ReviewRows, SelectedChannel?.Id);
        }
        finally
        {
            _updatingTitles = false;
        }
        CountTitles();
        TitlesAccepted = accepted == 0 ? "" : Loc.Plural("ImportTitle_AcceptedAll", accepted);
    }

    /// <summary>
    /// A row the person unticked is not imported, so its suggestion stays open: ticked again, it is offered again.
    /// </summary>
    private static bool CanUseTitle(ReviewRow row, string? channelId) =>
        row.HasTitleSuggestion && row.IsSelected && !row.TitleAccepted && row.TitleChannelId == channelId
        && row.Video.HasPlaceholderTitle && row.AcceptTitleCommand.CanExecute(null);

    internal static int AcceptTitles(IEnumerable<ReviewRow> rows, string? channelId)
    {
        var accepted = 0;
        foreach (var row in rows)
        {
            if (!CanUseTitle(row, channelId)) continue;
            row.AcceptTitleCommand.Execute(null);
            accepted++;
        }
        return accepted;
    }
}

public sealed partial class ReviewRow
{
    internal volatile bool LeftReview;
    internal Func<ReviewRow, Task>? RequestTitleRetry { get; set; }
    internal ExistingPlaceholderTitle? TitleTarget { get; private set; }
    internal string? TitleChannelId { get; private set; }
    /// <summary>This row is in the page's count of titles that can be used.</summary>
    internal bool CountedTitle { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand), nameof(ToggleTitleCommand))]
    private string _suggestedTitleAr = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand), nameof(ToggleTitleCommand))]
    private string _suggestedTitleEn = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTitleFields), nameof(ShowTitleButton))]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand), nameof(ToggleTitleCommand))]
    private bool _hasTitleSuggestion;

    /// <summary>No title can be suggested, so a person may type one: in one language or in both.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTitleFields), nameof(ShowTitleButton))]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand), nameof(ToggleTitleCommand))]
    private bool _typesTitle;

    /// <summary>In a channel folder's list the row's answer stands for the button that accepts a title.</summary>
    internal bool InFolder { get; init; }

    /// <summary>The site changes a title only in both languages at once.</summary>
    internal bool NeedsBoth { get; init; }

    public bool ShowTitleFields => HasTitleSuggestion || TypesTitle;
    public bool ShowTitleButton => ShowTitleFields && !InFolder;

    /// <summary>What is in the fields was typed where nothing was suggested: no suggestion takes its place.</summary>
    internal bool HasTypedTitle { get; private set; }

    /// <summary>A person wrote what is in the fields, or changed what was suggested.</summary>
    internal bool HasOwnTitle => HasTypedTitle || HasTitleSuggestion && _suggested is { } made && (made.Ar, made.En) != (SuggestedTitleAr, SuggestedTitleEn);
    private TitleSuggestion? _suggested;

    /// <summary>Why nothing was suggested, for the way back from an accepted title.</summary>
    private (string Key, bool Failed) _noSuggestion;

    /// <summary>Under the fields' status: how to type a title, or why the one that was typed is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitleHint))]
    private string _titleHint = "";

    public bool HasTitleHint => TitleHint.Length > 0;

    /// <summary>The video is imported under the titles in the two fields, as they read when it is added to the queue.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TitleButtonLabel))]
    [NotifyCanExecuteChangedFor(nameof(AcceptTitleCommand), nameof(ToggleTitleCommand))]
    private bool _titleAccepted;

    partial void OnTitleAcceptedChanged(bool value) => HeadingChanged();

    /// <summary>The row is headed by the title the video goes up with.</summary>
    private void HeadingChanged()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(OtherTitle));
        OnPropertyChanged(nameof(HasOtherTitle));
        OnPropertyChanged(nameof(TagsName));
    }

    partial void OnSuggestedTitleArChanged(string value) => TitleEdited();
    partial void OnSuggestedTitleEnChanged(string value) => TitleEdited();

    /// <summary>An accepted title can still be edited; one that cannot be used says so instead of going up unnoticed.</summary>
    private void TitleEdited()
    {
        HeadingChanged();
        if (TypesTitle) HasTypedTitle = !IsBlank;
        ShowHint();
        if (TitleAccepted && TypesTitle) SetTitleText(TitlesUsable ? "ImportTitle_Accepted" : "");
        if (TitleAccepted && HasTitleSuggestion) SetTitleStatus(TitlesUsable ? "ImportTitle_Accepted" : "ImportTitle_Incomplete");
    }

    private bool IsBlank => string.IsNullOrWhiteSpace(SuggestedTitleAr) && string.IsNullOrWhiteSpace(SuggestedTitleEn);

    private void ShowHint() => TitleHint = !ShowTitleFields || !(TypesTitle || InFolder) || TitleAccepted && TitlesUsable || (HasTitleSuggestion || NeedsBoth) && TitlesUsable ? ""
        : Loc.KeepLastWords(Loc.Get(NeedsBoth ? BothHint : IsBlank || TitlesUsable ? "ImportTitle_TypeOne" : "ImportTitle_TypeRefused"));

    private string BothHint => CaptionTitles.ProblemOf(SuggestedTitleAr, SuggestedTitleEn) switch
    {
        TitleProblem.Placeholder => "ImportTitle_IsNumber",
        TitleProblem.VideoWord => "ImportTitle_HasVideoWord",
        TitleProblem.LatinLetters => "ImportTitle_HasLatin",
        TitleProblem.Signs => "ImportTitle_HasSigns",
        TitleProblem.Language => "ImportTitle_TypeRefused",
        _ => "ImportTitle_Incomplete",
    };

    [ObservableProperty]
    private bool _titleFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitleStatus))]
    private string _titleStatus = "";

    [ObservableProperty]
    private string _livePlaceholderTitle = "";

    public bool HasTitleStatus => TitleStatus.Length > 0;
    public string TitleButtonLabel => Loc.Get(TitleAccepted ? "ImportTitle_Undo" : "ImportTitle_Accept");
    public string RetryTitleLabel => Loc.Get("ImportTitle_Retry");
    public string ArabicTitleLabel => Loc.Get("ImportTitle_Arabic");
    public string EnglishTitleLabel => Loc.Get("ImportTitle_English");
    /// <summary>The title a video that is up already has there; the row shows it with a suggestion and without one.</summary>
    internal string LiveTitle
    {
        get => _liveTitle;
        init => LivePlaceholderTitle = _liveTitle = value;
    }
    private readonly string _liveTitle = "";

    public bool HasLivePlaceholderTitle => LivePlaceholderTitle.Length > 0;

    private void SetTitleText(string key) => TitleStatus = key.Length == 0 ? "" : Loc.RightToLeftLine(Loc.Get(key));

    /// <param name="type">No title comes: one can be typed. Not for a video that is up already, whose title has a button of its own on the site</param>
    internal void SetTitleStatus(string key, bool failed = false, bool type = true)
    {
        if (LeftReview) return;
        SetTitleText(key);
        TitleFailed = failed;
        if (key is "ImportTitle_Loading") (HasTitleSuggestion, TypesTitle) = (false, false);
        else if (type && key is not ("ImportTitle_Ready" or "ImportTitle_Update" or "ImportTitle_Accepted" or "ImportTitle_Incomplete" or "ImportTitle_LiveTitleKept")) TypeTitle(key, failed);
        ShowHint();
    }

    /// <summary>The fields are there to type in, with the reason why nothing is suggested (none: the list says it for all).</summary>
    private void TypeTitle(string key, bool failed)
    {
        if (!Video.HasPlaceholderTitle) return;
        _noSuggestion = (key, failed);
        HasTitleSuggestion = false;
        if (!HasTypedTitle)
        {
            (TitleAccepted, TitleChannelId, TitleTarget, LivePlaceholderTitle) = (false, null, null, LiveTitle);
            OnPropertyChanged(nameof(HasLivePlaceholderTitle));
            (SuggestedTitleAr, SuggestedTitleEn) = ("", "");
        }
        TypesTitle = true;
        if (TitleAccepted) SetTitleText("ImportTitle_Accepted");
    }

    internal void SetTitleError(ImportApiException error, bool type = true)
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
        SetTitleStatus(key, failed: key == "ImportTitle_Failed" && error.IsRetryable, type);
    }

    internal void ShowSuggestion(TitleSuggestion suggestion, ExistingPlaceholderTitle? target, string? channelId)
    {
        if (LeftReview || !Video.HasPlaceholderTitle) return;
        if (!CaptionTitles.CanAccept(suggestion))
        {
            SetTitleStatus("ImportTitle_Failed", failed: true);
            return;
        }
        _suggested = suggestion;
        var (typedAr, typedEn) = HasTypedTitle ? (SuggestedTitleAr, SuggestedTitleEn) : ("", "");
        (TypesTitle, HasTypedTitle) = (false, false);
        var kept = TitleAccepted && TitleChannelId == channelId && TitleTarget == target && TitlesUsable;
        if (!kept) TitleAccepted = false;
        TitleChannelId = channelId;
        TitleTarget = target;
        LivePlaceholderTitle = LiveTitle.Length > 0 ? LiveTitle : target?.Title ?? "";
        OnPropertyChanged(nameof(HasLivePlaceholderTitle));
        if (!kept)
        {
            // A field somebody filled in keeps what they wrote
            SuggestedTitleAr = typedAr.Trim().Length > 0 ? typedAr : suggestion.Ar;
            SuggestedTitleEn = typedEn.Trim().Length > 0 ? typedEn : suggestion.En;
        }
        HasTitleSuggestion = true;
        SetTitleStatus(kept ? "ImportTitle_Accepted" : OpenStatus);
        OnPropertyChanged(nameof(TitleChannelId));
    }

    private string OpenStatus => TitleTarget is null ? "ImportTitle_Ready" : "ImportTitle_Update";

    /// <summary>The video under the title it goes up with: the accepted one, as long as it is used.</summary>
    internal ScannedVideo VideoShown => !TitleAccepted ? Video
        : TypesTitle ? CaptionTitles.ApplyTyped(Video, SuggestedTitleAr, SuggestedTitleEn) : CaptionTitles.Apply(Video, new(SuggestedTitleAr, SuggestedTitleEn));

    /// <summary>The video as it goes to the queue: the accepted title, and the tags and caption languages chosen here.</summary>
    internal (ScannedVideo Video, ExistingPlaceholderTitle? Target) ForQueue(string channelId)
    {
        var chosen = ChosenLanguages();
        if (TitleChannelId is not null && TitleChannelId != channelId) return (CaptionChoices.Apply(WithTags(Video), chosen), null);
        var video = VideoShown;
        return (CaptionChoices.Apply(WithTags(video), chosen), video == Video ? null : TitleTarget);
    }

    /// <summary>A suggestion is accepted in both languages, as it was made. What a person types needs one, and in a folder's list all is theirs to change.</summary>
    internal bool TitlesUsable => !NeedsBoth && (TypesTitle || InFolder) ? CaptionTitles.CanType(SuggestedTitleAr, SuggestedTitleEn) : CaptionTitles.CanAccept(new(SuggestedTitleAr, SuggestedTitleEn));

    private bool CanAcceptTitle() => !LeftReview && ShowTitleFields && !TitleAccepted && TitlesUsable;

    [RelayCommand(CanExecute = nameof(CanAcceptTitle))]
    private void AcceptTitle()
    {
        TitleAccepted = true;
        SetTitleStatus("ImportTitle_Accepted");
    }

    private bool CanToggleTitle() => CanAcceptTitle() || (!LeftReview && ShowTitleFields && TitleAccepted);

    /// <summary>The row's one button: accept the title, and once accepted, go back to the title the video had.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleTitle))]
    private void ToggleTitle()
    {
        if (!TitleAccepted)
        {
            AcceptTitle();
            return;
        }
        TitleAccepted = false;
        if (TypesTitle) SetTitleStatus(_noSuggestion.Key, _noSuggestion.Failed);
        else SetTitleStatus(OpenStatus);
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
