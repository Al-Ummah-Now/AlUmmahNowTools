using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Transcription;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// The choices about encoding, speech to text and how much runs at once. They hold for every import and every channel folder, so
/// they are made in one place, the Settings page, and applied at once; the other pages say what is chosen (<see cref="EncodingLine"/>,
/// <see cref="SpeechLine"/>, <see cref="UploadsLine"/>) and link there. Each is kept once: in the brand's preferences, or in the
/// queue's settings.
/// </summary>
public sealed partial class AppChoices : ObservableObject
{
    private readonly ShellState _shell;
    private readonly ImportWorkspace _workspace;
    private readonly IReadOnlyList<SpeechModel> _models;
    private readonly bool _transcribes;
    private readonly Func<Task<string?>> _encodeProblem;

    /// <param name="encodeProblem">Tests: what this computer lacks to encode</param>
    internal AppChoices(ShellState shell, ImportWorkspace workspace, Func<Task<string?>>? encodeProblem = null)
    {
        (_shell, _workspace) = (shell, workspace);
        _encodeProblem = encodeProblem ?? (() => workspace.EncodeProblemAsync());
        (_encodeHere, _hardwareEncoding) = (shell.BrandPreferences.EncodeHere, shell.BrandPreferences.HardwareEncoding);
        // Frames of the other choice (TOOLS_DEMO_ENCODE=off); the demo saves nothing
        if (workspace.IsDemo && Environment.GetEnvironmentVariable("TOOLS_DEMO_ENCODE") == "off") _encodeHere = false;
        var running = workspace.Queue.Settings;
        _hashParallel = running.ParallelFor(ImportStepKind.Hash) - 1;
        _encodeParallel = running.ParallelFor(ImportStepKind.Encode) - 1;
        _uploadParallel = running.ParallelFor(ImportStepKind.Upload) - 1;
        _attachParallel = running.ParallelFor(ImportStepKind.Attach) - 1;
        (_transcribes, _models) = ModelsOf(workspace.Transcriber);
        ModelChoices = _models.Select(m => Loc.Format("Import_TranscribeModelItem", ModelName(m.Id), Loc.Bytes(m.SizeBytes))).ToList();
        var saved = shell.BrandPreferences.SpeechModel ?? CoreTranscriber.DefaultModel;
        _modelIndex = _models.Count == 0 ? -1 : Math.Max(_models.ToList().FindIndex(m => m.Id == saved), 0);
        Checking = CheckEncodingAsync();
    }

    // ---------------------------------------------------------------- Encoding (TA-12)

    /// <summary>"Encode on this computer", as it was chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncodeHereShown), nameof(EncodeBody), nameof(EncodingLine))]
    private bool _encodeHere;

    /// <summary>How many files in the queue the last change of the switch changed, or empty.</summary>
    [ObservableProperty]
    private string _encodeChanged = "";

    /// <summary>Why this computer cannot encode (no ffmpeg, no H.264 encoder), or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEncodeNote), nameof(CanChooseEncode), nameof(EncodeHereShown), nameof(EncodeBody), nameof(EncodingLine))]
    private string _encodeNote = "";

    public bool HasEncodeNote => EncodeNote.Length > 0;

    /// <summary>The switch can be changed only when this computer can encode.</summary>
    public bool CanChooseEncode => !HasEncodeNote;

    /// <summary>The switch: off when it was turned off, and always when this computer cannot encode, so it never contradicts the note under it.</summary>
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

    /// <summary>The graphics hardware, for what is encoded on this computer: read at each file.</summary>
    [ObservableProperty]
    private bool _hardwareEncoding;

    partial void OnHardwareEncodingChanged(bool value)
    {
        if (!_workspace.IsDemo) _shell.SetHardwareEncoding(value);
        // A tool with only the hardware's encoder can encode now, or no longer
        Checking = CheckEncodingAsync();
    }

    /// <summary>The last look at what this computer can encode with.</summary>
    internal Task Checking { get; private set; }

    private async Task CheckEncodingAsync()
    {
        var problem = await _encodeProblem().ConfigureAwait(true);
        EncodeNote = problem is null ? "" : Loc.Get("Import_EncodeNote_" + (problem == "ffmpeg_missing" ? "ffmpeg_missing" : "no_encoder"));
    }

    // ---------------------------------------------------------------- Speech to text (TA-13)

    /// <summary>The models in plain words ("Most accurate, 1.6 GB"), most accurate first.</summary>
    public IReadOnlyList<string> ModelChoices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelStatus), nameof(SpeechLine))]
    private int _modelIndex;

    partial void OnModelIndexChanged(int value)
    {
        if (ModelId is { } id && !_workspace.IsDemo) _shell.SetSpeechModel(id);
    }

    /// <summary>The model that is used, or null when this build cannot transcribe.</summary>
    public string? ModelId => ModelIndex >= 0 && ModelIndex < _models.Count ? _models[ModelIndex].Id : null;

    public bool CanTranscribe => _transcribes && _models.Count > 0;
    public bool CannotTranscribe => !CanTranscribe;

    /// <summary>Where whisper runs: the graphics card (its name on its own line) or the processor.</summary>
    public string DeviceText => !CanTranscribe ? "" : _workspace.Transcriber.Device switch
    {
        { Gpu: true } d => Loc.WithDetail(Loc.Get("Import_TranscribeDeviceGpu"), d.Name + " (" + d.Backend + ")"),
        { } => Loc.Get("Import_TranscribeDeviceCpu"),
        null => "",
    };

    /// <summary>The chosen model: already here, or downloaded once the first time it is used.</summary>
    public string ModelStatus => ModelId is not { } id ? ""
        : Loc.Get(_workspace.Transcriber.InstalledPath(id) is not null ? "Import_TranscribeModelHere" : "Import_TranscribeModelDownload");

    private static (bool Available, IReadOnlyList<SpeechModel> Models) ModelsOf(ITranscriber transcriber)
    {
        try
        {
            return (transcriber.Available, transcriber.Models);
        }
        catch (Exception ex)
        {
            // An aun-core without the catalog: the pages say this computer cannot transcribe
            Serilog.Log.Warning(ex, "[Settings] No speech model catalog");
            return (false, []);
        }
    }

    /// <summary>A model in plain words: no whisper ids in Arabic lines (Uno reverses mixed runs).</summary>
    internal static string ModelName(string id)
    {
        var text = Loc.Get("ImportModel_" + id);
        return text == "ImportModel_" + id ? id : text;
    }

    // ---------------------------------------------------------------- How much runs at once

    /// <summary>The choices for how many run at once, written per language.</summary>
    public IReadOnlyList<string> ParallelChoices { get; } = UpTo(8);
    public IReadOnlyList<string> EncodeChoices { get; } = UpTo(QueueSettings.MaxEncodes);
    public IReadOnlyList<string> UploadChoices { get; } = UpTo(QueueSettings.MaxUploads);

    private static IReadOnlyList<string> UpTo(int most) => Enumerable.Range(1, most).Select(n => Loc.Number(n)).ToList();

    // Picker positions: the count less one
    [ObservableProperty]
    private int _hashParallel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncodingLine))]
    private int _encodeParallel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UploadsLine))]
    private int _uploadParallel;

    [ObservableProperty]
    private int _attachParallel;

    partial void OnHashParallelChanged(int value) => SetParallel(ImportStepKind.Hash, value);
    partial void OnEncodeParallelChanged(int value) => SetParallel(ImportStepKind.Encode, value);
    partial void OnUploadParallelChanged(int value) => SetParallel(ImportStepKind.Upload, value);
    partial void OnAttachParallelChanged(int value) => SetParallel(ImportStepKind.Attach, value);

    private void SetParallel(ImportStepKind kind, int index)
    {
        if (index >= 0) _workspace.Queue.SetParallel(kind, index + 1);
    }

    // ---------------------------------------------------------------- What is chosen, in one line for the pages that use it

    public string EncodingLine => HasEncodeNote ? Loc.Get("Choice_EncodingCannot")
        : EncodeHere ? Loc.Get("Choice_EncodingHere").Replace("{0}", Loc.Number(EncodeParallel + 1)) : Loc.Get("Choice_EncodingServer");

    public string SpeechLine => CanTranscribe && ModelId is { } id ? Loc.Format("Choice_Speech", ModelName(id)) : Loc.Get("Choice_SpeechCannot");

    public string UploadsLine => Loc.Get("Choice_Uploads").Replace("{0}", Loc.Number(UploadParallel + 1));
}
