using System.Text;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Caption files named without a language: their text tells Arabic and English apart, and nothing else.</summary>
public class CaptionLanguageTests
{
    internal const string ArabicSrt =
        "1\n00:00:01,000 --> 00:00:04,000\nبسم الله الرحمن الرحيم، الحمد لله رب العالمين\n\n" +
        "2\n00:00:04,500 --> 00:00:09,000\nنتكلم اليوم عن أحكام الصيام، وهو ركن من أركان الإسلام\n\n" +
        "3\n00:00:09,500 --> 00:00:14,000\n<i>قال النبي صلى الله عليه وسلم</i>: من صام رمضان إيمانًا واحتسابًا غُفر له ما تقدم من ذنبه\n";

    internal const string EnglishVtt =
        "WEBVTT\nKind: captions\nLanguage: en\n\n" +
        "NOTE exported from the editor\n\n" +
        "intro\n00:00:01.000 --> 00:00:04.000 align:start position:0%\nIn the name of Allah, the Most Merciful.\n\n" +
        "00:00:04.500 --> 00:00:09.000\n<v Speaker>Today we are going to talk about the rulings of fasting,</v>\n\n" +
        "00:00:09.500 --> 00:00:14.000\nand why it is one of the pillars that you have to know.\n";

    private const string Urdu =
        "1\n00:00:01,000 --> 00:00:05,000\nالسلام علیکم، آج ہم روزے کے احکام کے بارے میں بات کریں گے۔\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nروزہ اسلام کا ایک اہم رکن ہے اور نبی ﷺ نے فرمایا۔\n";

    private const string Persian =
        "1\n00:00:01,000 --> 00:00:05,000\nسلام، امروز درباره احکام روزه صحبت می‌کنیم.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nروزه یکی از ارکان مهم اسلام است و پیامبر چنین گفت.\n";

    /// <summary>Persian without پ چ ژ گ: its yeh and kaf (ی ک) still tell it from Arabic.</summary>
    private const string PersianPlain =
        "1\n00:00:01,000 --> 00:00:05,000\nسلام، امروز درباره احکام روزه صحبت می‌کنیم و این مهم است.\n";

    private const string French =
        "1\n00:00:01,000 --> 00:00:05,000\nAujourd'hui nous allons parler des règles du jeûne.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nLe jeûne est un pilier important de l'islam, et le Prophète a dit qu'il est une protection.\n";

    private const string Malay =
        "1\n00:00:01,000 --> 00:00:05,000\nHari ini kita akan membincangkan hukum puasa.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nPuasa adalah salah satu rukun Islam yang penting dan Nabi telah bersabda.\n";

    private const string Turkish =
        "1\n00:00:01,000 --> 00:00:05,000\nBugün oruç hükümlerini konuşacağız.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nOruç İslam'ın önemli şartlarından biridir ve Peygamber şöyle buyurdu.\n";

    private const string German =
        "1\n00:00:01,000 --> 00:00:05,000\nHeute sprechen wir über die Regeln des Fastens.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nDas Fasten ist eine wichtige Säule des Islam, und der Prophet hat gesagt, dass es ein Schutz ist.\n";

    private const string Spanish =
        "1\n00:00:01,000 --> 00:00:05,000\nHoy vamos a hablar de las reglas del ayuno.\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nEl ayuno es un pilar importante del islam, y el Profeta dijo que es una protección.\n";

    private const string ArabicWithEnglishWords =
        "1\n00:00:01,000 --> 00:00:05,000\nتابعونا على YouTube وعلى قناة Al Ummah Now\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nنتكلم اليوم عن أحكام الصيام في شهر رمضان المبارك، وعن زكاة الفطر وصلاة العيد\n\n" +
        "3\n00:00:09,500 --> 00:00:14,000\nوقد قال أهل العلم إن الصيام عبادة عظيمة، فلنحرص عليها\n";

    private const string Mixed =
        "1\n00:00:01,000 --> 00:00:05,000\nنتكلم اليوم عن أحكام الصيام\n\n" +
        "2\n00:00:05,500 --> 00:00:09,000\nToday we talk about the rulings of fasting\n";

    [Theory]
    [InlineData(ArabicSrt, "ar")]
    [InlineData(EnglishVtt, "en")]
    [InlineData(ArabicWithEnglishWords, "ar")]
    [InlineData(Urdu, null)]
    [InlineData(Persian, null)]
    [InlineData(PersianPlain, null)]
    [InlineData(French, null)]
    [InlineData(Malay, null)]
    [InlineData(Turkish, null)]
    [InlineData(German, null)]
    [InlineData(Spanish, null)]
    [InlineData(Mixed, null)]
    // Too little to tell
    [InlineData("1\n00:00:00,000 --> 00:00:01,000\nHello there\n", null)]
    [InlineData("1\n00:00:00,000 --> 00:00:01,000\nمرحبًا بكم\n", null)]
    [InlineData("WEBVTT\n", null)]
    [InlineData("", null)]
    // SubViewer timings
    [InlineData("0:00:01.000,0:00:04.000\nThis is the first of the lessons that we have.\n\n0:00:04.500,0:00:08.000\nAnd it is about the fast.\n", "en")]
    public void Tells_arabic_and_english_and_nothing_else(string text, string? expected)
    {
        Assert.Equal(expected, CaptionLanguageDetector.DetectText(text));
    }

    [Fact]
    public void Timings_cue_numbers_names_and_tags_are_not_read()
    {
        var spoken = CaptionLanguageDetector.SpokenText(EnglishVtt);
        Assert.DoesNotContain("WEBVTT", spoken);
        Assert.DoesNotContain("Kind", spoken);
        Assert.DoesNotContain("exported", spoken);
        Assert.DoesNotContain("intro", spoken);
        Assert.DoesNotContain("-->", spoken);
        Assert.DoesNotContain("Speaker", spoken);
        Assert.Contains("Today we are going to talk", spoken);
        Assert.DoesNotContain("00:00", CaptionLanguageDetector.SpokenText(ArabicSrt));
    }

    /// <summary>Lines of English timing and numbers alone are not enough letters, however many there are.</summary>
    [Fact]
    public void Numbers_alone_are_not_a_language()
    {
        var text = string.Concat(Enumerable.Range(1, 200).Select(i => $"{i}\n00:00:{i % 60:00},000 --> 00:00:{i % 60:00},500\n{i}\n\n"));
        Assert.Null(CaptionLanguageDetector.DetectText(text));
    }

    public static TheoryData<string, byte[], string> Encodings() => new()
    {
        { "utf-8 with its mark", Bytes(new UTF8Encoding(true), ArabicSrt), "ar" },
        { "utf-8 without", Bytes(new UTF8Encoding(false), EnglishVtt), "en" },
        { "utf-16 little-endian with its mark", Bytes(new UnicodeEncoding(false, true), EnglishVtt), "en" },
        { "utf-16 big-endian with its mark", Bytes(new UnicodeEncoding(true, true), ArabicSrt), "ar" },
        { "utf-16 little-endian without", Bytes(new UnicodeEncoding(false, false), ArabicSrt), "ar" },
        { "utf-16 little-endian without, English", Bytes(new UnicodeEncoding(false, false), EnglishVtt), "en" },
    };

    private static byte[] Bytes(Encoding encoding, string text) => encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();

    [Theory]
    [MemberData(nameof(Encodings))]
    public void Reads_utf8_and_utf16_files(string encoding, byte[] bytes, string expected)
    {
        var path = Path.Combine(Temp.Folder(), "talk.srt");
        File.WriteAllBytes(path, bytes);
        Assert.True(expected == CaptionLanguageDetector.Detect(path), encoding);
    }

    [Fact]
    public void Reads_only_the_start_of_a_long_file()
    {
        var path = Path.Combine(Temp.Folder(), "talk.srt");
        var english = new StringBuilder();
        while (Encoding.UTF8.GetByteCount(english.ToString()) < CaptionLanguageDetector.MaxBytes + 1024) english.Append(EnglishVtt[7..]);
        // A great deal more Arabic after the first 64 KB: never read
        var arabic = string.Concat(Enumerable.Repeat(ArabicSrt, 2000));
        File.WriteAllText(path, english + "\n\n" + arabic, new UTF8Encoding(false));
        Assert.Equal("en", CaptionLanguageDetector.Detect(path));
    }

    [Fact]
    public void A_cut_letter_at_the_64_kb_edge_does_no_harm()
    {
        // Two-byte Arabic letters with no spaces after one ASCII byte: the read ends after the first byte of a letter.
        var text = "x" + string.Concat(Enumerable.Repeat("\u0628\u0633\u0645\u0627\u0644\u0644\u0647", 6000));
        var bytes = new UTF8Encoding(false).GetBytes(text);
        Assert.Equal(0x80, bytes[CaptionLanguageDetector.MaxBytes] & 0xC0);
        var path = Path.Combine(Temp.Folder(), "talk.srt");
        File.WriteAllBytes(path, bytes);
        Assert.Equal("ar", CaptionLanguageDetector.Detect(path));
    }

    /// <summary>Arabic written in Latin letters is neither Arabic nor English.</summary>
    [Theory]
    [InlineData("Bismillah ar-Rahman ar-Raheem. Alhamdu lillahi rabbil alameen, wa salatu wa salamu ala rasulillah.")]
    [InlineData("salam 3alaykom ya jama3a, el naharda han7ki 3an a7kam el siyam w ezay nesoom sa7 fi ramadan")]
    public void Arabic_in_latin_letters_is_not_known(string line)
    {
        Assert.Null(CaptionLanguageDetector.DetectText($"1\n00:00:01,000 --> 00:00:05,000\n{line}\n"));
    }

    public static TheoryData<string, byte[]> Unreadable() => new()
    {
        { "empty", [] },
        { "utf-8 mark alone", [0xEF, 0xBB, 0xBF] },
        { "utf-16 mark alone", [0xFF, 0xFE] },
        { "binary", RandomBytes() },
    };

    private static byte[] RandomBytes()
    {
        var bytes = new byte[4096];
        new Random(7).NextBytes(bytes);
        return bytes;
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void Files_with_no_text_are_not_known(string kind, byte[] bytes)
    {
        var path = Path.Combine(Temp.Folder(), "talk.srt");
        File.WriteAllBytes(path, bytes);
        Assert.True(CaptionLanguageDetector.Detect(path) is null, kind);
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("en")]
    public void Reads_utf16_big_endian_without_its_mark(string language)
    {
        var path = Path.Combine(Temp.Folder(), "talk.srt");
        File.WriteAllBytes(path, new UnicodeEncoding(true, false).GetBytes(language == "ar" ? ArabicSrt : EnglishVtt));
        Assert.Equal(language, CaptionLanguageDetector.Detect(path));
    }

    private const string Blocks =
        "WEBVTT\n\n" +
        "STYLE\n::cue { color: lime }\n\n" +
        "REGION\nid:fred width:40%\n\n" +
        "NOTE a comment\nspanning two lines\n\n" +
        "00:00:01.000 --> 00:00:04.000\n{\\an8}In the name of Allah, the Most Merciful.\n\n" +
        "00:00:04.000 --> 00:00:08.000\nNOTE that this is what they said about it.\n\n" +
        "00:00:08.000 --> 00:00:12.000\nSTYLE is not what we are here for.\n";

    [Fact]
    public void Style_region_and_note_blocks_are_not_read_but_lines_starting_with_those_words_are()
    {
        var spoken = CaptionLanguageDetector.SpokenText(Blocks);
        Assert.DoesNotContain("lime", spoken);
        Assert.DoesNotContain("fred", spoken);
        Assert.DoesNotContain("comment", spoken);
        Assert.DoesNotContain("spanning", spoken);
        Assert.DoesNotContain("an8", spoken);
        Assert.Contains("In the name of Allah", spoken);
        Assert.Contains("NOTE that this is what they said", spoken);
        Assert.Contains("STYLE is not what we are here for", spoken);
    }

    /// <summary>Some tools write cues with no empty line between them: every cue's text is still read.</summary>
    [Theory]
    [InlineData("WEBVTT\n\n00:00:01.000 --> 00:00:04.000\nToday we are going to talk about\n00:00:04.000 --> 00:00:08.000\nthe rulings of fasting, and why\n00:00:08.000 --> 00:00:12.000\nit is one of the pillars that you have to know.\n")]
    [InlineData("1\n00:00:01,000 --> 00:00:04,000\nToday we are going to talk about\n2\n00:00:04,000 --> 00:00:08,000\nthe rulings of fasting, and why\n3\n00:00:08,000 --> 00:00:12,000\nit is one of the pillars that you have to know.\n")]
    public void Cues_without_empty_lines_between_them_are_read(string text)
    {
        var spoken = CaptionLanguageDetector.SpokenText(text);
        Assert.Contains("Today we are going to talk about", spoken);
        Assert.Contains("the rulings of fasting", spoken);
        Assert.Contains("pillars", spoken);
        Assert.Equal("en", CaptionLanguageDetector.DetectText(text));
    }

    [Fact]
    public void Entities_are_taken_out_and_apostrophes_kept()
    {
        var spoken = CaptionLanguageDetector.SpokenText("1\n00:00:01,000 --> 00:00:04,000\ndon&apos;t it&#39;s that&#x27;s &#x200F;here&amp;there&#8207;\n");
        Assert.Contains("don't it's that's", spoken);
        Assert.DoesNotContain("&", spoken);
        Assert.DoesNotContain("x200F", spoken);
        Assert.DoesNotContain("8207", spoken);
    }

    /// <summary>Letters Urdu or Persian use and Arabic does not, each enough to doubt a short Arabic file.</summary>
    [Theory]
    [InlineData('\u06BE')]
    [InlineData('\u06C0')]
    [InlineData('\u06C3')]
    [InlineData('\u06D3')]
    public void Urdu_and_persian_letters_are_not_arabic(char letter)
    {
        Assert.Null(CaptionLanguageDetector.DetectText($"1\n00:00:01,000 --> 00:00:05,000\nنتكلم اليوم عن أحكام الصيام {letter}{letter} وهو ركن\n"));
    }

    [Fact]
    public void Arabic_presentation_forms_end_before_the_byte_order_mark()
    {
        Assert.True(CaptionLanguageDetector.IsArabicScript('\uFEFC'));
        Assert.False(CaptionLanguageDetector.IsArabicScript('\uFEFF'));
    }
}

public class CaptionDetectionScanTests
{
    [Fact]
    public void A_caption_named_without_a_language_takes_the_one_its_text_is_in()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "ar.mp4", 10);
        Temp.Write(dir, "ar.srt", CaptionLanguageTests.ArabicSrt);
        Temp.Bytes(dir, "en.mp4", 10);
        Temp.Write(dir, "en.vtt", CaptionLanguageTests.EnglishVtt);

        var videos = FolderScanner.Scan(dir, false, batchLanguage: null).Videos;

        var ar = Assert.Single(videos[0].Captions);
        Assert.Equal(("ar", true), (ar.Language, ar.Detected));
        var en = Assert.Single(videos[1].Captions);
        Assert.Equal(("en", true), (en.Language, en.Detected));
        Assert.All(videos, v => Assert.Empty(v.Notes));
        Assert.All(videos, v => Assert.Empty(v.UnlabelledCaptionPaths));
    }

    [Fact]
    public void The_language_in_the_name_wins_over_the_text()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        Temp.Write(dir, "talk.en.srt", CaptionLanguageTests.ArabicSrt);

        var caption = Assert.Single(Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos).Captions);

        Assert.Equal(("en", false), (caption.Language, caption.Detected));
    }

    [Fact]
    public void The_language_in_the_metadata_wins_over_the_text()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        Temp.Write(dir, "talk.srt", CaptionLanguageTests.ArabicSrt);
        Temp.Write(dir, "talk.json", "{\"language\":\"en\"}");

        var caption = Assert.Single(Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos).Captions);

        Assert.Equal(("en", false), (caption.Language, caption.Detected));
    }

    [Fact]
    public void A_named_caption_is_used_ahead_of_a_detected_one_of_the_same_language()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        Temp.Write(dir, "talk.vtt", CaptionLanguageTests.EnglishVtt);
        Temp.Write(dir, "talk.en.vtt", "WEBVTT\n\n00:00.000 --> 00:05.000\nSomething else entirely\n");

        var video = Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos);

        var caption = Assert.Single(video.Captions);
        Assert.Equal(("talk.en.vtt", false), (Path.GetFileName(caption.Path), caption.Detected));
        var note = Assert.Single(video.Notes);
        Assert.Equal((ScanNoteCode.CaptionLanguageTwice, "talk.vtt"), (note.Code, note.Detail));
    }

    [Fact]
    public void A_caption_whose_text_does_not_tell_is_noted_and_left_for_the_person()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        var path = Temp.Write(dir, "talk.srt", "1\n00:00:01,000 --> 00:00:05,000\nAujourd'hui nous allons parler des règles du jeûne, qui sont nombreuses.\n");

        var video = Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos);

        Assert.Empty(video.Captions);
        Assert.Equal(new[] { path }, video.UnlabelledCaptionPaths);
        var note = Assert.Single(video.Notes);
        Assert.Equal((ScanNoteCode.CaptionLanguageUnknown, "talk.srt"), (note.Code, note.Detail));
    }

    /// <summary>The queue keeps a detected caption as detected, and reads queues saved before detection.</summary>
    [Fact]
    public void A_saved_queue_keeps_detected_and_reads_older_files()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(new CaptionFile("ar", "/media/talk.srt") { Detected = true }, web);
        Assert.Equal(new CaptionFile("ar", "/media/talk.srt") { Detected = true }, System.Text.Json.JsonSerializer.Deserialize<CaptionFile>(json, web));
        var older = System.Text.Json.JsonSerializer.Deserialize<CaptionFile>("{\"language\":\"en\",\"path\":\"/media/talk.en.srt\"}", web)!;
        Assert.Equal(("en", false), (older.Language, older.Detected));
    }

    /// <summary>A queue saved with a detected caption and a chosen one reopens with both; one saved before detection reads as named.</summary>
    [Fact]
    public void A_saved_queue_keeps_detected_and_chosen_captions_and_reads_older_files()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        Temp.Write(dir, "talk.srt", CaptionLanguageTests.ArabicSrt);
        var unknown = Temp.Write(dir, "talk.sbv", "0:00:01.000,0:00:04.000\nAujourd'hui nous allons parler des règles du jeûne, qui sont nombreuses.\n");
        var scanned = Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos);
        var video = CaptionChoices.Apply(scanned, [(unknown, (string?)"en")]);
        var queuePath = Path.Combine(dir, "queue.json");
        using (var queue = new ImportQueue(queuePath, []))
            queue.Add([QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow)]);

        using (var reopened = new ImportQueue(queuePath, []))
        {
            var item = Assert.Single(reopened.Items).Video;
            Assert.Equal(new[] { ("ar", "talk.srt", true), ("en", "talk.sbv", false) },
                item.Captions.Select(c => (c.Language, Path.GetFileName(c.Path), c.Detected)));
            Assert.Empty(item.UnlabelledCaptionPaths);
            Assert.Empty(item.Notes);
        }

        // A queue.json written before detection, with no "detected" and no unlabelled paths: read on first start
        var legacyPath = Path.Combine(Temp.Folder(), "queue.json");
        var node = System.Text.Json.JsonSerializer.SerializeToNode(
            new { Settings = new QueueSettings(), Items = new[] { QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow) } },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Strip(node, "detected", "unlabelledCaptionPaths");
        File.WriteAllText(legacyPath, node.ToJsonString());
        Assert.DoesNotContain("detected", File.ReadAllText(legacyPath), StringComparison.OrdinalIgnoreCase);
        using var older = new ImportQueue(legacyPath, []);
        var old = Assert.Single(older.Items).Video;
        Assert.Equal(new[] { ("ar", false), ("en", false) }, old.Captions.Select(c => (c.Language, c.Detected)));
        Assert.Empty(old.UnlabelledCaptionPaths);
    }

    private static void Strip(System.Text.Json.Nodes.JsonNode? node, params string[] names)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (names.Contains(key, StringComparer.OrdinalIgnoreCase)) obj.Remove(key);
                    else Strip(obj[key], names);
                }
                break;
            case System.Text.Json.Nodes.JsonArray array:
                foreach (var item in array) Strip(item, names);
                break;
        }
    }

    [Fact]
    public async Task A_file_left_out_is_not_sent_and_a_chosen_one_is()
    {
        var dir = Temp.Folder();
        var video = Unknown(dir, "talk.srt");
        var srt = Path.Combine(dir, "talk.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:04,000\nنص\n");

        var leftOut = await AttachStep.BuildAsync(CaptionChoices.Apply(video, [(srt, (string?)null)]), AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default, new RecordingContext(), default);
        Assert.Null(leftOut.Captions);

        var chosen = await AttachStep.BuildAsync(CaptionChoices.Apply(video, [(srt, (string?)"ar")]), AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default, new RecordingContext(), default);
        Assert.Equal("ar", Assert.Single(chosen.Captions!).Language);
    }

    private static ScannedVideo Unknown(string dir, params string[] captions)
    {
        Temp.Bytes(dir, "talk.mp4", 10);
        foreach (var caption in captions) Temp.Write(dir, caption, "1\n");
        return Assert.Single(FolderScanner.Scan(dir, false, batchLanguage: null).Videos);
    }

    [Fact]
    public void A_chosen_language_adds_the_file_to_the_captions()
    {
        var dir = Temp.Folder();
        var video = Unknown(dir, "talk.srt", "talk.sbv");
        var srt = Path.Combine(dir, "talk.srt");
        var sbv = Path.Combine(dir, "talk.sbv");

        var chosen = CaptionChoices.Apply(video, new[] { (srt, (string?)"ar"), (sbv, (string?)null) });

        var caption = Assert.Single(chosen.Captions);
        Assert.Equal(("ar", srt, false), (caption.Language, caption.Path, caption.Detected));
        Assert.Equal(new[] { sbv }, chosen.UnlabelledCaptionPaths);
        Assert.Equal("talk.sbv", Assert.Single(chosen.Notes).Detail);
        // Nothing chosen: the same video
        Assert.Same(video, CaptionChoices.Apply(video, new[] { (srt, (string?)null), (sbv, (string?)null) }));
    }

    [Fact]
    public void A_chosen_language_the_video_already_has_stays_out()
    {
        var dir = Temp.Folder();
        Temp.Write(dir, "talk.ar.srt", CaptionLanguageTests.ArabicSrt);
        var video = Unknown(dir, "talk.srt", "talk.sbv");
        var srt = Path.Combine(dir, "talk.srt");
        var sbv = Path.Combine(dir, "talk.sbv");
        var choices = new[] { (srt, (string?)"en"), (sbv, (string?)"en") };

        Assert.False(CaptionChoices.IsFree(video, choices, srt, "ar"));
        Assert.True(CaptionChoices.IsFree(video, choices, srt, "en"));
        // The first file chosen for a language has it
        Assert.False(CaptionChoices.IsFree(video, choices, sbv, "en"));

        var chosen = CaptionChoices.Apply(video, choices);
        Assert.Equal(new[] { ("ar", "talk.ar.srt"), ("en", "talk.srt") }, chosen.Captions.Select(c => (c.Language, Path.GetFileName(c.Path))));
        Assert.Equal(new[] { sbv }, chosen.UnlabelledCaptionPaths);
    }
}
