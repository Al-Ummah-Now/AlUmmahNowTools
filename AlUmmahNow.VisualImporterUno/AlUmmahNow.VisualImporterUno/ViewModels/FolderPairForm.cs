using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>What the dialog that adds or changes a pair holds: the import page's own choices, with its defaults.</summary>
public sealed partial class FolderPairForm : ObservableObject
{
    private readonly ImportWorkspace _workspace;
    private readonly FolderPair? _pair;

    internal FolderPairForm(ImportWorkspace workspace, FolderPair? pair, WatchedBefore? before = null)
    {
        _workspace = workspace;
        _pair = pair;
        ChannelSearch = new ChannelSearch((query, ct) => _workspace.Api.ListChannelsAsync(query, 1, ct), c => c.LocalizedName, Loc.Get("Import_ChannelNone"),
            TimeSpan.FromMilliseconds(300), ex => ChannelError = ex is null ? "" : BulkImportViewModel.ErrorText(ex));
        CanTranscribe = Transcribes(workspace);
        if (pair is null)
        {
            _folder = before?.Folder ?? "";
            _subfolders = before?.Subfolders ?? true;
            _askTitles = true;
            _transcribe = CanTranscribe;
            _translate = true;
        }
        else
        {
            (_channel, _folder, _subfolders, _askTitles) = (pair.Channel, pair.Folder, pair.Subfolders, pair.AskTitles);
            (_transcribe, _translate) = (pair.Choices.Transcribe && CanTranscribe, pair.Choices.Translate);
            _spokenLanguageIndex = pair.Choices.SpokenLanguage switch { "ar" => 1, "en" => 2, _ => 0 };
        }
        CheckFolder();
    }

    private static bool Transcribes(ImportWorkspace workspace)
    {
        try
        {
            return workspace.Transcriber.Available && workspace.Transcriber.Models.Count > 0;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] No speech model catalog");
            return false;
        }
    }

    public bool IsNew => _pair is null;
    public bool IsEdit => _pair is not null;
    public ChannelSearch ChannelSearch { get; }
    public bool CanTranscribe { get; }
    public bool CannotTranscribe => !CanTranscribe;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChannel), nameof(ChannelSummary), nameof(CanSave), nameof(OtherChannel))]
    private ImportChannel? _channel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _folder = "";

    [ObservableProperty] private bool _subfolders = true;
    /// <summary>A video waits while its title is only a number or a video's ID.</summary>
    [ObservableProperty] private bool _askTitles = true;
    [ObservableProperty] private bool _transcribe;
    [ObservableProperty] private bool _translate;
    [ObservableProperty] private int _spokenLanguageIndex;
    [ObservableProperty] private string _channelError = "";

    /// <summary>Why this folder cannot be used, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _folderError = "";

    [ObservableProperty] private string _saveError = "";

    public bool HasChannel => Channel is not null;
    public string ChannelSummary => Channel is not { } c ? "" : string.Join("\n", new[] { c.Handle is { Length: > 0 } h ? "@" + h : null, c.OwnerEmail }.Where(t => !string.IsNullOrEmpty(t)));

    /// <summary>The pair's channel is changed: its first check starts again.</summary>
    public bool OtherChannel => _pair is not null && Channel is not null && Channel.Id != _pair.ChannelId;

    /// <summary>The folder was looked at since it last changed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _folderChecked;

    public bool CanSave => Channel is not null && Clean(Folder).Length > 0 && FolderChecked && FolderError.Length == 0;

    partial void OnFolderChanged(string value) => CheckFolder();

    private static string Clean(string folder) => folder.Trim().Trim('"').Trim();

    private int _asked;

    /// <summary>The last look at the folder. Never on the window's thread: a share that sleeps answers late.</summary>
    internal Task Checking { get; private set; } = Task.CompletedTask;

    private void CheckFolder()
    {
        (FolderChecked, FolderError) = (false, "");
        Checking = CheckAsync(++_asked, Clean(Folder));
    }

    private async Task CheckAsync(int asked, string folder)
    {
        var why = "";
        try
        {
            why = await Task.Run(() => WhyNot(folder)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] A folder could not be looked at");
            why = Loc.Get("Import_FolderMissing");
        }
        // Another folder was typed meanwhile
        if (asked != _asked) return;
        FolderError = why;
        FolderChecked = true;
    }

    private string WhyNot(string folder)
    {
        if (folder.Length == 0) return "";
        if (!Path.IsPathFullyQualified(folder)) return Loc.Get("Import_FolderMissing");
        // A folder that is away for now can stay the folder of the pair that has it, and the demo's is on no disk
        if (!_workspace.IsDemo && folder != _pair?.Folder && !Directory.Exists(folder)) return Loc.Get("Import_FolderMissing");
        var found = _workspace.IsDemo ? DemoFolders.Overlapping(folder, _pair?.Id) : _workspace.Folders?.Overlapping(folder, _pair?.Id);
        return found switch
        {
            null => "",
            { How: FolderOverlap.Same } same => Loc.WithDetail(Loc.Get("Folders_OverlapSame"), same.Pair.Channel?.LocalizedName),
            { } other => Loc.WithDetail(Loc.Get(other.How == FolderOverlap.Inside ? "Folders_OverlapInside" : "Folders_OverlapAround"), other.Pair.Folder),
        };
    }

    internal FolderChoices Choices => new(Transcribe && CanTranscribe, Transcribe && CanTranscribe ? SpokenLanguageIndex switch { 1 => "ar", 2 => "en", _ => null } : null, Translate);

    /// <returns>It is saved; else <see cref="SaveError"/> or <see cref="FolderError"/> says why not</returns>
    public async Task<bool> SaveAsync()
    {
        SaveError = "";
        // Looked at again: another folder may have been added, or this one taken away, since it was typed
        CheckFolder();
        await Checking.ConfigureAwait(true);
        if (!CanSave || _workspace.Folders is not { } folders || Channel is not { } channel) return false;
        try
        {
            var (folder, subfolders, choices, ask) = (Clean(Folder), Subfolders, Choices, AskTitles);
            if (_pair is null) await Task.Run(() => folders.Add(channel, folder, subfolders, choices, askTitles: ask)).ConfigureAwait(true);
            else await Task.Run(() => folders.EditAsync(_pair.Id, channel, folder, subfolders, choices, askTitles: ask)).ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[Folders] A pair could not be saved");
            SaveError = Loc.Get("Folders_SaveFailed");
            return false;
        }
    }
}
