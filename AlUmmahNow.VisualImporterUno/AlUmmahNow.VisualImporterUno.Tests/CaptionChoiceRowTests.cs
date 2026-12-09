using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The review row's caption languages: detected ones say so, unknown ones are chosen per file.</summary>
public sealed class CaptionChoiceRowTests
{
    private const string Folder = "/media/lessons";
    private static readonly string Unknown = Path.Combine(Folder, "talk.srt");

    private static ScannedVideo Video(params CaptionFile[] captions) =>
        new(Path.Combine(Folder, "talk.mp4"), 12, 0, "video/mp4", captions, null, null, null, new ImportMetadata { FallbackTitle = "talk" },
            [new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "talk.srt")])
        {
            UnlabelledCaptionPaths = [Unknown],
        };

    [Fact]
    public void A_detected_language_says_so()
    {
        var row = new ReviewRow(Video(new CaptionFile("en", Path.Combine(Folder, "talk.vtt")) { Detected = true }));

        // The last words of the line are held together with no-break spaces (Loc.KeepLastWords)
        Assert.Contains(Loc.Format("Import_LanguageDetected", Loc.Get("Import_LanguageEnglish")), row.Sidecars.Replace('\u00A0', ' '));
    }

    [Fact]
    public void An_unknown_file_is_left_out_until_a_language_is_chosen()
    {
        var row = new ReviewRow(Video());
        var choice = Assert.Single(row.LanguageChoices);
        Assert.True(row.HasLanguageChoices);
        Assert.Equal("talk.srt", choice.FileName);
        Assert.Equal(3, choice.Options.Count);
        Assert.Null(choice.Language);
        Assert.Empty(row.ForQueue("channel").Video.Captions);

        choice.SelectedIndex = 1;

        var queued = row.ForQueue("channel").Video;
        var caption = Assert.Single(queued.Captions);
        Assert.Equal(("ar", Unknown, false), (caption.Language, caption.Path, caption.Detected));
        Assert.Empty(queued.Notes);
        Assert.Empty(queued.UnlabelledCaptionPaths);
        Assert.Contains(Loc.Get("Import_LanguageArabic"), row.Sidecars.Replace('\u00A0', ' '));
        Assert.False(choice.HasTaken);
    }

    [Fact]
    public void A_language_the_video_already_has_is_not_taken_twice()
    {
        var named = new CaptionFile("ar", Path.Combine(Folder, "talk.ar.srt"));
        var row = new ReviewRow(Video(named));
        var choice = Assert.Single(row.LanguageChoices);

        choice.SelectedIndex = 1;

        Assert.True(choice.HasTaken);
        Assert.Equal(Loc.Get("Import_CaptionChoiceTaken_ar"), choice.Taken);
        Assert.Equal(new[] { named }, row.ForQueue("channel").Video.Captions);

        choice.SelectedIndex = 2;

        Assert.False(choice.HasTaken);
        Assert.Equal(new[] { "ar", "en" }, row.ForQueue("channel").Video.Captions.Select(c => c.Language));
    }
}
