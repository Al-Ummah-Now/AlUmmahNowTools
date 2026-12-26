using System.Text;
using System.Text.Json;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Titles and descriptions given without a language, and yt-dlp's <c>name.description</c>.</summary>
public class SidecarLanguageTests
{
    private const string ArabicTitle = "شرح كتاب الزكاة";
    private const string ArabicDescription = "كلمة قصيرة عن أحكام الزكاة";

    private static ScannedVideo Scan(string dir) => Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

    private static string Lesson(params (string Name, string Text)[] files)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        foreach (var (name, text) in files) Temp.Write(dir, name, text);
        return dir;
    }

    private static string Info(string? title = null, string? description = null, string? language = null) =>
        JsonSerializer.Serialize(new { title, description, language });

    [Theory]
    [InlineData(ArabicTitle, null, "ar")]
    [InlineData(ArabicTitle, "en", "ar")]
    [InlineData("The book of Zakah", "ar", "en")]
    [InlineData("شرح كتاب الزكاة part 1", null, "ar")]
    [InlineData("Tafsir of Surah Al-Baqarah سورة", "ar", "en")]
    // A tie, or no letters: the metadata's language
    [InlineData("2026 / 12", "ar", "ar")]
    [InlineData("2026 / 12", "ar-EG", "ar")]
    [InlineData("2026 / 12", "en", "en")]
    [InlineData("2026 / 12", null, "en")]
    [InlineData("درس part", null, "en")]
    [InlineData("كتاب book", "ar", "ar")]
    // Links and addresses are not the text
    [InlineData("درس https://www.example.com/a/very/long/link www.example.com info@example.com", null, "ar")]
    // Other languages stay where they were, whatever the metadata says
    [InlineData("Leçon sur la prière", "fr", "en")]
    [InlineData("Толкование Корана", "ar", "en")]
    [InlineData("نماز کی فضیلت اور اہمیت", "ur", "en")]
    [InlineData("آموزش نماز برای کودکان", "fa", "en")]
    public void The_letters_decide_and_the_language_only_a_tie(string text, string? language, string expected) =>
        Assert.Equal(expected, CaptionLanguageDetector.FieldLanguage(text, language));

    [Fact]
    public void The_title_and_the_description_of_yt_dlp_are_placed_each_on_its_own()
    {
        var arabicTitle = Scan(Lesson(("lesson.info.json", Info(ArabicTitle, "About Zakah and who pays it", "en")))).Metadata;
        Assert.Equal((null, ArabicTitle), (arabicTitle.TitleEn, arabicTitle.TitleAr));
        Assert.Equal(("About Zakah and who pays it", null), (arabicTitle.DescriptionEn, arabicTitle.DescriptionAr));
        Assert.Equal(ArabicTitle, arabicTitle.Title);

        var arabicDescription = Scan(Lesson(("lesson.info.json", Info("The book of Zakah", ArabicDescription, "ar")))).Metadata;
        Assert.Equal(("The book of Zakah", null), (arabicDescription.TitleEn, arabicDescription.TitleAr));
        Assert.Equal((null, ArabicDescription), (arabicDescription.DescriptionEn, arabicDescription.DescriptionAr));
        Assert.Equal(ArabicDescription, arabicDescription.Description);
    }

    [Fact]
    public void A_plain_key_or_column_is_placed_by_its_letters_and_a_named_one_stays_as_written()
    {
        var json = MetadataJson.Parse($$"""{"title":"{{ArabicTitle}}","description":"{{ArabicDescription}}"}""");
        Assert.Equal((null, ArabicTitle, null, ArabicDescription), (json.TitleEn, json.TitleAr, json.DescriptionEn, json.DescriptionAr));

        var csv = MetadataCsv.Parse($"file,title,description\na.mp4,{ArabicTitle},{ArabicDescription}\n").For("a.mp4")!;
        Assert.Equal((null, ArabicTitle, null, ArabicDescription), (csv.TitleEn, csv.TitleAr, csv.DescriptionEn, csv.DescriptionAr));

        foreach (var named in new[]
        {
            MetadataJson.Parse($$"""{"titleEn":"{{ArabicTitle}}","titleAr":"Zakah"}"""),
            MetadataJson.Parse($$"""{"title_en":"{{ArabicTitle}}","title_ar":"Zakah"}"""),
            MetadataJson.Parse($$"""{"title":{"en":"{{ArabicTitle}}","ar":"Zakah"} }"""),
            MetadataCsv.Parse($"file,title_en,title_ar\na,{ArabicTitle},Zakah\n").For("a")!,
        }) Assert.Equal((ArabicTitle, "Zakah"), (named.TitleEn, named.TitleAr));
    }

    [Fact]
    public void A_plain_title_joins_a_named_one_of_the_other_language_and_never_replaces_one()
    {
        var pair = MetadataJson.Parse($$"""{"title":"{{ArabicTitle}}","titleEn":"The book of Zakah"}""");
        Assert.Equal(("The book of Zakah", ArabicTitle), (pair.TitleEn, pair.TitleAr));
        Assert.Equal("The book of Zakah", pair.Title);

        var both = MetadataCsv.Parse($"file,title,title_ar\na,{ArabicTitle},الزكاة\n").For("a")!;
        Assert.Equal((null, "الزكاة"), (both.TitleEn, both.TitleAr));
    }

    [Fact]
    public void The_shown_title_and_description_are_the_strongest_files_and_the_weaker_ones_stay_in_their_language()
    {
        var weaker = Scan(Lesson(
            ("metadata.csv", "file,title,description\nlesson,Zakah,From the sheet\n"),
            ("lesson.info.json", Info(ArabicTitle, ArabicDescription)))).Metadata;
        Assert.Equal(("Zakah", ArabicTitle), (weaker.TitleEn, weaker.TitleAr));
        Assert.Equal((ArabicTitle, ArabicDescription), (weaker.Title, weaker.Description));

        // The video's own English title is stronger again
        var own = Scan(Lesson(
            ("metadata.csv", "file,title\nlesson,Zakah\n"),
            ("lesson.info.json", Info(ArabicTitle)),
            ("lesson.json", """{"title":"The book of Zakah"}"""))).Metadata;
        Assert.Equal(("The book of Zakah", ArabicTitle, "The book of Zakah"), (own.TitleEn, own.TitleAr, own.Title));

        // A file without a title changes nothing
        var tagsOnly = weaker.Merge(new ImportMetadata { Tags = ["fiqh"] });
        Assert.Equal((ArabicTitle, ArabicDescription), (tagsOnly.Title, tagsOnly.Description));
    }

    [Fact]
    public void A_pair_in_one_file_stays_a_pair()
    {
        var pair = Scan(Lesson(
            ("lesson.info.json", Info("شيء آخر")),
            ("lesson.json", $$"""{"title":{"en":"The book of Zakah","ar":"{{ArabicTitle}}"} }"""))).Metadata;
        Assert.Equal(("The book of Zakah", ArabicTitle, "The book of Zakah"), (pair.TitleEn, pair.TitleAr, pair.Title));
    }

    [Theory]
    [InlineData("video 12", ArabicTitle, null, ArabicTitle)]
    [InlineData("Untitled", ArabicTitle, null, ArabicTitle)]
    [InlineData("The book of Zakah", "بدون عنوان", "The book of Zakah", null)]
    public void A_placeholder_gives_way_to_a_real_title_in_the_other_language(string sheet, string info, string? en, string? ar)
    {
        var found = Scan(Lesson(("metadata.csv", $"file,title\nlesson,{sheet}\n"), ("lesson.info.json", Info(info))));
        Assert.Equal((en, ar), (found.Metadata.TitleEn, found.Metadata.TitleAr));
        Assert.False(found.HasPlaceholderTitle);
    }

    [Fact]
    public void An_arabic_placeholder_still_gets_a_suggestion()
    {
        var found = Scan(Lesson(("metadata.csv", "file,title\nlesson,video 12\n"), ("lesson.info.json", Info("بدون عنوان"))));
        Assert.True(found.HasPlaceholderTitle);
        Assert.Equal("بدون عنوان", found.Metadata.Title);

        var accepted = CaptionTitles.Apply(found, new TitleSuggestion(ArabicTitle, "The book of Zakah")).Metadata;
        Assert.Equal(("The book of Zakah", ArabicTitle, "The book of Zakah"), (accepted.TitleEn, accepted.TitleAr, accepted.Title));
    }

    [Theory]
    [InlineData(ArabicDescription, null, ArabicDescription)]
    [InlineData("About Zakah\r\nand who pays it\n", "About Zakah\nand who pays it", null)]
    public void The_description_file_is_read_when_no_other_file_has_one(string text, string? en, string? ar)
    {
        var dir = Lesson(("lesson.info.json", Info(ArabicTitle)), ("lesson.description", text));
        var found = Scan(dir);
        Assert.Empty(found.Notes);
        Assert.Equal((en, ar), (found.Metadata.DescriptionEn, found.Metadata.DescriptionAr));
        Assert.Equal(Path.Combine(dir, "lesson.info.json"), found.MetadataPath);

        var alone = Lesson(("lesson.DESCRIPTION", text));
        Assert.Equal(Path.Combine(alone, "lesson.DESCRIPTION"), Scan(alone).MetadataPath);
    }

    [Theory]
    [InlineData("metadata.csv", "file,description\nlesson,From the sheet\n")]
    [InlineData("lesson.info.json", """{"description":"From the sheet"}""")]
    [InlineData("lesson.json", """{"description_en":"From the sheet"}""")]
    public void The_description_file_is_not_even_opened_when_another_file_has_one(string name, string text)
    {
        var dir = Lesson((name, text));
        // It would be a note if it were read
        File.WriteAllBytes(Path.Combine(dir, "lesson.description"), [0xFF, 0xFE, 0xFF]);
        var found = Scan(dir);
        Assert.Empty(found.Notes);
        Assert.Equal("From the sheet", found.Metadata.Description);
        Assert.Null(found.Metadata.DescriptionAr);
    }

    [Fact]
    public void A_description_file_that_cannot_be_used_is_a_note()
    {
        foreach (var bytes in new[]
        {
            [0xFF, 0xFE, 0x41, 0x00],
            Encoding.Unicode.GetBytes("About Zakah"),
            Encoding.UTF8.GetBytes(new string('a', YtDlpDescription.MaxCharacters + 1)),
            new byte[YtDlpDescription.MaxBytes * 3],
        })
        {
            var dir = Lesson(("lesson.json", """{"title":"The book of Zakah"}"""));
            File.WriteAllBytes(Path.Combine(dir, "lesson.description"), bytes);
            var found = Scan(dir);
            var note = Assert.Single(found.Notes);
            Assert.Equal(ScanNoteCode.MetadataUnreadable, note.Code);
            Assert.StartsWith("lesson.description: ", note.Detail);
            Assert.Null(found.Metadata.Description);
            Assert.Equal("The book of Zakah", found.Metadata.Title);
        }
    }

    [Fact]
    public void The_longest_description_the_site_takes_is_read_whole_and_an_empty_file_is_nothing()
    {
        // Four bytes each, with a byte order mark: the largest file there can be
        var longest = string.Concat(Enumerable.Repeat("😀", YtDlpDescription.MaxCharacters));
        var dir = Lesson();
        File.WriteAllBytes(Path.Combine(dir, "lesson.description"), [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(longest)]);
        Assert.Equal(longest, Scan(dir).Metadata.DescriptionEn);

        var empty = Scan(Lesson(("lesson.description", " \n")));
        Assert.Empty(empty.Notes);
        Assert.Null(empty.Metadata.Description);
    }

    [Fact]
    public void A_file_queued_by_an_earlier_version_keeps_its_title_as_it_was()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var queued = JsonSerializer.Deserialize<ImportMetadata>($$"""{"titleEn":"{{ArabicTitle}}","titleAr":null,"tags":[],"fallbackTitle":"lesson"}""", json)!;
        Assert.Equal((ArabicTitle, null, ArabicTitle), (queued.TitleEn, queued.TitleAr, queued.Title));

        var scanned = new ImportMetadata { TitleEn = "Zakah" }.Merge(new ImportMetadata { TitleAr = ArabicTitle });
        Assert.Equal(ArabicTitle, JsonSerializer.Deserialize<ImportMetadata>(JsonSerializer.Serialize(scanned, json), json)!.Title);
    }
}
