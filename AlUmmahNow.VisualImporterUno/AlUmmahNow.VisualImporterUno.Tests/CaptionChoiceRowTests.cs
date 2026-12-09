using System.Globalization;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The review row's caption languages: detected ones say so, unknown ones are chosen per file.</summary>
[Collection("CultureSensitive")]
public sealed class CaptionChoiceRowTests
{
    private const string Folder = "/media/lessons";
    private static readonly string Unknown = Path.Combine(Folder, "talk.srt");

    private static readonly string OtherUnknown = Path.Combine(Folder, "talk.sbv");

    private static ScannedVideo Video(params CaptionFile[] captions) =>
        new(Path.Combine(Folder, "talk.mp4"), 12, 0, "video/mp4", captions, null, null, null, new ImportMetadata { FallbackTitle = "talk" },
            [new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "talk.srt")])
        {
            UnlabelledCaptionPaths = [Unknown],
        };

    private static ScannedVideo TwoUnknown() =>
        new(Path.Combine(Folder, "talk.mp4"), 12, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "talk" },
            [new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "talk.srt"), new ScanNote(ScanNoteCode.CaptionLanguageUnknown, "talk.sbv")])
        {
            UnlabelledCaptionPaths = [Unknown, OtherUnknown],
        };

    private static void WithCulture(string name, Action test)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(name);
            test();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    private static string Plain(string text) => text.Replace('\u00A0', ' ');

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
        Assert.Equal(Loc.Get("Import_CaptionChoiceTaken_ar"), Plain(choice.Taken));
        // The last words are held together, so the line never ends on one word
        Assert.Contains('\u00A0', choice.Taken);
        Assert.Equal(new[] { named }, row.ForQueue("channel").Video.Captions);

        choice.SelectedIndex = 2;

        Assert.False(choice.HasTaken);
        Assert.Equal(new[] { "ar", "en" }, row.ForQueue("channel").Video.Captions.Select(c => c.Language));
    }

    [Fact]
    public void Two_unknown_files_cannot_both_take_one_language()
    {
        var row = new ReviewRow(TwoUnknown());
        var (srt, sbv) = (row.LanguageChoices[0], row.LanguageChoices[1]);

        srt.Language = "en";
        sbv.Language = "en";

        Assert.False(srt.HasTaken);
        Assert.True(sbv.HasTaken);
        Assert.Equal(new[] { ("en", Unknown) }, row.ForQueue("channel").Video.Captions.Select(c => (c.Language, c.Path)));

        srt.Language = "ar";

        Assert.False(sbv.HasTaken);
        Assert.Equal(new[] { ("ar", Unknown), ("en", OtherUnknown) }, row.ForQueue("channel").Video.Captions.Select(c => (c.Language, c.Path)));
    }

    /// <summary>A ComboBox that is recycled, or whose items change, writes -1 back: the choice stays.</summary>
    [Fact]
    public void A_cleared_combo_box_does_not_clear_the_choice()
    {
        var row = new ReviewRow(Video());
        var choice = Assert.Single(row.LanguageChoices);
        choice.SelectedIndex = 2;
        var changes = 0;
        choice.PropertyChanged += (_, _) => changes++;

        choice.SelectedIndex = -1;
        choice.SelectedIndex = choice.Options.Count;

        Assert.Equal(("en", 2, 0), (choice.Language, choice.SelectedIndex, changes));
        Assert.Equal("en", Assert.Single(row.ForQueue("channel").Video.Captions).Language);

        // Leaving it out is a choice
        choice.SelectedIndex = 0;
        Assert.Null(choice.Language);
        Assert.Empty(row.ForQueue("channel").Video.Captions);
    }

    /// <summary>Every row's ComboBox has the same items, so a recycled one keeps them.</summary>
    [Fact]
    public void Rows_share_one_list_of_options_per_language()
    {
        var first = Assert.Single(new ReviewRow(Video()).LanguageChoices);
        var second = Assert.Single(new ReviewRow(Video()).LanguageChoices);
        Assert.Same(first.Options, second.Options);

        WithCulture("ar", () =>
        {
            var arabic = Assert.Single(new ReviewRow(Video()).LanguageChoices).Options;
            Assert.Equal(new[] { "لا يُرفع", "العربية", "الإنجليزية" }, arabic);
            Assert.Same(arabic, Assert.Single(new ReviewRow(Video()).LanguageChoices).Options);
        });
    }

    [Fact]
    public void Choices_survive_a_rescan()
    {
        var before = new ReviewRow(TwoUnknown());
        before.LanguageChoices[1].Language = "ar";

        // The rescan finds the same files, still without a language
        var after = new ReviewRow(TwoUnknown());
        after.RestoreChoices(ReviewRow.ChosenByPath([before]));

        Assert.Equal(new string?[] { null, "ar" }, after.LanguageChoices.Select(c => c.Language));
        Assert.Equal(new[] { ("ar", OtherUnknown) }, after.ForQueue("channel").Video.Captions.Select(c => (c.Language, c.Path)));
        Assert.Contains(Loc.Get("Import_LanguageArabic"), Plain(after.Sidecars));
    }

    [Fact]
    public void The_combo_box_is_named_for_its_file()
    {
        WithCulture("en", () => Assert.Equal("Language of talk.srt", Assert.Single(new ReviewRow(Video()).LanguageChoices).AccessibleName));
        WithCulture("ar", () => Assert.Equal("لغة talk.srt", Assert.Single(new ReviewRow(Video()).LanguageChoices).AccessibleName));
    }

    [Fact]
    public void The_arabic_strings()
    {
        WithCulture("ar", () =>
        {
            var row = new ReviewRow(Video(new CaptionFile("ar", Path.Combine(Folder, "talk.ar.srt")) { Detected = true }));
            Assert.Contains("العربية (مكتشفة)", Plain(row.Sidecars));
            var choice = Assert.Single(row.LanguageChoices);
            choice.Language = "ar";
            Assert.Equal("لهذا المرئي ترجمة عربية بالفعل، فيبقى هذا الملف خارج الاستيراد.", Plain(choice.Taken));
            choice.Language = "en";
            Assert.False(choice.HasTaken);
        });
    }
}
