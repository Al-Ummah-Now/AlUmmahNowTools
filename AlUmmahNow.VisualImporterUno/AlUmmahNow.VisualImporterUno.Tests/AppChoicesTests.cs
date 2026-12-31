using System.Globalization;
using System.Text.Json;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Tenancy;
using AlUmmahNow.ToolsCore.Transcription;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>Encoding, the speech model and how much runs at once: chosen in Settings, said on the pages that use them.</summary>
[Collection("CultureSensitive")]
public sealed class AppChoicesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
    private readonly List<IDisposable> _open = [];
    private string? _problem;

    public AppChoicesTests() => CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _culture;
        foreach (var open in _open) open.Dispose();
        _folder.Delete(recursive: true);
    }

    /// <summary>Nothing is asked of a server, nor of the computer's own token store.</summary>
    private sealed class SignedOut : IAuthBackend
    {
        public string BeginLogin(string redirectUri) => throw new NotSupportedException();
        public Task<ToolsAccount> CompleteLoginAsync(string redirect) => throw new NotSupportedException();
        public ToolsAccount? Active() => null;
        public Task<string?> AccessTokenAsync() => Task.FromResult<string?>(null);
        public Task SignOutAsync(string userId) => Task.CompletedTask;
        public void Dispose() { }
    }

    private string Preferences => Path.Combine(_folder.FullName, "preferences.json");

    /// <summary>The app as it starts: the preferences and the queue from their files.</summary>
    private (ShellState Shell, ImportWorkspace Workspace) Start()
    {
        var shell = new ShellState(Preferences, null, ToolsBrands.Offered, _ => new SignedOut());
        var workspace = new ImportWorkspace(shell, new ImportQueue(Path.Combine(_folder.FullName, "queue.json"), []));
        _open.Add(workspace);
        return (shell, workspace);
    }

    [Fact]
    public void What_was_chosen_on_the_import_page_before_the_update_is_what_settings_shows()
    {
        File.WriteAllText(Preferences, """{"Language":"en","EncodeHere":false,"SpeechModel":"small-q5_1","HardwareEncoding":true}""");
        var (shell, workspace) = Start();
        workspace.Queue.SetParallel(ImportStepKind.Encode, 3);
        workspace.Queue.SetParallel(ImportStepKind.Upload, 5);
        var choices = new AppChoices(shell, workspace, () => Task.FromResult(_problem));
        Assert.False(choices.EncodeHere);
        Assert.True(choices.HardwareEncoding);
        Assert.Equal((2, 4), (choices.EncodeParallel, choices.UploadParallel));
        if (choices.CanTranscribe) Assert.Equal("small-q5_1", choices.ModelId);
        // Looking at them changes nothing
        Assert.Equal("small-q5_1", shell.BrandPreferences.SpeechModel);
    }

    [Fact]
    public void A_look_at_the_settings_does_not_choose_the_default_model_for_good()
    {
        File.WriteAllText(Preferences, """{"Language":"en"}""");
        var (shell, workspace) = Start();
        var choices = new AppChoices(shell, workspace, () => Task.FromResult(_problem));
        Assert.Null(shell.BrandPreferences.SpeechModel);
        if (choices.CanTranscribe) Assert.Equal(CoreTranscriber.DefaultModel, choices.ModelId);
    }

    [Fact]
    public async Task A_change_in_settings_is_saved_at_once_and_is_what_the_next_import_uses()
    {
        File.WriteAllText(Preferences, """{"Language":"en"}""");
        var (shell, workspace) = Start();
        var choices = new AppChoices(shell, workspace, () => Task.FromResult(_problem));
        await choices.Checking;
        choices.EncodeHereShown = false;
        choices.EncodeParallel = 1;
        choices.HashParallel = 6;
        choices.AttachParallel = 3;
        Assert.False(JsonDocument.Parse(File.ReadAllText(Preferences)).RootElement.GetProperty("EncodeHere").GetBoolean());
        Assert.Equal((2, 7, 4), (workspace.Queue.Settings.ParallelFor(ImportStepKind.Encode), workspace.Queue.Settings.ParallelFor(ImportStepKind.Hash), workspace.Queue.Settings.ParallelFor(ImportStepKind.Attach)));

        // What the import page opens with
        var next = new AppChoices(shell, workspace, () => Task.FromResult(_problem));
        Assert.False(next.EncodeHereShown);
        Assert.Equal(Loc.Get("Choice_EncodingServer"), next.EncodingLine);
    }

    [Theory]
    [InlineData("en", "Encoding: on this computer, 2 at a time", "Uploads at the same time: 3")]
    [InlineData("ar", "الترميز: على هذا الجهاز، ٢ في آن واحد", "الرفع في الوقت نفسه: ٣")]
    public async Task The_other_pages_say_what_is_chosen(string language, string encoding, string uploads)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var (shell, workspace) = Start();
        var choices = new AppChoices(shell, workspace, () => Task.FromResult(_problem));
        await choices.Checking;
        var changed = new List<string?>();
        choices.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        choices.EncodeParallel = 1;
        Assert.Equal((encoding, uploads), (choices.EncodingLine, choices.UploadsLine));
        Assert.Contains(nameof(choices.EncodingLine), changed);
        _problem = "ffmpeg_missing";
        choices.HardwareEncoding = true;
        await choices.Checking;
        Assert.Equal((false, Loc.Get("Choice_EncodingCannot")), (choices.EncodeHereShown, choices.EncodingLine));
        Assert.True(choices.EncodeHere, "the choice is kept for when this computer can encode again");
    }
}
