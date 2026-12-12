using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class CaptionTextTests
{
    [Theory]
    [InlineData(1256, "مرحبا بكم في درس اليوم")]
    [InlineData(28591, "Le café était déjà prêt.")]
    [InlineData(1252, "It’s a lesson — “welcome”…")]
    [InlineData(1252, "L’école et le café — déjà prêt.")]
    [InlineData(1200, "بسم الله الرحمن الرحيم")]
    [InlineData(1201, "بسم الله الرحمن الرحيم")]
    public void Legacy_and_bomless_captions_round_trip(int page, string speech)
    {
        var content = $"WEBVTT\r\n\r\n00:00.000 --> 00:01.000\r\n{speech}\r\n";
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page);
        Assert.Equal(content, CaptionText.Decode(encoding.GetBytes(content)));
    }

    [Fact]
    public async Task Existing_caption_step_sends_clean_utf8_for_real_world_encodings_and_formats()
    {
        var dir = Temp.Folder();
        var cp1256 = CodePagesEncodingProvider.Instance.GetEncoding(1256)!;
        var cp1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        var utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        var utf16BeNoBom = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        var fixtures = new (string Name, string Language, byte[] Bytes, string Expected)[]
        {
            (
                "win1256-ar.srt",
                "ar",
                cp1256.GetBytes("1\r\n00:00:01,000 --> 00:00:04,000\r\nالسلام عليكم، كيف حالكم؟\r\n"),
                "1\r\n00:00:01,000 --> 00:00:04,000\r\nالسلام عليكم، كيف حالكم؟\r\n"
            ),
            (
                "win1252-en.srt",
                "en",
                cp1252.GetBytes("1\r\n00:00:01,000 --> 00:00:04,000\r\nIt’s “clear” — yes…\r\n"),
                "1\r\n00:00:01,000 --> 00:00:04,000\r\nIt’s “clear” — yes…\r\n"
            ),
            (
                "utf16le-nobom.srt",
                "ar",
                utf16LeNoBom.GetBytes("1\r\n00:00:01,000 --> 00:00:04,000\r\nبسم الله الرحمن الرحيم\r\n"),
                "1\r\n00:00:01,000 --> 00:00:04,000\r\nبسم الله الرحمن الرحيم\r\n"
            ),
            (
                "utf16be-nobom.vtt",
                "en",
                utf16BeNoBom.GetBytes("WEBVTT\r\n\r\n00:00:01.000 --> 00:00:04.000\r\nHello world\r\n"),
                "WEBVTT\r\n\r\n00:00:01.000 --> 00:00:04.000\r\nHello world\r\n"
            ),
            (
                "utf8-bom-youtube.vtt",
                "ar",
                utf8Bom.GetPreamble().Concat(Encoding.UTF8.GetBytes("WEBVTT\nKind: captions\nLanguage: ar\n\nSTYLE\n::cue { color: white; }\n\n00:00:00.120 --> 00:00:02.450 align:start position:0%\nبسم<00:00:00.480><c> الله</c>\n")).ToArray(),
                "WEBVTT\nKind: captions\nLanguage: ar\n\nSTYLE\n::cue { color: white; }\n\n00:00:00.120 --> 00:00:02.450 align:start position:0%\nبسم<00:00:00.480><c> الله</c>\n"
            ),
            (
                "odd-timestamps.srt",
                "en",
                Encoding.UTF8.GetBytes("1\n\n0:00:01.5-->0:00:03.25 X1:40 X2:600\nFirst line\n\nSecond line\n2\n00:03 --> 00:05\nThird line\n"),
                "1\n\n0:00:01.5-->0:00:03.25 X1:40 X2:600\nFirst line\n\nSecond line\n2\n00:03 --> 00:05\nThird line\n"
            ),
            (
                "youtube.sbv",
                "ar",
                cp1256.GetBytes("0:00:00.000,0:00:03.500\r\nمرحبا بكم\r\n\r\n0:00:03.500,0:00:07.120\r\nالسطر الثاني\r\n"),
                "0:00:00.000,0:00:03.500\r\nمرحبا بكم\r\n\r\n0:00:03.500,0:00:07.120\r\nالسطر الثاني\r\n"
            ),
        };

        var videoPath = Temp.Bytes(dir, "lesson.mp4", 32);
        foreach (var (name, language, bytes, expected) in fixtures)
        {
            var captionPath = Path.Combine(dir, name);
            File.WriteAllBytes(captionPath, bytes);
            var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, "added") };
            var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
            var video = new ScannedVideo(videoPath, 32, 0, "video/mp4", [new CaptionFile(language, captionPath)], null, null, null, new ImportMetadata { FallbackTitle = "lesson" }, []);
            var item = QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow);
            item.AlreadyImported = true;
            item.ServerItemId = "item-1";
            item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = language, Status = StepStatus.Running }];

            Assert.Equal(StepResult.Done, await new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
            var call = server.Calls.Single(c => c.Path == "/api/admin/import/items/item-1/existing-sidecar");
            var sent = JsonNode.Parse(call.Body)!["captions"]![0]!["content"]!.GetValue<string>();
            Assert.Equal(expected, sent);
            Assert.DoesNotContain('\0', sent);
            Assert.DoesNotContain('\uFFFD', sent);
        }
    }

    [Fact]
    public void Limit_measures_utf8_after_decoding()
    {
        var arabic = new string('ب', CaptionText.MaxBytes / 2);
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1256)!;
        Assert.Equal(arabic, CaptionText.Decode(encoding.GetBytes(arabic)));
        Assert.Throws<FormatException>(() => CaptionText.Decode(encoding.GetBytes(arabic + "a")));
        Assert.Throws<FormatException>(() => CaptionText.Decode([0xFF, 0xFE, 0x41]));
    }

    [Theory]
    [InlineData("zh-Hans-CN", "zh-hans-cn")]
    [InlineData("en-US-orig", "en-us-orig")]
    [InlineData("ar_EG", "ar-eg")]
    [InlineData("../ar", null)]
    public void Language_normalization_preserves_distinct_tracks(string input, string? expected) =>
        Assert.Equal(expected, ImportMetadata.LanguageCode(input));

    [Fact]
    public void Translation_keeps_the_published_track_key() =>
        Assert.Equal("ar-eg-orig", ImportMetadata.TranslationSource(["en", "ar", "ar-eg-orig"], ["ar", "en"]));
}
