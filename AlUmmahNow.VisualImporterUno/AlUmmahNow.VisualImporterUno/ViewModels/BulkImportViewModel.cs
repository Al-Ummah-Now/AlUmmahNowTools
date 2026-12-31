using System.Collections.ObjectModel;
using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.ToolsCore.Transcription;
using LogLevel = AlUmmahNow.ToolsCore.Import.LogLevel;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// The Import page (wiki TOOLS-ADMIN TA-11): pick or make a channel, scan a folder, review what was found, put it in
/// the work queue, and follow the queue.
/// </summary>
public sealed partial class BulkImportViewModel : ObservableObject, IDisposable
{
    /// <summary>Spinners turn, except in demo frames, where they are drawn as a still, full ring (a ring caught mid-arc reads as "(" or «ر»).</summary>
    public static bool SpinnersMove => !(ImportWorkspace.IfStarted?.IsDemo ?? false);
    public bool SpinnerMovesHere => SpinnersMove;

    private readonly ShellState _shell;
    private readonly ImportWorkspace _workspace;
    internal ImportQueueLogs Logs { get; }
    private readonly DispatcherQueue? _dispatcher;
    private readonly Dictionary<string, string> _channelNames = new();
    private bool _attached;
    private bool _disposed;

    public BulkImportViewModel() : this(ShellState.Current, ImportWorkspace.Current,
        App.Current?.MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread())
    {
    }

    internal BulkImportViewModel(ShellState shell, ImportWorkspace workspace, DispatcherQueue? dispatcher)
    {
        _shell = shell;
        _encodeHere = shell.BrandPreferences.EncodeHere;
        _workspace = workspace;
        QueueRows = new VirtualQueueRows(CreateQueueRow);
        Logs = new ImportQueueLogs(_workspace.Queue, _workspace.Api);
        _dispatcher = dispatcher;
        ChannelSearch = new ChannelSearch(FindChannelsAsync, c => c.LocalizedName, Loc.Get("Import_ChannelNone"), TimeSpan.FromMilliseconds(300), ex => ChannelError = ex is null ? "" : ErrorText(ex));
        foreach (var c in DemoImport.Channels.Where(_ => _workspace.IsDemo)) _channelNames[c.Id] = c.LocalizedName;
        Attach();
        var settings = _workspace.Queue.Settings;
        _hashParallel = settings.ParallelFor(ImportStepKind.Hash) - 1;
        _encodeParallel = settings.ParallelFor(ImportStepKind.Encode) - 1;
        _uploadParallel = settings.ParallelFor(ImportStepKind.Upload) - 1;
        _attachParallel = settings.ParallelFor(ImportStepKind.Attach) - 1;
        if (_workspace.IsDemo && !DemoImport.Empty && !DemoImport.DubQueueScene && !DemoImport.LongQueueScene)
        {
            ChannelSearch.Show(DemoImport.Channels);
            if (Environment.GetEnvironmentVariable("TOOLS_DEMO_IMPORT_CHOSEN") != "none") SelectedChannel = DemoImport.Channels[0];
            FolderPath = DemoImport.Folder;
            ShowScan(DemoImport.State is "fixture-review" or "title-suggestions" && DemoImport.Fixture is { } fixture
                ? FolderScanner.Scan(fixture, true, "en") : DemoImport.Scan());
            UnfinishedShown = DemoImport.State == "unfinished-open";
        }
        _ = CheckEncodingAsync();
        SetUpTranscription();
    }

    // ---------------------------------------------------------------- Encoding (TA-12)

    /// <summary>"Encode on this computer", as the admin chose it; remembered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncodeHereShown), nameof(EncodeBody))]
    private bool _encodeHere;

    /// <summary>How many files in the queue the last change of the switch changed, or empty.</summary>
    [ObservableProperty]
    private string _encodeChanged = "";

    /// <summary>Why this computer cannot encode (no ffmpeg, no H.264 encoder), or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEncodeNote), nameof(CanChooseEncode), nameof(EncodeHereShown), nameof(EncodeBody))]
    private string _encodeNote = "";

    public bool HasEncodeNote => EncodeNote.Length > 0;

    /// <summary>The switch can be changed only when this computer can encode.</summary>
    public bool CanChooseEncode => !HasEncodeNote;

    /// <summary>The switch: off when the admin turned it off, and always when this computer cannot encode, so it never contradicts the note under it.</summary>
    public bool EncodeHereShown
    {
        get => EncodeHere && !HasEncodeNote;
        set
        {
            if (value == EncodeHereShown) return;
            if (CanChooseEncode) ChooseEncode(value);
            else OnPropertyChanged();
        }
    }

    /// <summary>Who encodes, matching the switch.</summary>
    public string EncodeBody => Loc.Get(EncodeHereShown ? "Import_EncodeBodyHere" : "Import_EncodeBodyServer");

    /// <summary>At once, for every file that is not uploaded yet.</summary>
    internal void ChooseEncode(bool here)
    {
        EncodeHere = here;
        if (!_workspace.IsDemo) _shell.SetEncodeHere(here);
        var changed = _workspace.Queue.SetServerEncodes(!here);
        EncodeChanged = changed == 0 ? "" : Loc.Plural(here ? "Import_EncodeNowHere" : "Import_EncodeNowServer", changed);
    }

    private async Task CheckEncodingAsync()
    {
        var problem = await _workspace.EncodeProblemAsync().ConfigureAwait(true);
        if (_disposed) return;
        EncodeNote = problem is null ? "" : Loc.Get("Import_EncodeNote_" + (problem == "ffmpeg_missing" ? "ffmpeg_missing" : "no_encoder"));
    }

    // ---------------------------------------------------------------- Speech to text (TA-13)

    /// <summary>Transcribe the batch's videos that bring no caption files of their own, on this computer.</summary>
    [ObservableProperty]
    private bool _transcribeHere = true;

    /// <summary>
    /// Ask the server to translate each video's captions (its transcript, or its own caption files, TA-20) into the
    /// site's other language: machine-made drafts a person publishes. Works without on-device transcription.
    /// </summary>
    [ObservableProperty]
    private bool _translateCaptions = true;

    /// <summary>What is said in the videos: 0 detect it, 1 Arabic, 2 English.</summary>
    [ObservableProperty]
    private int _spokenLanguageIndex;

    /// <summary>The models as the admin reads them ("Most accurate, 1.6 GB"), most accurate first.</summary>
    public ObservableCollection<string> ModelChoices { get; } = new();

    private IReadOnlyList<SpeechModel> _models = Array.Empty<SpeechModel>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelStatus))]
    private int _modelIndex = -1;

    /// <summary>False when this build cannot transcribe: the card says so and offers nothing.</summary>
    public bool CanTranscribe => _workspace.Transcriber.Available && _models.Count > 0;
    public bool CannotTranscribe => !CanTranscribe;

    /// <summary>Where whisper runs: the graphics card (its name on its own line) or the processor.</summary>
    public string DeviceText => _workspace.Transcriber.Device switch
    {
        { Gpu: true } d => Loc.WithDetail(Loc.Get("Import_TranscribeDeviceGpu"), d.Name + " (" + d.Backend + ")"),
        { } => Loc.Get("Import_TranscribeDeviceCpu"),
        null => "",
    };

    /// <summary>The chosen model: already here, or downloaded once (its size) the first time it is used.</summary>
    public string ModelStatus => ModelIndex >= 0 && ModelIndex < _models.Count
        ? _workspace.Transcriber.InstalledPath(_models[ModelIndex].Id) is not null
            ? Loc.Get("Import_TranscribeModelHere")
            : Loc.Get("Import_TranscribeModelDownload")
        : "";

    private void SetUpTranscription()
    {
        try
        {
            _models = _workspace.Transcriber.Models;
        }
        catch (Exception ex)
        {
            // An aun-core without the catalog: the card says this computer cannot transcribe
            Serilog.Log.Warning(ex, "[Import] No speech model catalog");
            _models = Array.Empty<SpeechModel>();
        }
        foreach (var m in _models) ModelChoices.Add(Loc.Format("Import_TranscribeModelItem", ModelName(m.Id), Loc.Bytes(m.SizeBytes)));
        var saved = _shell.BrandPreferences.SpeechModel ?? CoreTranscriber.DefaultModel;
        var index = _models.ToList().FindIndex(m => m.Id == saved);
        ModelIndex = _models.Count == 0 ? -1 : Math.Max(index, 0);
        if (!CanTranscribe) TranscribeHere = false;
    }

    partial void OnModelIndexChanged(int value)
    {
        if (value >= 0 && value < _models.Count && !_workspace.IsDemo) _shell.SetSpeechModel(_models[value].Id);
    }

    partial void OnTranscribeHereChanged(bool value)
    {
        if (value && !CanTranscribe) TranscribeHere = false;
    }

    /// <summary>A model in plain words: no whisper ids in Arabic lines (Uno reverses mixed runs).</summary>
    internal static string ModelName(string id)
    {
        var text = Loc.Get("ImportModel_" + id);
        return text == "ImportModel_" + id ? id : text;
    }

    /// <summary>The batch's transcription, or null when the admin left it off.</summary>
    private TranscribeChoice? Transcription() => TranscribeHere && CanTranscribe && ModelIndex >= 0
        ? new TranscribeChoice(SpokenLanguageIndex switch { 1 => "ar", 2 => "en", _ => null }, _models[ModelIndex].Id)
        : null;

    // ---------------------------------------------------------------- Channel

    public ChannelSearch ChannelSearch { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChannel), nameof(ChannelSummary))]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    private ImportChannel? _selectedChannel;

    [ObservableProperty]
    private string _channelError = "";

    /// <summary>The chosen channel was just made here: that, and who owns it. Goes with the next choice.</summary>
    [ObservableProperty]
    private string _channelMade = "";

    public bool HasChannel => SelectedChannel is not null;

    public string ChannelSummary => SelectedChannel is null
        ? ""
        : string.Join("\n", new[] { SelectedChannel.Handle is { Length: > 0 } h ? "@" + h : null, SelectedChannel.OwnerEmail }.Where(t => !string.IsNullOrEmpty(t)));

    private async Task<IReadOnlyList<ImportChannel>> FindChannelsAsync(string query, CancellationToken ct)
    {
        var found = await _workspace.Api.ListChannelsAsync(query, 1, ct);
        foreach (var c in found) _channelNames[c.Id] = c.LocalizedName;
        return found;
    }

    /// <summary>Translates a channel form field via admin-api <c>POST /api/translate/fields</c>.</summary>
    public Task<FieldTranslateItem> TranslateFieldAsync(string from, string to, string text, string field, CancellationToken ct = default) =>
        _workspace.Api.TranslateFieldAsync(from, to, text, field, ct);

    /// <summary>The owner field of a New channel dialog that is about to open; the caller disposes it with the dialog.</summary>
    public ChannelOwnerPicker NewOwnerPicker()
    {
        var (profile, account) = (_shell.Session.Profile, _shell.Session.Account);
        var self = new ChannelOwner(profile?.UserId ?? account?.UserId ?? "", account?.DisplayName, Email: account?.Email ?? profile?.Email);
        return new ChannelOwnerPicker(ChannelOwner.CanChoose(profile), self, _workspace.Api.SearchUsersAsync, TimeSpan.FromMilliseconds(300));
    }

    /// <summary>Result of attempting to create a bilingual channel from the Import dialog.</summary>
    /// <param name="OwnerRefused">The owner field says why</param>
    public sealed record CreateChannelOutcome(ChannelFormErrors? FieldErrors = null, string? Error = null, bool OwnerRefused = false)
    {
        public bool Succeeded => FieldErrors is null && Error is null && !OwnerRefused;
    }

    /// <summary>Makes a bilingual channel, the signed-in admin's or the chosen owner's, and picks it; answers field or form errors, or success.</summary>
    public async Task<CreateChannelOutcome> CreateChannelAsync(string nameEn, string nameAr, string? handle, string? descriptionEn, string? descriptionAr, ChannelOwnerPicker? owner = null)
    {
        var validation = ChannelValidation.Validate(nameEn, nameAr, descriptionEn, descriptionAr);
        var ownerClear = owner?.Check() ?? true;
        if (validation.HasErrors || !ownerClear) return new CreateChannelOutcome(FieldErrors: validation.HasErrors ? validation : null, OwnerRefused: !ownerClear);
        // As it is now: the field stays usable while the server answers
        var (chosen, email) = (owner?.Chosen, owner?.Email);
        try
        {
            var channel = await _workspace.Api.CreateChannelAsync(
                nameEn.Trim(),
                nameAr.Trim(),
                string.IsNullOrWhiteSpace(handle) ? null : handle.Trim().TrimStart('@'),
                string.IsNullOrWhiteSpace(descriptionEn) ? null : descriptionEn.Trim(),
                string.IsNullOrWhiteSpace(descriptionAr) ? null : descriptionAr.Trim(),
                chosen?.Id);
            // The answer does not name the owner
            if (channel.OwnerEmail is null && email is not null) channel = channel with { OwnerEmail = email };
            _channelNames[channel.Id] = channel.LocalizedName;
            ChannelSearch.Show([channel, .. ChannelSearch.Found]);
            SelectedChannel = channel;
            ChannelError = "";
            ChannelMade = chosen is null
                ? Loc.Get("Import_ChannelMadeSelf")
                : Loc.WithDetail(Loc.GetWithDetail("Import_ChannelMadeOther", ChannelOwnerPicker.NameOf(chosen)), chosen.AwaitsSignIn ? Loc.Get("Import_ChannelMadeInvited") : null);
            return new CreateChannelOutcome();
        }
        catch (ImportApiException ex) when (chosen is not null && ChannelOwnerPicker.Refusal(ex) is { } refused)
        {
            owner!.Error = refused;
            return new CreateChannelOutcome(OwnerRefused: true);
        }
        catch (ImportApiException ex) when (ex is { Status: 409, Code: "duplicate_channel_name" })
        {
            return new CreateChannelOutcome(Error: Loc.Get(chosen is null ? "Import_NewChannelNameUsedSelf" : "Import_NewChannelNameUsedOther"));
        }
        catch (ImportApiException ex) when (ex.Status == 409)
        {
            return new CreateChannelOutcome(Error: Loc.Get("Import_NewChannelTaken"));
        }
        catch (Exception ex)
        {
            return new CreateChannelOutcome(Error: ErrorText(ex));
        }
    }

    // ---------------------------------------------------------------- Folder and review

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private string _folderPath = "";

    [ObservableProperty]
    private bool _includeSubfolders;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private bool _isScanning;

    [ObservableProperty]
    private string _scanMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReview), nameof(ShowEmptyReview), nameof(ReviewSelectedText))]
    private int _reviewCount;

    public BatchRows<ReviewRow> ReviewRows { get; } = new();

    public bool HasReview => ReviewCount > 0;

    public bool ShowEmptyReview => !HasReview && QueueRows.Count == 0;

    [ObservableProperty]
    private string _reviewSummary = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReviewSelectedText))]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    private int _selectedCount;

    /// <summary>"214 of 230 selected", in the bar under the page.</summary>
    public string ReviewSelectedText => Loc.Format("Import_ReviewSelected", SelectedCount, ReviewCount);

    /// <summary>What was added, in the bar: other videos are still here to choose from.</summary>
    [ObservableProperty]
    private string _addStatus = "";

    /// <summary>What was added, in the queue: the page goes there once no video is left to choose.</summary>
    [ObservableProperty]
    private string _addedToQueue = "";

    /// <summary>Why nothing was added, or empty.</summary>
    [ObservableProperty]
    private string _addError = "";

    /// <summary>Videos were added; the queue on the page already has them.</summary>
    internal event Action? Added;

    [ObservableProperty]
    private string _addButtonText = "";

    [ObservableProperty]
    private bool _isAdding;

    private bool CanScan() => !IsScanning && !string.IsNullOrWhiteSpace(FolderPath);

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        IsScanning = true;
        ScanMessage = Loc.Get("Import_Scanning");
        var folder = CleanFolder(FolderPath);
        var subfolders = IncludeSubfolders;
        try
        {
            // A share may take a while to answer
            if (!await Task.Run(() => SourceAccess.Default.FolderExists(folder)))
            {
                ScanMessage = Loc.Get("Import_FolderMissing");
                return;
            }
            var result = await Task.Run(() => FolderScanner.Scan(folder, subfolders, batchLanguage: null));
            ShowScan(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var failure = ReadFailure.Of(ex);
            ScanMessage = Loc.WithDetail(Loc.GetWithDetail("Import_ScanFailed", ErrorText(failure.Code, null)), ReadText(failure.SystemName, failure.Number?.ToString(CultureInfo.InvariantCulture) ?? "", failure.Text, ""));
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>"Copy as path" on Windows puts quotes around it; \\server\share works as it is.</summary>
    internal static string CleanFolder(string path) => path.Trim().Trim('"').Trim();

    /// <summary>What the scan left out: unfinished downloads.</summary>
    public BatchRows<UnfinishedRow> UnfinishedRows { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnfinished), nameof(UnfinishedText))]
    private int _unfinishedCount;

    public bool HasUnfinished => UnfinishedCount > 0;

    public string UnfinishedText => Loc.Plural("Import_Unfinished", UnfinishedCount);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnfinishedToggle))]
    private bool _unfinishedShown;

    public string UnfinishedToggle => Loc.Get(UnfinishedShown ? "Import_UnfinishedHide" : "Import_UnfinishedShow");

    /// <summary>Joins the videos found, selected: it was asked for by name.</summary>
    public void AddUnfinished(UnfinishedRow row)
    {
        if (!UnfinishedRows.Remove(row)) return;
        UnfinishedCount = UnfinishedRows.Count;
        var review = CreateReviewRow(row.Video);
        ReviewRows.Add(review);
        if (_titleRun is null) StartTitleSuggestions();
        else _ = RetryTitleAsync(review);
        SumReview();
        // There is one now
        ScanMessage = string.Join("\n", ScanMessage.Split('\n').Where(l => l != Loc.Get("Import_NoVideos")));
    }

    private ReviewRow CreateReviewRow(ScannedVideo video)
    {
        var row = new ReviewRow(video) { RequestTitleRetry = RetryTitleAsync };
        row.PropertyChanged += ReviewRowChanged;
        return row;
    }

    private void SumReview()
    {
        ReviewCount = ReviewRows.Count;
        CountSelected();
        var (videos, dubs, size) = (Loc.Plural("Import_VideoCount", ReviewRows.Count), ReviewRows.Sum(r => r.Video.Dubs.Count), Loc.Bytes(ReviewRows.Sum(r => r.Video.Size)));
        ReviewSummary = ReviewRows.Count == 0 ? ""
            : dubs == 0 ? Loc.Format("Import_FoundSummary", videos, size)
            : Loc.Format("Import_DubSummary", videos, Loc.Plural("Import_DubCount", dubs), size);
        CountTitles();
        OnPropertyChanged(nameof(ShowEmptyReview));
    }

    internal void ShowScan(ScanResult result)
    {
        UnfinishedShown = false;
        AddStatus = AddedToQueue = AddError = TitlesAccepted = "";
        // An active entry already has this file. A finished entry can stay in the queue while the file is added again.
        var queued = _workspace.Queue.Items.Where(i => i.Phase != ItemPhase.Done).Select(i => i.Video.Path).ToHashSet(StringComparer.Ordinal);
        // Languages and tags chosen before a rescan stay chosen for the files still unplaced
        var chosen = ReviewRow.ChosenByPath(ReviewRows);
        var tags = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var row in ReviewRows)
            if (row.EditedTags is { } edited) tags[row.Video.Path] = edited;
        foreach (var row in ReviewRows) row.LeftReview = true;
        ReviewRows.Replace(result.Videos.Where(video => !queued.Contains(video.Path)).Select(video =>
        {
            var row = CreateReviewRow(video);
            row.RestoreChoices(chosen);
            if (tags.TryGetValue(video.Path, out var edited)) row.EditedTags = edited;
            return row;
        }));
        StartTitleSuggestions();
        var skipped = result.Videos.Count - ReviewRows.Count;
        UnfinishedRows.Replace(result.Unfinished.Where(video => !queued.Contains(video.Path)).Select(video => new UnfinishedRow(video)));
        UnfinishedCount = UnfinishedRows.Count;
        SumReview();
        var lines = new List<string>();
        if (result.Videos.Count == 0) lines.Add(Loc.Get("Import_NoVideos"));
        if (skipped > 0) lines.Add(Loc.Plural("Import_AlreadyQueued", skipped));
        lines.AddRange(result.Notes.Select(NoteText));
        ScanMessage = string.Join("\n", lines);
    }

    private bool _updatingSelection;

    private void ReviewRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not ReviewRow { LeftReview: false } row) return;
        switch (args.PropertyName)
        {
            case nameof(ReviewRow.IsSelected):
                if (_updatingSelection) return;
                SetSelectedCount(SelectedCount + (row.IsSelected ? 1 : -1));
                break;
            case nameof(ReviewRow.TitleAccepted):
                if (!row.TitleAccepted) TitlesAccepted = "";
                break;
            case nameof(ReviewRow.HasTitleSuggestion) or nameof(ReviewRow.SuggestedTitleAr) or nameof(ReviewRow.SuggestedTitleEn) or nameof(ReviewRow.TitleChannelId):
                break;
            default:
                return;
        }
        if (!_updatingTitles) CountTitle(row);
    }

    private void CountSelected() => SetSelectedCount(ReviewRows.Count(row => row.IsSelected));

    private void SetSelectedCount(int count)
    {
        SelectedCount = count;
        // The button that starts an import says for which brand
        AddButtonText = BrandText.With(Loc.Plural("Import_AddToQueue", count), _shell.ShownBrand);
    }

    [RelayCommand]
    private void SelectAll() => SetSelection(true);

    [RelayCommand]
    private void SelectNone() => SetSelection(false);

    private void SetSelection(bool selected)
    {
        _updatingSelection = true;
        try
        {
            foreach (var row in ReviewRows) row.IsSelected = selected && row.CanAdd;
        }
        finally
        {
            _updatingSelection = false;
        }
        CountSelected();
        CountTitles();
    }

    private bool CanAdd() => SelectedChannel is not null && SelectedCount > 0 && !IsAdding;

    /// <summary>A batch on admin-api for the folder, then the chosen files into the queue.</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddToQueueAsync()
    {
        var channel = SelectedChannel!;
        var chosen = ReviewRows.Where(r => r.IsSelected && r.CanAdd).ToList();
        var reviewed = chosen.Select(row => row.ForQueue(channel.Id)).ToArray();
        IsAdding = true;
        AddStatus = AddedToQueue = AddError = "";
        AddToQueueCommand.NotifyCanExecuteChanged();
        try
        {
            var name = Path.GetFileName(CleanFolder(FolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var transcribe = Transcription();
            var translate = TranslateCaptions;
            var batch = await _workspace.Api.CreateBatchAsync(channel.Id, string.IsNullOrWhiteSpace(name) ? null : name);
            _channelNames[channel.Id] = channel.LocalizedName;
            var now = DateTimeOffset.UtcNow;
            var serverEncodes = !EncodeHereShown;
            await Task.Run(() => _workspace.Queue.Add(reviewed.Select((row, index) =>
            {
                var item = QueueItem.For(row.Video, batch.Id, channel.Id, now.AddMilliseconds(index), serverEncodes, transcribe, translate);
                item.AcceptedTitleTarget = row.Target;
                // Also for a video the server has open from an earlier run, with the tags of its files
                if (chosen[index].EditedTags is not null) item.TagsRevision = 1;
                return item;
            })));
            var added = chosen.ToHashSet();
            foreach (var row in added) row.LeftReview = true;
            ReviewRows.Replace(ReviewRows.Where(row => !added.Contains(row)));
            TitlesAccepted = "";
            SumReview();
            // The new files are in the queue on the page before it says so and goes there
            if (QueueFilter is QueueGroup.NeedsYou or QueueGroup.Finished) QueueFilter = QueueGroup.All;
            if (From is { Length: > 0 }) ShowFrom(null);
            SyncQueue();
            var text = Loc.WithDetail(Loc.Plural("Import_Added", chosen.Count), channel.LocalizedName);
            if (HasReview) AddStatus = text;
            else AddedToQueue = text;
            Added?.Invoke();
        }
        catch (Exception ex)
        {
            AddError = ErrorText(ex);
        }
        finally
        {
            IsAdding = false;
            AddToQueueCommand.NotifyCanExecuteChanged();
        }
    }

    // ---------------------------------------------------------------- Queue

    /// <summary>The rows of the queue that <see cref="QueueFilter"/> shows.</summary>
    public VirtualQueueRows QueueRows { get; }

    /// <summary>Which files of the queue are shown. Select all and the buttons for many files act on these alone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything), nameof(OnlyNeedsYou), nameof(NeedsYouButtonText), nameof(ShowNeedsYouButton))]
    private QueueGroup _queueFilter;

    partial void OnQueueFilterChanged(QueueGroup value)
    {
        BulkRetryStatus = "";
        SyncQueue();
    }

    /// <summary>Where the files come from: all, by hand, and each channel folder. Only offered once there is a channel folder.</summary>
    public ObservableCollection<QueueSource> QueueSources { get; } = new();

    [ObservableProperty]
    private bool _hasQueueSources;

    /// <summary>Whose files the queue shows and counts, and its buttons act on; null: everybody's.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NothingShownText), nameof(ShowsEverything))]
    private QueueSource? _queueSource;

    partial void OnQueueSourceChanged(QueueSource? value)
    {
        BulkRetryStatus = "";
        SyncQueue();
    }

    private string? From => QueueSource?.PairId;
    public bool ShowsEverything => QueueFilter == QueueGroup.All && From is null;
    private bool IsFrom(QueueStatus status) => From is not { } from || (status.PairId ?? "") == from;

    internal void ReadSources()
    {
        var pairs = _workspace.IsDemo ? DemoFolders.QueuePairs : _workspace.Folders?.Pairs().Select(p => p.Pair).ToList() ?? [];
        var sources = pairs.Count == 0 ? [] : new List<QueueSource> { new(null, Loc.Get("Import_FromAll"), ""), new("", Loc.Get("Import_FromHand"), "") };
        sources.AddRange(pairs.Select(p => new QueueSource(p.Id, p.Channel?.LocalizedName ?? "", p.Folder)));
        if (sources.SequenceEqual(QueueSources)) return;
        var from = From;
        QueueSources.Clear();
        foreach (var source in sources) QueueSources.Add(source);
        HasQueueSources = sources.Count > 0;
        ShowFrom(from);
    }

    /// <param name="pairId">Null: everything; empty: what was added by hand</param>
    public void ShowFrom(string? pairId) => QueueSource = QueueSources.FirstOrDefault(s => s.PairId == pairId) ?? QueueSources.FirstOrDefault();

    public string NeedsYouText => Loc.Format("Import_FilterNeedsYou", _groups[QueueGroup.NeedsYou].Files);

    public string NeedsYouTip => Loc.Get("Import_NeedsYouTip");
    public bool HasNeedsYou => _groups[QueueGroup.NeedsYou].Files > 0;
    public bool OnlyNeedsYou => QueueFilter == QueueGroup.NeedsYou;

    /// <summary>In the bar, on screen wherever the page is: how many stopped, and one press to list those alone or all again.</summary>
    public bool ShowNeedsYouButton => HasNeedsYou || OnlyNeedsYou;
    public string NeedsYouButtonText => OnlyNeedsYou ? Loc.Get("Import_ShowWholeQueue") : NeedsYouText;

    /// <summary>Said in place of the rows when the filter has none.</summary>
    public string NothingShownText => QueueFilter == QueueGroup.All ? From is null ? "" : Loc.Get(From.Length == 0 ? "Import_FromHandNone" : "Import_FromNone") : Loc.Get("Import_FilterNone_" + QueueFilter);

    [ObservableProperty]
    private bool _nothingShown;

    private bool IsShown(string id) => _queueStatuses.TryGetValue(id, out var status) && IsShown(status);
    private bool IsShown(QueueStatus status) => IsFrom(status) && (QueueFilter == QueueGroup.All || status.Group == QueueFilter);

    /// <summary>Null: every file of the queue.</summary>
    private HashSet<string>? ShownIds() => ShowsEverything ? null
        : _queueStatuses.Where(entry => IsShown(entry.Value)).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>How the files that are shown stand.</summary>
    private QueueTotals Shown => _groups[QueueFilter];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueue))]
    private int _queueCount;

    public bool HasQueue => QueueCount > 0;

    [ObservableProperty]
    private string _queueSummary = "";

    /// <summary>A file can be paused: Pause all is offered.</summary>
    [ObservableProperty]
    private bool _canPauseAll;

    /// <summary>A file is paused: Resume all is offered (with Pause all when others still run).</summary>
    [ObservableProperty]
    private bool _canResumeAll;

    [ObservableProperty]
    private bool _canRecheckAll;

    /// <summary>Pause new uploads is on: files that started finish, the rest wait for Resume uploads.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewUploadsText), nameof(NewUploadsTip))]
    private bool _newPaused;

    /// <summary>One button: Pause new uploads, and Resume uploads once it is on.</summary>
    public string NewUploadsText => Loc.Get(NewPaused ? "Import_ResumeNew" : "Import_PauseNew");

    public string NewUploadsTip => Loc.Get(NewPaused ? "Import_ResumeNewTip" : "Import_PauseNewTip");

    [ObservableProperty]
    private bool _hasFinished;

    /// <summary>The choices for how many run at once, written per language (1 to 8; encodes 1 to 4; uploads 1 to 5).</summary>
    public IReadOnlyList<string> ParallelChoices { get; } = Enumerable.Range(1, 8).Select(n => Loc.Number(n)).ToList();

    public IReadOnlyList<string> EncodeChoices { get; } = Enumerable.Range(1, QueueSettings.MaxEncodes).Select(n => Loc.Number(n)).ToList();

    public IReadOnlyList<string> UploadChoices { get; } = Enumerable.Range(1, QueueSettings.MaxUploads).Select(n => Loc.Number(n)).ToList();

    // Picker positions: the count less one
    [ObservableProperty]
    private int _hashParallel;

    [ObservableProperty]
    private int _encodeParallel;

    [ObservableProperty]
    private int _uploadParallel;

    [ObservableProperty]
    private int _attachParallel;

    partial void OnHashParallelChanged(int value) => SetParallel(ImportStepKind.Hash, value);
    partial void OnEncodeParallelChanged(int value) => SetParallel(ImportStepKind.Encode, value);
    partial void OnUploadParallelChanged(int value) => SetParallel(ImportStepKind.Upload, value);
    partial void OnAttachParallelChanged(int value) => SetParallel(ImportStepKind.Attach, value);

    private void SetParallel(ImportStepKind kind, int index)
    {
        if (index < 0) return;
        _workspace.Queue.SetParallel(kind, index + 1);
    }

    [RelayCommand]
    private Task PauseAllAsync() => RunOnShown(only => _workspace.Queue.PauseAll(only));

    [RelayCommand]
    private Task ResumeAllAsync() => RunOnShown(only => _workspace.Queue.ResumeAll(only));

    [RelayCommand]
    private Task ToggleNewUploadsAsync()
    {
        var queue = _workspace.Queue;
        return Task.Run(() =>
        {
            if (queue.NewPaused) queue.ResumeNew();
            else queue.PauseNew();
        });
    }

    [RelayCommand]
    private Task RecheckAllAsync() => RunOnShown(only => _workspace.Queue.RecheckAll(only));

    private Task RunOnShown(Action<HashSet<string>?> act)
    {
        var shown = ShownIds();
        return Task.Run(() => act(shown));
    }

    [RelayCommand]
    private async Task ClearFinishedAsync()
    {
        EncodeChanged = "";
        // A chosen folder's alone, as every other button
        var only = From is null ? null : _queueStatuses.Where(entry => entry.Value.Clearable && IsFrom(entry.Value)).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        await Task.Run(() => _workspace.Queue.ClearDone(only));
    }

    public void Pause(QueueRow row) => _workspace.Queue.Pause(row.Id);
    public void Resume(QueueRow row) => _workspace.Queue.Resume(row.Id);
    public void Recheck(QueueRow row) => _workspace.Queue.Recheck(row.Id);
    public void Retry(QueueRow row) => _workspace.Queue.Retry(row.Id);
    public void LeaveToServer(QueueRow row) => _workspace.Queue.SetServerEncodes(true, row.Id);
    public void Remove(QueueRow row) => _workspace.Queue.Remove(row.Id);

    private readonly HashSet<string> _selectedQueueIds = new(StringComparer.Ordinal);

    public bool HasQueueSelection => _selectedQueueIds.Count > 0;
    public string QueueSelectionText => Loc.Plural("Import_QueueSelected", _selectedQueueIds.Count);
    public string RetryAllFailedText => Loc.Format("Import_RetryAllFailed", Shown.RetryableFailures);
    public bool CanRetrySelected => !IsSubmittingRetries && _selectedQueueIds.Any(id => _queueStatuses.GetValueOrDefault(id).Retryable);
    public bool CanRetryAllFailed => !IsSubmittingRetries && Shown.RetryableFailures > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetrySelected), nameof(CanRetryAllFailed))]
    private bool _isSubmittingRetries;

    [ObservableProperty]
    private string _bulkRetryStatus = "";

    [RelayCommand]
    private void SelectQueue() => SetQueueSelection(_queueStatuses.Where(entry => IsShown(entry.Value)).Select(entry => entry.Key), true);

    [RelayCommand]
    private void ClearQueueSelection() => SetQueueSelection(_selectedQueueIds.ToArray(), false);

    private void SetQueueSelection(IEnumerable<string> ids, bool selected)
    {
        foreach (var id in ids)
        {
            if (selected) _selectedQueueIds.Add(id);
            else _selectedQueueIds.Remove(id);
            if (QueueRows.Realized(id) is { } row) row.IsSelected = selected;
        }
        OnPropertyChanged(nameof(HasQueueSelection));
        OnPropertyChanged(nameof(QueueSelectionText));
        OnPropertyChanged(nameof(CanRetrySelected));
    }

    private void QueueRowSelected(string id, bool selected)
    {
        if (selected && !IsShown(id)) return;
        if (selected ? _selectedQueueIds.Add(id) : _selectedQueueIds.Remove(id))
        {
            OnPropertyChanged(nameof(HasQueueSelection));
            OnPropertyChanged(nameof(QueueSelectionText));
            OnPropertyChanged(nameof(CanRetrySelected));
        }
    }

    [RelayCommand]
    private Task RetrySelectedAsync() => CanRetrySelected ? SubmitRetriesAsync(_selectedQueueIds.ToArray()) : Task.CompletedTask;

    public bool HasThumbnailsToResend => Shown.Thumbnails > 0;
    public string ResendThumbnailsText => Loc.Format("Import_ResendThumbnails", Shown.Thumbnails);

    /// <summary>Only the pictures an older app sent with their bars; nothing else of their files is sent again.</summary>
    [RelayCommand]
    private Task ResendThumbnailsAsync()
    {
        var pictures = ShowsEverything ? null : _queueStatuses.Where(entry => entry.Value.Thumbnail && IsShown(entry.Value)).Select(entry => entry.Key).ToArray();
        return Task.Run(() => _workspace.Queue.ResendThumbnails(pictures));
    }

    public void ResendThumbnail(QueueRow row) => _workspace.Queue.ResendThumbnails([row.Id]);

    [RelayCommand]
    private Task RetryAllFailedAsync() => !CanRetryAllFailed ? Task.CompletedTask
        : SubmitRetriesAsync(ShowsEverything ? null : _queueStatuses.Where(entry => entry.Value.Failed && IsShown(entry.Value)).Select(entry => entry.Key).ToArray());

    private async Task SubmitRetriesAsync(string[]? selected)
    {
        IsSubmittingRetries = true;
        var skipped = selected?.Count(id => !_queueStatuses.GetValueOrDefault(id).Retryable) ?? _groups[QueueGroup.All].BlockedFailures;
        var retrying = selected is null ? _groups[QueueGroup.All].RetryableFailures : selected.Length - skipped;
        BulkRetryStatus = RetryStatus("Import_BulkRetrying", retrying, skipped);
        try
        {
            var result = await Task.Run(() => _workspace.Queue.RetryMany(selected));
            BulkRetryStatus = RetryStatus("Import_BulkRetryQueued", result.Queued, result.Skipped);
        }
        finally
        {
            IsSubmittingRetries = false;
        }
    }

    internal static string RetryStatus(string key, int count, int skipped)
    {
        var status = Loc.Plural(key, count);
        if (skipped > 0) status = Loc.Format("Import_BulkRetryWithSkipped", status, Loc.Plural("Import_BulkRetrySkipped", skipped));
        return Loc.RightToLeftLine(status);
    }

    /// <summary>The confirmation and its snapshot of files. Work added after the confirmation stays in the queue.</summary>
    public (ConfirmRequest Request, IReadOnlyList<string> Files) RemoveAllRequest(bool selectedOnly = false)
    {
        var items = _workspace.Queue.Items.Where(item => !selectedOnly || _selectedQueueIds.Contains(item.Id)).ToList();
        var uploads = items.Count(i => i.UploadUnfinished);
        var stays = Loc.Get("Import_RemoveAllBody");
        var title = Loc.Plural("Import_RemoveAllTitle", items.Count);
        var confirm = Loc.Get(selectedOnly ? "Import_RemoveSelectedName" : "Import_RemoveAllConfirm");
        return (new ConfirmRequest(title, uploads == 0 ? [stays] : [stays, Loc.Plural("Import_RemoveAllUploads", uploads)], confirm),
            items.Select(i => i.Id).ToList());
    }

    /// <summary>Removes these files (after the dialog).</summary>
    public async Task RemoveAllAsync(IReadOnlyCollection<string> files)
    {
        EncodeChanged = "";
        await Task.Run(() => _workspace.Queue.RemoveAll(files));
        SetQueueSelection(files, false);
    }

    /// <summary>Now, not once the page has followed.</summary>
    public bool QueueIsEmpty => _workspace.Queue.Count == 0;

    private readonly object _queueChanges = new();
    private readonly HashSet<string> _changedIds = new();
    private bool _rebuildQueue;
    private bool _syncScheduled;

    private void OnQueueChanged(string? id)
    {
        if (_dispatcher is null)
        {
            if (_attached && !_disposed) SyncQueue(id is null ? null : [id]);
            return;
        }

        lock (_queueChanges)
        {
            if (id is null)
            {
                _rebuildQueue = true;
                _changedIds.Clear();
            }
            else if (!_rebuildQueue) _changedIds.Add(id);
            if (_syncScheduled) return;
            _syncScheduled = true;
        }

        _ = DispatchQueueChangesAsync();
    }

    private async Task DispatchQueueChangesAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        if (_dispatcher!.TryEnqueue(DispatcherQueuePriority.Low, ApplyQueueChanges)) return;
        lock (_queueChanges) _syncScheduled = false;
    }

    private void ApplyQueueChanges()
    {
        string[]? ids;
        lock (_queueChanges)
        {
            ids = _rebuildQueue ? null : _changedIds.ToArray();
            _changedIds.Clear();
            _rebuildQueue = _syncScheduled = false;
        }
        if (_attached && !_disposed) SyncQueue(ids);
    }

    private QueueRow CreateQueueRow(QueueItem item)
    {
        var row = new QueueRow(item.Id, item.Video.FileName, TitleFor(item.Video.Metadata))
        {
            IsSelected = _selectedQueueIds.Contains(item.Id),
            SelectionChanged = QueueRowSelected,
        };
        UpdateQueueRow(item, row);
        return row;
    }

    private void UpdateQueueRow(QueueItem item, QueueRow row)
    {
        var recentLog = item.Phase is ItemPhase.Failed or ItemPhase.RetryWaiting ? _workspace.Queue.RecentLog(item.Id).Lines : [];
        row.Update(item, _channelNames.GetValueOrDefault(item.ChannelId), recentLog);
        if (row.ShowLog) Logs.Refresh(row);
    }

    private readonly Dictionary<string, QueueStatus> _queueStatuses = new();
    private readonly QueueTotals _everything = new();
    /// <summary>All files of the chosen source, and each group of them by itself</summary>
    private readonly Dictionary<QueueGroup, QueueTotals> _groups = Enum.GetValues<QueueGroup>().ToDictionary(group => group, _ => new QueueTotals());

    private void SyncQueue(IReadOnlyList<string>? changed = null)
    {
        var queue = _workspace.Queue;
        var whole = _groups[QueueGroup.All];
        // Other rows are shown: files came or went, or one goes from a group to another
        var moved = changed is null;
        if (changed is null)
        {
            _queueStatuses.Clear();
            foreach (var group in _groups.Values) group.Clear();
            _everything.Clear();
            foreach (var item in queue.Items) Update(item);
        }
        else
        {
            foreach (var id in changed)
                if (queue.Find(id) is { } item) Update(item);
        }

        // The next files that are added are seen
        if (_queueStatuses.Count == 0) QueueFilter = QueueGroup.All;
        if (moved)
        {
            // A row that is not shown is never acted on
            if (_selectedQueueIds.Where(id => !IsShown(id)).ToArray() is { Length: > 0 } hidden) SetQueueSelection(hidden, false);
            if (Logs.OpenRow is { } open && !IsShown(open.Id)) Logs.Close();
            QueueRows.Replace(ShowsEverything ? queue.Items : queue.Items.Where(item => IsShown(item.Id)).ToList());
        }

        QueueCount = _queueStatuses.Count;
        NothingShown = QueueCount > 0 && Shown.Files == 0;
        // Pausing what already stopped would only hide it from Needs you
        CanPauseAll = Shown.Pausable > 0 && QueueFilter != QueueGroup.NeedsYou;
        CanResumeAll = Shown.Count(ItemPhase.Paused) > 0;
        CanRecheckAll = Shown.Count(ItemPhase.ServerWorking) > 0;
        NewPaused = queue.NewPaused;
        HasFinished = Shown.Clearable > 0;
        QueueSummary = whole.Summary();
        OnPropertyChanged(nameof(NeedsYouText));
        OnPropertyChanged(nameof(HasNeedsYou));
        OnPropertyChanged(nameof(NeedsYouButtonText));
        OnPropertyChanged(nameof(ShowNeedsYouButton));
        OnPropertyChanged(nameof(CanRetrySelected));
        OnPropertyChanged(nameof(CanRetryAllFailed));
        OnPropertyChanged(nameof(RetryAllFailedText));
        OnPropertyChanged(nameof(HasThumbnailsToResend));
        OnPropertyChanged(nameof(ResendThumbnailsText));
        if (QueueCount == 0) BulkRetryStatus = "";
        if (_everything.Count(ItemPhase.Done) + _everything.Count(ItemPhase.NoVideo) == QueueCount) EncodeChanged = "";
        OnPropertyChanged(nameof(ShowEmptyReview));

        void Update(QueueItem item)
        {
            var status = QueueStatus.Of(item);
            if (!_queueStatuses.TryGetValue(item.Id, out var old))
                Count(status, 1);
            else if (status != old)
            {
                Count(old, -1);
                Count(status, 1);
                moved |= (QueueFilter != QueueGroup.All && old.Group != status.Group) || (From is not null && old.PairId != status.PairId);
            }
            _queueStatuses[item.Id] = status;
            if (QueueRows.Realized(item.Id) is { } row) UpdateQueueRow(item, row);
        }

        void Count(QueueStatus status, int direction)
        {
            _everything.Add(status, direction);
            if (!IsFrom(status)) return;
            whole.Add(status, direction);
            _groups[status.Group].Add(status, direction);
        }
    }

    internal static string Summary(IReadOnlyList<QueueItem> items)
    {
        var totals = new QueueTotals();
        foreach (var item in items) totals.Add(QueueStatus.Of(item), 1);
        return totals.Summary();
    }

    private readonly record struct QueueStatus(ItemPhase Phase, bool Existing, bool Pausable, bool Retryable, bool Failed, bool Thumbnail, bool Clearable, string? PairId)
    {
        /// <summary>Paused files wait because they were told to: nothing is wrong with them.</summary>
        public QueueGroup Group => Phase switch
        {
            ItemPhase.Failed or ItemPhase.NoVideo => QueueGroup.NeedsYou,
            ItemPhase.Done => QueueGroup.Finished,
            _ => QueueGroup.InProgress,
        };

        public static QueueStatus Of(QueueItem item) => new(item.Phase, item.AlreadyImported, item.Pausable, item.CanRetry, item.IsFailedRetryCandidate, item.ThumbnailNotTriedCut, item.Clearable, item.PairId);
    }

    private sealed class QueueTotals
    {
        private readonly int[] _phases = new int[Enum.GetValues<ItemPhase>().Length];
        private int _existing;
        public int Files { get; private set; }
        public int Pausable { get; private set; }
        public int RetryableFailures { get; private set; }
        public int BlockedFailures { get; private set; }
        /// <summary>Pictures an older app sent with their bars</summary>
        public int Thumbnails { get; private set; }
        public int Clearable { get; private set; }
        public int Count(ItemPhase phase) => _phases[(int)phase];

        public void Add(QueueStatus status, int direction)
        {
            Files += direction;
            _phases[(int)status.Phase] += direction;
            if (status is { Phase: ItemPhase.Done, Existing: true }) _existing += direction;
            if (status.Pausable) Pausable += direction;
            if (status is { Failed: true, Retryable: true }) RetryableFailures += direction;
            if (status is { Failed: true, Retryable: false }) BlockedFailures += direction;
            if (status.Thumbnail) Thumbnails += direction;
            if (status.Clearable) Clearable += direction;
        }

        public void Clear()
        {
            Array.Clear(_phases);
            Files = _existing = Pausable = RetryableFailures = BlockedFailures = Thumbnails = Clearable = 0;
        }

        public string Summary()
        {
            var parts = new List<string>();
            void Add(int count, string key)
            {
                if (count > 0) parts.Add(Loc.Plural(key, count).Replace(' ', '\u00A0'));
            }

            Add(Count(ItemPhase.Done) - _existing, "Import_SumDone");
            Add(_existing, "Import_SumExisting");
            Add(Count(ItemPhase.Running), "Import_SumRunning");
            Add(Count(ItemPhase.ServerWorking), "Import_SumServer");
            Add(Count(ItemPhase.Waiting), "Import_SumWaiting");
            Add(Count(ItemPhase.Held), "Import_SumHeld");
            Add(Count(ItemPhase.RetryWaiting), "Import_SumRetrying");
            Add(Count(ItemPhase.Paused), "Import_SumPaused");
            Add(Count(ItemPhase.Failed), "Import_SumFailed");
            Add(Count(ItemPhase.NoVideo), "Import_SumNoVideo");
            // A separator stays with the count before it, so no line starts with «·».
            return Loc.KeepLastWords(string.Join(Loc.IsArabic ? "، " : "\u00A0· ", parts));
        }
    }

    // ---------------------------------------------------------------- Words

    internal static string NoteText(ScanNote note)
    {
        if (note is { Code: ScanNoteCode.CaptionLanguageTwice, UsedFile: { } used })
            return Loc.GetWithDetail("ImportNote_CaptionUsed", used) + "\n" + Loc.GetWithDetail("ImportNote_CaptionLeftOut", note.Detail);
        if (note is { Code: ScanNoteCode.DubLanguageTwice, UsedFile: { } usedDub })
            return Loc.GetWithDetail("ImportNote_DubUsed", usedDub) + "\n" + Loc.GetWithDetail("ImportNote_DubLanguageTwice", note.Detail);
        var text = Loc.Get("ImportNote_" + note.Code);
        // A note that names its file inside the sentence ({0}); the others, and Arabic (a Latin name cannot sit inside an
        // Arabic line in Uno's text), take it on its own line after a colon
        return text.Contains("{0}") ? text.Replace("{0}", note.Detail ?? "") : Loc.WithDetail(text, note.Detail);
    }

    /// <summary>A failure in the app's words; admin-api's own words follow when it explained itself.</summary>
    internal static string ErrorText(string? code, string? raw)
    {
        if (code is null) return raw ?? "";
        if (code == "upload_refused" && raw == "PATCH failed with 409") code = "upload_offset_conflict";
        var text = Loc.Get("ImportError_" + code);
        if (string.IsNullOrEmpty(text) || text == "ImportError_" + code) text = Loc.Get("ImportError_unexpected");
        return code is "server" or "upload_refused" or "unexpected" or "invalid_caption" or "thumbnail_unreadable"
            ? Loc.WithDetail(text, raw)
            : text;
    }

    internal static string ErrorText(string? code, string? raw, ReadError? read) => read is null
        ? ErrorText(code, raw)
        : Loc.WithDetail(ErrorText(code, raw), ReadText(read.System, read.Number?.ToString(CultureInfo.InvariantCulture) ?? "", read.Text, read.Offset?.ToString(CultureInfo.InvariantCulture) ?? ""));

    internal static string RowErrorReason(StepState step)
    {
        var code = step.LastErrorCode switch
        {
            // Older queue snapshots may have saved the connectivity failure under the generic server code.
            "server" when step.LastError is "The server could not be reached" or "The server could not be reached." => "server_unreachable",
            "server" when step.Kind == ImportStepKind.Upload => "upload_refused",
            "upload_refused" when step.LastError == "PATCH failed with 409" => "upload_offset_conflict",
            var known => known,
        };
        var key = "ImportError_" + code;
        var reason = Loc.Get(key);
        return reason == key || string.IsNullOrEmpty(reason) ? Loc.Get("ImportError_unexpected") : reason;
    }

    /// <summary>"Windows error 59", the system's own text, and the byte the reading stopped at; a line each, empty ones left out.</summary>
    internal static string ReadText(string system, string number, string text, string offset)
    {
        string Num(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Loc.Number(n) : value;
        var lines = new List<string>();
        // An error number is a name, not a count: never grouped
        if (number.Length > 0) lines.Add(Loc.Format("ImportRead_" + system, Loc.IsArabic ? Loc.ToArabicDigits(number) : number));
        if (text.Length > 0) lines.Add(text);
        if (offset.Length > 0) lines.Add(Loc.Format("ImportRead_offset", Bytes(offset), Num(offset)));
        return string.Join("\n", lines);
    }

    internal static string ErrorText(Exception ex) => ErrorText(ImportQueue.ErrorCode(ex), ex.Message);

    internal static string StepName(string kind) => Loc.Get("ImportStep_" + kind);

    private static (string Name, string? Detail) StepLogDisplay(string kind)
    {
        if (kind == "ExistingThumbnail")
            return (Loc.Get("ImportStep_ExistingThumbnailLog"), null);
        if (kind == "ExistingDate")
            return (Loc.Get("ImportStep_ExistingDateLog"), null);
        if (kind.StartsWith("Dub:", StringComparison.Ordinal))
            return (DubName(kind["Dub:".Length..]), null);
        if (kind == "ExistingCaption")
            return (Loc.Get("ImportStep_ExistingCaptionLogPlain"), null);
        if (kind.StartsWith("ExistingCaption:", StringComparison.Ordinal) && kind["ExistingCaption:".Length..] is { Length: > 0 } language)
        {
            var (name, raw) = ResolveLanguage(language);
            return name is not null
                ? (Loc.Format("ImportStep_ExistingCaptionLog", name), null)
                : (Loc.Get("ImportStep_ExistingCaptionLogPlain"), raw);
        }
        return (Loc.Get("ImportStep_" + kind), null);
    }

    private static string StepLogLine(string key, string stepKind, params object?[] extraArgs)
    {
        var (name, detail) = StepLogDisplay(stepKind);
        object?[] args = extraArgs.Length == 0 ? [name] : [name, .. extraArgs];
        return Loc.WithDetail(Loc.Format(key, args), detail);
    }

    /// <summary>A log line in the app's words, from its code and arguments; the English text when the code is new.</summary>
    internal static string LogText(LogLine line)
    {
        var a = line.Args ?? Array.Empty<string>();
        string Arg(int i) => i < a.Length ? a[i] : "";
        string Num(int i) => long.TryParse(Arg(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Loc.Number(n) : Arg(i);
        return line.Code switch
        {
            // A file name, hash, id or reference goes on its own line: Uno only reverses the Arabic runs of a mixed line
            "title_suggest_updated" or "title_suggest_changed" => Loc.Get("ImportLog_" + line.Code),
            "added" or "sha" or "upload_opened" or "upload_reopened" or "uploaded" or "already_imported" => Loc.WithDetail(Loc.Get("ImportLog_" + line.Code), Arg(0)),
            "upload_restarted" => Loc.RightToLeftLine(Loc.Get("ImportLog_upload_restarted")),
            "paused" or "resumed" or "finished" or "session_ended" or "upload_not_taken" or "thumbnail_bars_cut" or "video_replaced" or "video_unchecked" or "video_undecided" or "no_video" or "no_video_found" => Loc.Get("ImportLog_" + line.Code),
            "report_failed" => Loc.WithDetail(Loc.Get("ImportLog_report_failed"), ErrorText(Arg(0), Arg(1))),
            "retry" or "started" or "stopped" or "done" or "skipped" => StepLogLine("ImportLog_" + line.Code, Arg(0)),
            "attempt" => StepLogLine("ImportLog_attempt", Arg(0), Num(1)),
            "attempt_failed" => Loc.WithDetail(StepLogLine("ImportLog_attempt_failed", Arg(0), Num(1), Num(3)), Loc.WithDetail(ErrorText(Arg(2), Arg(4)), ReadText(Arg(5), Arg(6), Arg(7), Arg(8)))),
            "failed" => Loc.WithDetail(Loc.WithDetail(StepLogLine("ImportLog_failed", Arg(0), Loc.Plural("ImportCount_attempts", Count(Arg(1)))), Loc.WithDetail(ErrorText(Arg(2), Arg(4)), ReadText(Arg(5), Arg(6), Arg(7), Arg(8)))), Reference(Arg(3))),
            // Reading the file itself: a share, a cloud placeholder
            "share_path" or "share_chosen" => Loc.WithDetail(Loc.Get("ImportLog_" + line.Code), Arg(0)),
            "share_back" or "hash_resumed" => Loc.Format("ImportLog_" + line.Code, Bytes(Arg(0))),
            "upload_kept" => Loc.Format("ImportLog_upload_kept", Num(0)),
            "sent_check" => Loc.Format("ImportLog_sent_check", Bytes(Arg(0))),
            "share_tool" => Loc.WithDetail(Loc.Get("ImportLog_share_tool"), Arg(0)),
            "encode_copy" => Loc.WithDetail(Loc.Get("ImportLog_encode_copy"), Arg(0)),
            "cloud_download" or "decode_again" => Loc.Get("ImportLog_" + line.Code),
            "read_failed" => Loc.WithDetail(Loc.WithDetail(ErrorText(Arg(0), null), ReadText(Arg(1), Arg(2), Arg(3), Arg(4))), Arg(5)),
            "sent" => Loc.Format("ImportLog_sent", Loc.Groups(a.Skip(1).Select(Part))),
            "sidecar_sending_thumbnail" => Loc.Format("ImportLog_sidecar_sending_thumbnail", SidecarBytes(Arg(0))),
            "sidecar_sending_caption" => SidecarSendingCaptionText(Arg(0), Arg(1)),
            "sidecar_thumbnail_outcome" => SidecarThumbnailOutcomeText(Arg(0)),
            "sidecar_date_outcome" when Arg(0) is "added" or "unchanged" or "kept" => Loc.Get("ImportLog_sidecar_date_" + Arg(0)),
            "sidecar_caption_outcome" => SidecarCaptionOutcomeText(Arg(0), Arg(1)),
            "left_out_size" => Loc.WithDetail(Loc.Format("ImportLog_left_out_size", Num(1)), Arg(0)),
            "left_out_unreadable" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_left_out_unreadable"), Arg(0)), Arg(1)),
            // Encoding here and the server's verdict (TA-12); sizes, encoder names and the server's raw words on their own lines
            "unreadable" => Loc.WithDetail(Loc.Get("ImportLog_unreadable"), Arg(0)),
            "server_encode_chosen" or "encode_here_chosen" or "server_encodes_target" or "server_encodes_started" or "renditions_sent" or "renditions_used" or "check_gave_up" => Loc.Get("ImportLog_" + line.Code),
            "encode_plan" => Loc.Format("ImportLog_encode_plan", RungList(Arg(1)), EncoderName(Arg(0))),
            "encode_hdr" => Loc.WithDetail(Loc.Get("ImportLog_encode_hdr"), Arg(0)),
            "encoded" => Arg(2).Length > 0
                ? Loc.Format("ImportLog_encoded_from", Bytes(Arg(1)), Bytes(Arg(2)))
                : Loc.Format("ImportLog_encoded", Bytes(Arg(1))),
            "encode_failed" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_encode_failed"), EncodeErrorText(Arg(0))), Arg(1)),
            "renditions_staged" => Arg(1).Length > 0
                ? Loc.Format("ImportLog_renditions_staged_size", Bytes(Arg(1)), Num(0))
                : Loc.Format("ImportLog_renditions_staged", Num(0)),
            "renditions_dropped" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_renditions_dropped"), DropText(Arg(0))), Arg(1)),
            "renditions_rejected" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_renditions_rejected"), ReasonText(Arg(0))), Arg(1)),
            "transcode_failed" => Loc.WithDetail(Loc.Get("ImportLog_transcode_failed"), Arg(0)),
            "recheck" => Loc.Format("ImportLog_recheck", StepName(Arg(0))),
            "server_working" => StepLogLine("ImportLog_server_working", Arg(0)),
            // Speech to text here and translation on the server (TA-13); model ids, device names and raw words on their own lines
            "transcribe_off" or "transcribe_sidecar" or "transcribe_unavailable" or "quran_index_wait" or "transcribe_no_audio" or "transcribe_silent" => Loc.Get("ImportLog_" + line.Code),
            "model_download" => Loc.Format("ImportLog_model_download", ModelName(Arg(0))),
            "transcribed" => Loc.WithDetail(
                Loc.Format("ImportLog_transcribed", LanguageName(Arg(0)), Loc.Plural("ImportCount_segments", Count(Arg(1))), Loc.Plural("ImportCount_quran", Count(Arg(2)))),
                Arg(3).Length > 0 ? Arg(3) : null),
            // The caption version it made (AUN-940), when the server said which: its number in the line, its id under it
            "transcript_sent" or "translation_requested" when Arg(2).Length > 0 => Loc.WithDetail(
                Arg(1).Length > 0
                    ? Loc.Format("ImportLog_" + line.Code + "_version", LanguageName(Arg(0)), Num(1))
                    : Loc.Format("ImportLog_" + line.Code, LanguageName(Arg(0))),
                Arg(2)),
            "transcript_sent" or "transcript_exists" or "translation_requested" or "translation_exists" => Loc.Format("ImportLog_" + line.Code, LanguageName(Arg(0))),
            "transcript_refused" => Loc.WithDetail(Loc.Get("ImportLog_transcript_refused"), Arg(0)),
            "transcribe_failed" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_transcribe_failed"), TranscribeErrorText(Arg(0))), Arg(1)),
            "translation_refused" => Loc.Format("ImportLog_translation_refused", LanguageName(Arg(0)), TranslationErrorText(Arg(1))),
            "translate_gave_up" => Loc.Get("ImportLog_translate_gave_up"),
            // A tag is in either language: always on its own line
            "tag_shortened" => Loc.WithDetail(Loc.WithDetail(Loc.Get("ImportLog_tag_shortened"), Arg(0)), Loc.WithDetail(Loc.Get("ImportLog_tag_shortened_to"), Arg(1))),
            "tag_left_out" => Loc.WithDetail(Loc.Format("ImportLog_tag_left_out", Num(1)), Arg(0)),
            "tags_updated" or "tags_kept" => Loc.Get("ImportLog_" + line.Code),
            "tags_not_updated" => Loc.WithDetail(Loc.Get("ImportLog_tags_not_updated"), Arg(0)),
            _ => line.Text,
        };
    }

    /// <summary>"Reference ERR-…"; in Arabic the reference on a line of its own (Uno swaps the halves of a mixed line).</summary>
    internal static string Reference(string reference) => reference.Length == 0 ? ""
        : Loc.IsArabic ? Loc.GetWithDetail("ImportLog_reference", reference) : Loc.Format("ImportLog_reference", reference);

    private static long Count(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static string SidecarSendingCaptionText(string language, string rawBytes)
    {
        var size = SidecarBytes(rawBytes);
        var (name, raw) = ResolveLanguage(language);
        return name is not null
            ? Loc.Format("ImportLog_sidecar_sending_caption", name, size)
            : Loc.WithDetail(Loc.Format("ImportLog_sidecar_sending_caption_raw", size), raw);
    }

    private static string SidecarThumbnailOutcomeText(string outcome)
    {
        var key = "ImportLog_sidecar_thumbnail_" + (outcome == "refused_shape" ? "other_shape" : outcome);
        var text = Loc.Get(key);
        return text == key ? outcome : text;
    }

    private static string SidecarCaptionOutcomeText(string language, string outcome)
    {
        var (name, raw) = ResolveLanguage(language);
        if (name is not null)
        {
            var key = "ImportLog_sidecar_caption_" + outcome;
            var text = Loc.Get(key);
            return text == key ? Loc.WithDetail(name, outcome) : Loc.Format(key, name);
        }
        var rawKey = "ImportLog_sidecar_caption_raw_" + outcome;
        var rawText = Loc.Get(rawKey);
        return rawText == rawKey ? Loc.WithDetail(outcome, raw) : Loc.WithDetail(rawText, raw);
    }

    /// <summary>Why transcription here stopped, in the app's words (TranscribeException and ffmpeg codes).</summary>
    private static string TranscribeErrorText(string code)
    {
        var text = Loc.Get("ImportTranscribeError_" + code);
        return text == "ImportTranscribeError_" + code ? Loc.Get("ImportTranscribeError_transcribe") : text;
    }

    /// <summary>Why the server did not translate (admin-api's per-language error), in the app's words.</summary>
    private static string TranslationErrorText(string code)
    {
        var text = Loc.Get("ImportTranslateError_" + code);
        return text == "ImportTranslateError_" + code ? Loc.Get("ImportTranslateError_other") : text;
    }

    /// <summary>
    /// A line of a social source's sync job log (wiki TOOLS-ADMIN TA-13): the server logs events, not sentences
    /// (shared-types AdminJobLogEntry), so each is worded here; the server's own error text goes on its own line.
    /// </summary>
    internal static string LogText(AlUmmahNow.ToolsCore.Social.SyncJobLogLine line, bool uploadsOn = true)
    {
        var attempt = Loc.Number(line.Attempt ?? 0);
        var delay = Loc.Duration(TimeSpan.FromSeconds(Math.Max(0, line.DelaySeconds ?? 0)));
        var text = line.Event switch
        {
            "queued" => Loc.Get(line.Retried == true ? (uploadsOn ? "SocialLog_queued_retried" : "SocialLog_queued_retriedQuiet") : "SocialLog_queued"),
            "started" => Loc.Format("SocialLog_started", attempt),
            "waiting" => line.DelaySeconds is > 0 ? Loc.Format("SocialLog_waiting", delay) : Loc.Get("SocialLog_waiting_now"),
            "failed_attempt" => Loc.Format("SocialLog_failed_attempt", attempt, delay),
            "failed" => Loc.Get("SocialLog_failed"),
            "succeeded" => Loc.Get("SocialLog_succeeded"),
            "cancelled" when line.By?.Name is { Length: > 0 } name => Loc.GetWithDetail("SocialLog_cancelledBy", name),
            "cancelled" => Loc.Get("SocialLog_cancelled"),
            _ => line.Event,
        };
        return line.Error is { Length: > 0 } error ? Loc.WithDetail(text, SourceRow.ReasonText(error, labelled: false, uploadsOn: uploadsOn)) : text;
    }

    private static string Bytes(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? Loc.Bytes(bytes) : value;

    private static string SidecarBytes(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? Loc.BinaryBytes(bytes) : value;

    /// <summary>The sizes to encode ("360p, 480p, 720p"): "360p, 480p and 720p", in Arabic «٣٦٠، ٤٨٠، ٧٢٠».</summary>
    internal static string RungList(string rungs)
    {
        var names = rungs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(RungText).ToList();
        if (Loc.IsArabic || names.Count < 2) return string.Join(Loc.IsArabic ? "، " : ", ", names);
        return string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }

    /// <summary>The encoder ffmpeg uses, in plain words: "Apple's built-in encoder" rather than h264_videotoolbox.</summary>
    internal static string EncoderName(string encoder)
    {
        var key = encoder switch
        {
            "h264_videotoolbox" => "apple",
            "h264_nvenc" => "nvidia",
            "h264_qsv" => "intel",
            "h264_amf" => "amd",
            "libx264" => "software",
            _ => "other",
        };
        return Loc.Get("ImportEncoder_" + key);
    }

    /// <summary>Why the server encoded a file again (shared-types PREBUILT_REJECTIONS), in the app's words.</summary>
    internal static string ReasonText(string? code)
    {
        var key = code is { } c && c.StartsWith("playlist_", StringComparison.Ordinal) ? "ImportReason_playlist" : "ImportReason_" + (code ?? "error");
        var text = Loc.Get(key);
        return text == key ? Loc.Get("ImportReason_error") : text;
    }

    private static string EncodeErrorText(string code)
    {
        var text = Loc.Get("ImportEncodeError_" + code);
        return text == "ImportEncodeError_" + code ? Loc.Get("ImportEncodeError_ffmpeg_failed") : text;
    }

    private static string DropText(string code) => code is "too_late" or "not_uploading" or "local_files_missing"
        ? Loc.Get("ImportDrop_" + code)
        : Loc.Get("ImportDrop_refused");

    /// <summary>What the server did with the file's encoded files, once its processing ran; empty before.</summary>
    internal static string VerdictText(QueueItem item)
    {
        if (item.Verdict is { } verdict)
        {
            if (verdict.TranscodeFailed) return Loc.Get("ImportVerdict_failed");
            if (verdict.Used) return Loc.Get("ImportVerdict_used");
            return verdict.Rung is { Length: > 0 } rung
                ? Loc.Format("ImportVerdict_rejected_rung", ReasonText(verdict.Reason), RungText(rung))
                : Loc.Format("ImportVerdict_rejected", ReasonText(verdict.Reason));
        }
        var gaveUp = item.Phase == ItemPhase.Done && item.Log.Any(l => l.Code == "check_gave_up");
        return gaveUp ? Loc.Get("ImportVerdict_gave_up") : "";
    }

    /// <summary>
    /// A rung as the language writes it: "720p" in English, «٧٢٠» in Arabic (Latin at the end of an Arabic line is laid
    /// out at the wrong end by Uno, see Loc.RightToLeftLine).
    /// </summary>
    private static string RungText(string rung) =>
        Loc.IsArabic && rung.EndsWith('p') && long.TryParse(rung.AsSpan(0, rung.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var lines)
            ? Loc.Number(lines)
            : rung;

    private static string Part(string part) => part.StartsWith("captions=", StringComparison.Ordinal)
        ? Loc.Format("ImportPart_captions", Loc.Languages(part["captions=".Length..].Split(',').Select(LanguageName)))
        : Loc.Get("ImportPart_" + part);

    public static string ErrorTextFor(QueueRow row) => (row.CopyDetail ?? row.Detail).Replace('\u00A0', ' ');

    internal static string TitleFor(ImportMetadata metadata) =>
        Loc.IsArabic && !string.IsNullOrWhiteSpace(metadata.TitleAr) ? metadata.TitleAr! : metadata.Title;

    internal static string LanguageName(string code) => ResolveLanguage(code).Name ?? code;

    internal static string DubName(string language)
    {
        var localized = LocalizedLanguageOrNull(language) ?? LocalizedLanguageOrNull(language.Split('-')[0]);
        return localized is null ? Loc.Get("ImportStep_Dub") : Loc.Format("Import_DubLanguage", localized);
    }

    internal static string DubChip(StepState step, double progress, bool showsFailure)
    {
        var name = DubName(step.DubLanguage!);
        var state = step.SidecarOutcome is "feature_off" or "dub_matches_original"
            ? Loc.Get("ImportDub_" + step.SidecarOutcome)
            : step.Status == StepStatus.Failed || step.NextAttemptAt is not null && !step.WaitingOnServer
                ? showsFailure ? Loc.Format("ImportDub_Attempts", Loc.Number(step.Attempts))
                    : Loc.Format("ImportDub_Failure", RowErrorReason(step), Loc.Number(step.Attempts))
                : step.Status == StepStatus.Running && progress > 0
                    ? Loc.Format("ImportDub_UploadProgress", Loc.Percent(progress * 100))
                    : Loc.Get(step.WaitingOnServer ? "ImportPhase_ServerWorking" : "ImportDub_" + step.Status);
        return Loc.Format("Import_DubChip", name, state);
    }

    internal static string ExistingCaptionStepName(string language)
    {
        if (!Loc.IsArabic) return Loc.Format("ImportStep_ExistingCaptionLanguage", language);
        var (name, _) = ResolveLanguage(language);
        return name is not null
            ? Loc.Format("ImportStep_ExistingCaptionLanguage", name)
            : Loc.Get("ImportStep_ExistingCaption");
    }

    /// <summary>The row's note for captions the import did not put live: <c>differs</c> (kept) or <c>pending</c> (the creator chooses).</summary>
    internal static string ExistingCaptionNote(string language, string outcome)
    {
        var key = outcome == "pending" ? "ImportRow_ExistingCaptionPending" : "ImportRow_ExistingCaptionDiffers";
        if (!Loc.IsArabic) return Loc.Format(key, language);
        var (name, raw) = ResolveLanguage(language);
        return name is not null
            ? Loc.Format(key, name)
            : Loc.WithDetail(Loc.Get("ImportLog_sidecar_caption_raw_" + outcome), raw);
    }

    internal static string? LocalizedLanguageOrNull(string language) => ResolveLanguage(language).Name;

    /// <summary>Places the caption filename on its own line after the localized error headline.</summary>
    internal static string WithCaptionFile(string detail, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || detail.Contains(fileName, StringComparison.Ordinal)) return detail;
        var breakAt = detail.IndexOf('\n');
        return breakAt < 0
            ? Loc.WithDetail(detail, fileName)
            : detail[..breakAt] + "\n" + fileName + detail[breakAt..];
    }

    /// <summary>
    /// Resolves a caption language tag to a localized name without inline Latin in Arabic.
    /// When an Arabic line would otherwise have to show a raw Latin tag, returns it as <c>RawFallback</c>
    /// so callers place it on its own line (<see cref="Loc.WithDetail"/>).
    /// </summary>
    private static (string? Name, string? RawFallback) ResolveLanguage(string code)
    {
        var trimmed = code.Trim();
        if (trimmed.Length == 0) return (null, null);
        var lower = trimmed.ToLowerInvariant();
        if (lower == "ar") return (Loc.Get("Import_LanguageArabic"), null);
        if (lower == "en") return (Loc.Get("Import_LanguageEnglish"), null);

        if (TryLocalizedCultureName(trimmed) is { } localized)
            return (localized, null);

        if (!lower.Contains('-') && TryKnownLanguageName(lower) is { } known)
            return (known, null);

        return Loc.IsArabic ? (null, trimmed) : (trimmed, null);
    }

    private static string? TryLocalizedCultureName(string tag)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(tag);
            var display = culture.DisplayName;
            if (string.IsNullOrWhiteSpace(display) || string.Equals(display, tag, StringComparison.OrdinalIgnoreCase))
                return null;
            if (culture.LCID == 4096 && (
                display.Contains("Unknown", StringComparison.OrdinalIgnoreCase)
                || display.Contains("غير معروف", StringComparison.Ordinal)
                || (!culture.IsNeutralCulture && string.Equals(culture.Parent.DisplayName, culture.Parent.Name, StringComparison.OrdinalIgnoreCase))))
                return null;
            if (Loc.IsArabic)
            {
                if (HasLatin(display) || !ShownLine.HasArabic(display)) return null;
                return StripArabicDiacritics(display);
            }
            return display;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static string? TryKnownLanguageName(string lowerCode) => (Loc.IsArabic, lowerCode) switch
    {
        (true, "fr") => "الفرنسية",
        (false, "fr") => "French",
        (true, "es") => "الإسبانية",
        (false, "es") => "Spanish",
        (true, "de") => "الألمانية",
        (false, "de") => "German",
        (true, "ur") => "الأوردية",
        (false, "ur") => "Urdu",
        (true, "tr") => "التركية",
        (false, "tr") => "Turkish",
        (true, "id") => "الإندونيسية",
        (false, "id") => "Indonesian",
        (true, "ms") => "الماليزية",
        (false, "ms") => "Malay",
        (true, "bn") => "البنغالية",
        (false, "bn") => "Bengali",
        (true, "fa") => "الفارسية",
        (false, "fa") => "Persian",
        (true, "ru") => "الروسية",
        (false, "ru") => "Russian",
        _ => null,
    };

    private static bool HasLatin(string text) => text.Any(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'));

    private static bool IsArabicDiacritic(char c) => (c is >= '\u064B' and <= '\u065F') || c == '\u0670';

    private static string StripArabicDiacritics(string text)
    {
        if (!text.Any(IsArabicDiacritic)) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
            if (!IsArabicDiacritic(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>"Arabic (detected)" when the scan read the language from the file's text, so the person can check it.</summary>
    internal static string LanguageName(CaptionFile caption) =>
        caption.Detected ? Loc.Format("Import_LanguageDetected", LanguageName(caption.Language)) : LanguageName(caption.Language);

    /// <summary>Follows the queue while the page is shown.</summary>
    public void Attach()
    {
        if (_attached || _disposed) return;
        _attached = true;
        _workspace.Queue.Changed += OnQueueChanged;
        ReadSources();
        SyncQueue();
        StartTitleSuggestions();
    }

    /// <summary>Stops following the queue when the page goes away; the queue itself carries on.</summary>
    public void Detach()
    {
        if (!_attached) return;
        _attached = false;
        StopTitleSuggestions();
        ChannelSearch.Cancel();
        _workspace.Queue.Changed -= OnQueueChanged;
        Logs.Close();
    }

    public void Dispose()
    {
        Detach();
        _disposed = true;
    }
}

/// <summary>An unfinished download the scan left out.</summary>
public sealed record UnfinishedRow(ScannedVideo Video)
{
    public string FileName => Video.FileName;
    public string Size => Loc.Bytes(Video.Size);
    public string AddName => Loc.GetWithDetail("Import_UnfinishedAdd", Video.FileName);
}

/// <summary>A video the scan found, in the review table.</summary>
public sealed partial class ReviewRow : ObservableObject
{
    public IReadOnlyList<string> DubChips => Video.Dubs.Select(dub => BulkImportViewModel.DubName(dub.Language)).ToArray();

    public ReviewRow(ScannedVideo video)
    {
        Video = video;
        _isSelected = CanAdd;
        LanguageChoices = video.UnlabelledCaptionPaths.Select(path => new CaptionChoiceRow(path, ChoiceChanged)).ToList();
        _sidecars = SidecarsText();
        Notes = Loc.KeepLastWords(string.Join("\n", video.Notes.Select(BulkImportViewModel.NoteText).Concat(HeldText(video))));
        CheckChoices();
    }

    /// <summary>
    /// What its info files say is known. Added without it, a video that is meant for later or for few would be public at once, so it
    /// is not added until the file was corrected or taken away.
    /// </summary>
    public bool CanAdd => Video.Unread is null;

    private static IEnumerable<string> HeldText(ScannedVideo video)
    {
        if (video.Unread is null) yield break;
        if (video.Unread == "table_unreadable") yield return Loc.Get("Folders_Reason_table_unreadable");
        yield return Loc.Get("Import_RowHeld");
    }

    /// <summary>Caption files the scan could not place: the person chooses Arabic, English, or leaves each out.</summary>
    public IReadOnlyList<CaptionChoiceRow> LanguageChoices { get; }

    public bool HasLanguageChoices => LanguageChoices.Count > 0;

    /// <summary>The languages chosen, in the files' order.</summary>
    internal IReadOnlyList<(string Path, string? Language)> ChosenLanguages() =>
        LanguageChoices.Select(choice => (choice.Path, choice.Language)).ToList();

    /// <summary>The languages chosen on these rows, by caption file.</summary>
    internal static IReadOnlyDictionary<string, string> ChosenByPath(IEnumerable<ReviewRow> rows)
    {
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, language) in rows.SelectMany(row => row.ChosenLanguages()))
            if (language is not null) chosen.TryAdd(path, language);
        return chosen;
    }

    /// <summary>Chooses again the languages chosen for these files before a rescan.</summary>
    internal void RestoreChoices(IReadOnlyDictionary<string, string> languages)
    {
        foreach (var choice in LanguageChoices)
            if (languages.TryGetValue(choice.Path, out var language)) choice.Language = language;
    }

    private void ChoiceChanged()
    {
        CheckChoices();
        Sidecars = SidecarsText();
    }

    /// <summary>A file whose language the video already has stays out, and says so.</summary>
    private void CheckChoices()
    {
        var chosen = ChosenLanguages();
        foreach (var choice in LanguageChoices)
            choice.Taken = choice.Language is { } language && !CaptionChoices.IsFree(Video, chosen, choice.Path, language)
                ? Loc.KeepLastWords(Loc.Get("Import_CaptionChoiceTaken_" + language))
                : "";
    }

    private string SidecarsText()
    {
        var video = CaptionChoices.Apply(Video, ChosenLanguages());
        var parts = new List<string>();
        if (video.Captions.Count > 0)
        {
            parts.Add(Loc.Format("ImportPart_captions", Loc.Languages(video.Captions.Select(BulkImportViewModel.LanguageName))));
        }
        if (video.ChaptersPath is not null || video.InfoChapters is not null) parts.Add(Loc.Get("ImportPart_chapters"));
        if (video.ThumbnailPath is not null) parts.Add(Loc.Get("ImportPart_thumbnail"));
        if (video.MetadataPath is not null) parts.Add(Loc.Get("ImportPart_metadata"));
        return Loc.KeepLastWords(parts.Count == 0 ? Loc.Get("Import_NoSidecars") : Loc.Groups(parts));
    }

    public ScannedVideo Video { get; }

    [ObservableProperty]
    private bool _isSelected;

    public string FileName => Video.FileName;

    /// <summary>The title in the app's language when the file has one; the other language's under it.</summary>
    public string Title => BulkImportViewModel.TitleFor(Metadata);

    /// <summary>What the video goes up with: the accepted title's, as long as it is used.</summary>
    private ImportMetadata Metadata => VideoShown.Metadata;

    public string OtherTitle => Metadata.Title is var main && main != Title ? main
        : new[] { Metadata.TitleAr, Metadata.TitleEn }.FirstOrDefault(t => t is { Length: > 0 } && t != Title) ?? "";

    public bool HasOtherTitle => OtherTitle.Length > 0;

    public string Size => Loc.Bytes(Video.Size);

    [ObservableProperty]
    private string _sidecars;

    public string Notes { get; }
    public bool HasNotes => Notes.Length > 0;
}

/// <summary>A caption file the scan could not place, and the language the person chose for it (none: left out).</summary>
public sealed partial class CaptionChoiceRow : ObservableObject
{
    private readonly Action _changed;

    public CaptionChoiceRow(string path, Action changed)
    {
        Path = path;
        _changed = changed;
    }

    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);

    private sealed record OptionList(string Culture, IReadOnlyList<string> Items);

    private static OptionList? _options;

    /// <summary>
    /// Leave it out, Arabic, English: the ComboBox's items, in order. One list for every row in the app's language, so a
    /// recycled ComboBox keeps its items and does not clear its selection.
    /// </summary>
    public IReadOnlyList<string> Options => SharedOptions();

    internal static IReadOnlyList<string> SharedOptions()
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
        if (_options is { } options && options.Culture == culture) return options.Items;
        var items = new[] { Loc.Get("Import_CaptionChoiceLeaveOut") }
            .Concat(CaptionChoices.Languages.Select(BulkImportViewModel.LanguageName)).ToList();
        _options = new(culture, items);
        return items;
    }

    public string AccessibleName => Loc.Format("Import_CaptionChoiceName", FileName);

    private int _selectedIndex;

    /// <summary>
    /// The item chosen. A ComboBox writes -1 back when it is recycled or its items change; that is not the person
    /// leaving the file out, so anything outside the items is ignored.
    /// </summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value < 0 || value > CaptionChoices.Languages.Count || value == _selectedIndex) return;
            _selectedIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Language));
            _changed();
        }
    }

    /// <summary>"ar", "en", or null: left out.</summary>
    public string? Language
    {
        get => SelectedIndex > 0 ? CaptionChoices.Languages[SelectedIndex - 1] : null;
        set => SelectedIndex = value is null ? 0 : CaptionChoices.Languages.ToList().IndexOf(value) + 1;
    }

    /// <summary>Why the chosen language can't be used here, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTaken))]
    private string _taken = "";

    public bool HasTaken => Taken.Length > 0;
}

/// <summary>One event in a file's log: its time and its text, a line each (a file name, hash or reference has its own).</summary>
public sealed record LogEntry(string Time, string Utc, IReadOnlyList<string> Lines, bool IsProblem)
{
    public string Text => string.Join("\n", Lines);

    public IReadOnlyList<ShownLine> Shown => ShownLine.Of(Text);

    public LogTimestamp? Timestamp { get; init; }

    internal static LogEntry From(LogLine line, bool showDate)
    {
        var (date, clock, minute, period, zone, offset) = Loc.LogTimeParts(line.At, showDate);
        return new(Loc.LogTime(line.At, showDate), Loc.UtcText(line.At), BulkImportViewModel.LogText(line).Split('\n'), line.Level != LogLevel.Info)
        {
            Timestamp = new(date, clock, minute, period, zone, offset),
        };
    }
}

public sealed record LogTimestamp(string Date, string Clock, string Minute, string Period, string Zone, string Offset);

/// <summary>
/// A selectable group of lines with the same direction and alignment, or a single path. A path reads left to right with its first marks in place
/// (<see cref="PathText"/>), the system's words (no Arabic in them) left to right, and the app's words with the page. No bidi
/// isolate marks: Uno's Skia text draws them as boxes.
/// </summary>
public sealed record ShownLine(string Text)
{
    public static IReadOnlyList<ShownLine> Of(string text)
    {
        var groups = new List<ShownLine>();
        var lines = Split(text);
        for (var start = 0; start < lines.Count;)
        {
            var first = new ShownLine(lines[start]);
            var end = start + 1;
            if (first.IsText)
            {
                while (end < lines.Count)
                {
                    var next = new ShownLine(lines[end]);
                    if (next.IsPath || next.Direction != first.Direction || next.Align != first.Align) break;
                    end++;
                }
            }
            groups.Add(end == start + 1 ? first : new ShownLine(string.Join("\n", lines.Skip(start).Take(end - start))));
            start = end;
        }
        return groups;
    }

    /// <summary>
    /// The lines of a text, at "\r\n", "\r" (a multi-line TextBox) or "\n". A break at the end adds no line, so no line
    /// ends at a break; blank lines inside are kept.
    /// </summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
        return lines.Length == 0 ? [] : lines.Split('\n');
    }

    /// <summary>A line with no Arabic letter in it (Latin words, an address, a number).</summary>
    public static bool HasArabic(string text) => text.Any(c => c is >= '\u0600' and <= '\u06FF');

    public bool IsPath => Text.StartsWith(@"\\", StringComparison.Ordinal) || Text.StartsWith('/')
        || (Text.Length > 2 && char.IsAsciiLetter(Text[0]) && Text[1] == ':' && Text[2] is '\\' or '/');

    public bool IsText => !IsPath;
    public string? Path => IsPath ? Text : null;

    /// <summary>Latin words on an Arabic page: left to right, from the page's start edge.</summary>
    private bool OwnDirection => Loc.IsArabic && !HasArabic(Text);

    public FlowDirection Direction => Loc.IsArabic && !OwnDirection ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    public HorizontalAlignment Align => OwnDirection ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;

    /// <summary>A Latin line that wraps keeps the right edge of the Arabic lines around it.</summary>
    public TextAlignment TextAlign => OwnDirection ? TextAlignment.Right : TextAlignment.Left;
}

/// <summary>A file in the queue, as the queue's table shows it.</summary>
public sealed partial class QueueRow : ObservableObject
{
    public QueueRow(string id, string fileName, string title)
    {
        Id = id;
        FileName = fileName;
        Title = title;
    }

    public string Id { get; }
    public string FileName { get; }
    public string Title { get; }
    public string TitleShown => Loc.RightToLeftLine(Title);
    internal Action<string, bool>? SelectionChanged { get; init; }
    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke(Id, value);

    /// <summary>False in demo frames: the ring is drawn whole and still, never caught mid-arc where it reads as a letter.</summary>
    public bool SpinnerMoves => BulkImportViewModel.SpinnersMove;

    [ObservableProperty] private IReadOnlyList<string> _dubChips = [];
    [ObservableProperty] private string _channel = "";
    [ObservableProperty] private string _status = "";
    /// <summary>The retry time in UTC, as the status's tooltip (null when the status names no time)</summary>
    [ObservableProperty] private string? _statusTip;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _hasDetail;
    /// <summary>The detail's lines, each with its own direction</summary>
    [ObservableProperty] private IReadOnlyList<ShownLine> _detailLines = [];

    [ObservableProperty] private bool _errorCopied;
    internal string? CopyDetail { get; private set; }

    partial void OnDetailChanged(string value)
    {
        DetailLines = ShownLine.Of(value);
        ErrorCopied = false;
    }

    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _showNote;
    /// <summary>A transcript made here is with the server (TA-13), under the encoding note.</summary>
    [ObservableProperty] private string _transcriptNote = "";
    [ObservableProperty] private bool _showTranscriptNote;
    [ObservableProperty] private bool _showProblemNote;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private bool _isNoVideo;
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _isRetrying;
    [ObservableProperty] private bool _isServerWorking;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canRecheck;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canResendThumbnail;
    [ObservableProperty] private bool _canLeaveToServer;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveLast))]
    private bool _removeFirst;

    public bool RemoveLast => !RemoveFirst;
    [ObservableProperty] private bool _showLog;
    [ObservableProperty] private bool _logCopied;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendLog))]
    private bool _sendingLog;
    public bool CanSendLog => !SendingLog;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagnosticStatus))]
    private string _diagnosticStatus = "";
    public bool HasDiagnosticStatus => !string.IsNullOrEmpty(DiagnosticStatus);

    /// <summary>The log under the row while it is open: one entry per event, each line of it on its own.</summary>
    public ObservableCollection<LogEntry> LogEntries { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEarlierAttempts), nameof(EarlierAttemptsLabel), nameof(EarlierAttemptsCount))]
    private int _earlierAttempts;

    public bool HasEarlierAttempts => EarlierAttempts > 0;
    public string EarlierAttemptsTitle => Loc.Get("Import_LogEarlierAttempts");
    public string EarlierAttemptsCount => $"({Loc.Number(EarlierAttempts)})";
    public string EarlierAttemptsLabel => $"{EarlierAttemptsTitle} {EarlierAttemptsCount}";

    private IReadOnlyList<LogLine> _shownLog = [];
    private bool _logHasDates;

    internal void SetLog(IReadOnlyList<LogLine> history, int archivedAttempts = 0)
    {
        var (start, earlier) = LogAttempts.Current(history);
        EarlierAttempts = archivedAttempts + earlier;
        var lines = start == 0 ? history : history.Skip(start).ToArray();
        var showDate = Loc.LogSpansDays(lines);
        if (showDate != _logHasDates || !_shownLog.SequenceEqual(lines.Take(_shownLog.Count))) LogEntries.Clear();
        for (var i = LogEntries.Count; i < lines.Count; i++)
        {
            LogEntries.Add(LogEntry.From(lines[i], showDate));
        }
        _shownLog = lines;
        _logHasDates = showDate;
    }

    private (StepState? Step, int Attempt, LogLine? Event) _shownFailure;

    private static LogLine? CurrentFailure(IReadOnlyList<LogLine> history, StepState step)
    {
        var (start, _) = LogAttempts.Current(history);
        var expected = step.Status == StepStatus.Failed ? "failed" : "attempt_failed";
        var stepKey = step.DubLanguage is { } dub ? $"{step.Kind}:{dub}"
            : step.CaptionLanguage is { Length: > 0 } caption ? $"{step.Kind}:{caption}" : step.Kind.ToString();
        for (var i = history.Count - 1; i >= start; i--)
        {
            var line = history[i];
            if (line.Code is not ("failed" or "attempt_failed")) continue;
            return line.Code == expected && line.Args is { Length: >= 5 } args &&
                (args[0] == stepKey || args[0] == step.Kind.ToString()) && args[1] == step.Attempts.ToString(CultureInfo.InvariantCulture) &&
                args[2] == step.LastErrorCode && args[4] == step.LastError ? line : null;
        }
        return null;
    }

    /// <summary>What a file's running step is doing, and how far it is where that is known.</summary>
    internal static string RunningStatus(QueueItem item, ImportStepKind kind) => (item.Wait, kind) switch
    {
        (StepWait.Share, _) => Loc.Get("ImportPhase_WaitingShare"),
        (StepWait.Cloud, _) => Loc.Get("ImportPhase_WaitingCloud"),
        (StepWait.Space, _) => Loc.Get("ImportPhase_WaitingSpace"),
        _ when item.Copying => Loc.Format("ImportPhase_Copying", Loc.Percent(item.Progress * 100)),
        (_, ImportStepKind.Upload) => Loc.Format("ImportPhase_Uploading", Loc.Percent(item.Progress * 100)),
        (_, ImportStepKind.Encode) => Loc.Format("ImportPhase_Encoding", Loc.Percent(item.Progress * 100)),
        (_, ImportStepKind.Transcribe) => Loc.Format("ImportPhase_Transcribing", Loc.Percent(item.Progress * 100)),
        _ => Loc.Get("ImportPhase_Running_" + kind),
    };

    internal void Update(QueueItem item, string? channel, IReadOnlyList<LogLine>? recentLog = null)
    {
        Channel = channel ?? "";
        ShowTags(item);
        var step = item.CurrentStep;
        var phase = item.Phase;
        var kind = step?.Kind;
        var retryAt = step?.NextAttemptAt;
        // Left to the server while it was being encoded here: that stops, and the upload is next
        if (phase == ItemPhase.Running && kind == ImportStepKind.Encode && item.ServerEncodes) (phase, kind) = (ItemPhase.Waiting, ImportStepKind.Upload);
        IsDone = phase == ItemPhase.Done;
        IsFailed = phase == ItemPhase.Failed;
        IsNoVideo = phase == ItemPhase.NoVideo;
        IsWaiting = phase is ItemPhase.Waiting or ItemPhase.Held;
        IsRetrying = phase == ItemPhase.RetryWaiting;
        IsServerWorking = phase == ItemPhase.ServerWorking;
        IsPaused = phase == ItemPhase.Paused;
        ShowProgress = phase == ItemPhase.Running;
        Progress = Math.Round(item.Progress * 100, 1);
        CanPause = item.CanPause;
        CanResume = item.CanResume;
        CanRecheck = item.CanRecheck;
        CanRetry = item.CanRetry;
        CanLeaveToServer = item.CanLeaveToServer;
        // There is nothing to try with until another file is in its place: removing it is what can be done
        RemoveFirst = item.NeedsOtherFile;
        DubChips = item.Steps.Where(state => state.DubLanguage is not null).Select(state => BulkImportViewModel.DubChip(state, item.Progress, state == step && (IsFailed || IsRetrying))).ToArray();
        var stepName = step?.DubLanguage is { } dub ? BulkImportViewModel.DubName(dub)
            : step?.CaptionLanguage is { } language
            ? BulkImportViewModel.ExistingCaptionStepName(language)
            : kind is { } current ? BulkImportViewModel.StepName(current.ToString()) : "";
        Status = phase switch
        {
            ItemPhase.NoVideo => Loc.Get("ImportPhase_NoVideo"),
            ItemPhase.Done => item.AlreadyImported ? ExistingStatus(item) : Loc.Get("ImportPhase_Done"),
            ItemPhase.Running when kind is { } running => RunningStatus(item, running),
            ItemPhase.ServerWorking when kind == ImportStepKind.Transcribe => Loc.Get("ImportPhase_WaitingQuranIndex"),
            ItemPhase.ServerWorking when kind == ImportStepKind.Translate => Loc.Get("ImportPhase_WaitingDraft"),
            ItemPhase.ServerWorking => Loc.Get("ImportPhase_ServerWorking"),
            ItemPhase.RetryWaiting when retryAt is { } at => Loc.Format("ImportPhase_RetryAt", Loc.TimeWithZone(at.LocalDateTime)),
            ItemPhase.Paused => Loc.Get("ImportPhase_Paused"),
            ItemPhase.Held => Loc.Get(item.HeldByFolder ? "ImportPhase_HeldFolder" : "ImportPhase_Held"),
            ItemPhase.Failed => Loc.Format("ImportPhase_Failed", stepName),
            _ => Loc.Format("ImportPhase_Waiting", stepName),
        };
        StatusTip = phase == ItemPhase.RetryWaiting && retryAt is { } due ? Loc.UtcText(due) : null;
        var detail = "";
        string? diagnostics = null;
        (StepState? Step, int Attempt, LogLine? Event) failure = default;
        if (!IsNoVideo && item.NeedsOtherFile && item.CanRetry)
        {
            detail = Loc.Get("Import_FileChangedNow");
        }
        else if (phase is ItemPhase.Failed or ItemPhase.RetryWaiting && step is not null)
        {
            var entry = CurrentFailure(recentLog ?? item.Log, step);
            failure = (step, step.Attempts, entry);
            detail = BulkImportViewModel.RowErrorReason(step);
            diagnostics = Loc.WithDetail(detail, step.LastError == detail ? null : step.LastError);
            if (step.ReadError is { } read)
                diagnostics = Loc.WithDetail(diagnostics, BulkImportViewModel.ReadText(read.System,
                    read.Number?.ToString(CultureInfo.InvariantCulture) ?? "", read.Text == step.LastError ? "" : read.Text,
                    read.Offset?.ToString(CultureInfo.InvariantCulture) ?? ""));
            if (step is { Kind: ImportStepKind.ExistingCaption, CaptionLanguage: { } captionLanguage }
                && item.Video?.Captions?.FirstOrDefault(c => c.Language == captionLanguage) is { } captionFile)
                diagnostics = BulkImportViewModel.WithCaptionFile(diagnostics, Path.GetFileName(captionFile.Path));
            if (entry is { Code: "failed", Args: [_, _, _, { Length: > 0 } reference, ..] } &&
                !diagnostics.Contains(reference, StringComparison.Ordinal))
                diagnostics = Loc.WithDetail(diagnostics, BulkImportViewModel.Reference(reference));
        }
        if (item.RetrySourceUnrecorded && (IsNoVideo || item.IsFailedRetryCandidate))
        {
            var reason = Loc.Get("Import_RetrySourceUnrecorded");
            detail = reason;
            if (diagnostics is not null) diagnostics = Loc.WithDetail(diagnostics, reason);
        }
        if (failure != _shownFailure || diagnostics != CopyDetail) ErrorCopied = false;
        CopyDetail = diagnostics;
        _shownFailure = failure;
        Detail = detail.Length > 0 ? Loc.KeepLastWords(detail) : "";
        HasDetail = Detail.Length > 0;
        if (IsNoVideo)
        {
            var noteKey = item.CanRetry ? "Import_FileChangedNow"
                : item.ServerItemId is null ? "ImportRow_NoVideo" : "ImportLog_no_video_found";
            Note = Loc.KeepLastWords(Loc.Get(noteKey));
            ShowNote = true;
            ShowProblemNote = false;
            TranscriptNote = "";
            ShowTranscriptNote = false;
            return;
        }
        CanResendThumbnail = item.CanResendThumbnail;
        var otherShape = item.ThumbnailLeftOut ? Loc.Get("ImportLog_sidecar_thumbnail_other_shape") : "";
        if (item.AlreadyImported)
        {
            var notes = item.Steps.Where(s => s.CaptionLanguage is not null && s.SidecarOutcome is "differs" or "pending")
                .Select(s => BulkImportViewModel.ExistingCaptionNote(s.CaptionLanguage!, s.SidecarOutcome!));
            if (item.Steps.Exists(s => s is { Kind: ImportStepKind.ExistingDate, SidecarOutcome: "kept" })) notes = notes.Prepend(Loc.Get("ImportLog_sidecar_date_kept"));
            if (otherShape.Length > 0) notes = notes.Prepend(otherShape);
            Note = string.Join("\n", notes.Select(Loc.KeepLastWords));
            ShowProblemNote = otherShape.Length > 0;
            ShowNote = Note.Length > 0 && !ShowProblemNote;
            TranscriptNote = "";
            ShowTranscriptNote = false;
            return;
        }

        // The server's verdict once it has one; before that, a file the server encodes says so
        var verdict = BulkImportViewModel.VerdictText(item);
        var encoding = verdict.Length > 0 ? Loc.KeepLastWords(verdict) : item.ServerEncodes && phase != ItemPhase.Done ? Loc.Get("ImportRow_ServerEncodes") : "";
        // and a transcript made here says it is with the server, on a line of its own (TA-13)
        var transcript = item.Transcript is { Sent: true } t ? Loc.Format("ImportRow_TranscriptSent", BulkImportViewModel.LanguageName(t.Language)) : "";
        Note = otherShape.Length == 0 ? encoding : encoding.Length == 0 ? Loc.KeepLastWords(otherShape) : encoding + "\n" + Loc.KeepLastWords(otherShape);
        TranscriptNote = transcript;
        ShowTranscriptNote = transcript.Length > 0;
        // Encoded again, stopped or not processed: worth a second look, in the accent colour
        var problem = otherShape.Length > 0 || (verdict.Length > 0 && item.Verdict is not { Used: true });
        ShowProblemNote = Note.Length > 0 && problem;
        ShowNote = Note.Length > 0 && !problem;
    }

    private static string ExistingStatus(QueueItem item)
    {
        var added = item.Steps.Where(s => s.SidecarOutcome == "added").ToArray();
        var parts = new List<string>();
        if (added.Any(s => s.Kind == ImportStepKind.ExistingThumbnail)) parts.Add(Loc.Get("ImportPart_thumbnail"));
        if (added.Any(s => s.Kind == ImportStepKind.ExistingDate)) parts.Add(Loc.Get("ImportPart_original_date"));
        var rawLanguages = added.Select(s => s.CaptionLanguage).OfType<string>().ToArray();
        var divider = Loc.IsArabic ? "، " : ", ";
        if (rawLanguages.Length > 0)
        {
            if (!Loc.IsArabic)
            {
                parts.Add(Loc.Format("ImportStep_ExistingCaptionLanguage", string.Join(divider, rawLanguages)));
            }
            else
            {
                var localized = rawLanguages.Select(BulkImportViewModel.LocalizedLanguageOrNull).ToArray();
                parts.Add(localized.All(l => l is not null)
                    ? Loc.Format("ImportStep_ExistingCaptionLanguage", string.Join(divider, localized))
                    : Loc.Get("ImportStep_ExistingCaption"));
            }
        }
        var sentDubs = item.Steps.Count(step => step.Kind == ImportStepKind.Dub && step.Status == StepStatus.Done);
        if (sentDubs > 0) parts.Add(Loc.Plural("Import_DubCount", sentDubs));
        return parts.Count == 0
            ? Loc.Get("ImportPhase_AlreadyImported")
            : Loc.Format("ImportPhase_AlreadyAdded", string.Join(divider, parts));
    }
}
