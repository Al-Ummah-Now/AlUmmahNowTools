using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// A VP9 file with a damaged picture: ffmpeg 6.1 to 7.1 stops with its "Internal bug" (-558323010) where 8.0 and later go on
/// (FFmpeg ticket 11553; production, 2026-12-28).
/// </summary>
public sealed class DamagedVideoTests
{
    /// <summary>What ffmpeg 7.1 said of such a file, word for word but for the addresses.</summary>
    private const string Bug = """
        [vp9 @ 0x13ca18200] [error] Not all references are available
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [error] Error submitting packet to decoder: Invalid data found when processing input
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [error] Error submitting packet to decoder: Invalid data found when processing input
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [fatal] A decoder returned an unexpected error code. This is a bug, please report it.
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [error] Error processing packet in decoder: Internal bug, should not have happened
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [error] Task finished with error code: -558323010 (Internal bug, should not have happened)
        [vist#0:0/vp9 @ 0x13ca0b780] [dec:vp9 @ 0x13ca12830] [error] Terminating thread with return code -558323010 (Internal bug, should not have happened)
        """;

    private const string TooManyErrors = """
        [vist#0:0/vp9 @ 0x7c77014480] [dec:vp9 @ 0x7c76c38c80] [error] Decoding error: Invalid data found when processing input
        [vist#0:0/vp9 @ 0x7c77014480] [dec:vp9 @ 0x7c76c38c80] [fatal] Decode error rate 0.990099 exceeds maximum 0.666667
        [vist#0:0/vp9 @ 0x7c77014480] [dec:vp9 @ 0x7c76c38c80] [error] Terminating thread with return code -1145393733 (Error number -1145393733 occurred)
        """;

    private const string NoInputFilters = """
        [error] Option bsf:0 (A comma-separated list of bitstream filters) cannot be applied to input url lesson.mkv -- you are trying to apply an input option to an output file or vice versa. Move this option before the file it belongs to.
        [fatal] Error opening input files: Invalid argument
        """;

    private const string NoLibvpx = "[error] Unknown decoder 'libvpx-vp9'";

    private const string DriverError = "[h264_nvenc @ 0x1] [error] driver error";

    private const string Whole = "10.0";

    /// <summary>A hardware encoder this system would pick</summary>
    private static readonly string Gpu = OperatingSystem.IsMacOS() ? "h264_videotoolbox" : "h264_nvenc";

    private sealed record Run(StepResult Result, QueueItem Item, List<Exception> Reported, RecordingContext Context, string[] Commands);

    /// <summary>The step over an ffmpeg that answers a plain decode, one with the frames split and one by libvpx.</summary>
    /// <param name="plain">Its messages and exit code; no messages: it ends well</param>
    private static async Task<Run?> Encode(string plain, string split = "", string libvpx = "", string codec = "vp9", string made = Whole, int splitCode = 190, IReadOnlyList<string>? encoders = null)
    {
        if (OperatingSystem.IsWindows()) return null;
        var bin = Temp.Folder();
        string Say(string name, string text)
        {
            var path = Path.Combine(bin, name);
            File.WriteAllText(path, text + "\n");
            return path;
        }
        string Script(string name, string body)
        {
            var path = Say(name, "#!/bin/sh\n" + body);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        string Answer(string name, string text, int code) => text.Length == 0 ? "exit 0" : $"cat '{Say(name, text)}' >&2; exit {code}";
        var commands = Path.Combine(bin, "commands");
        var ffmpeg = Script("ffmpeg", $$"""
            case "$*" in
              -version) echo 'ffmpeg version 7.1-essentials_build-www.gyan.dev Copyright (c) 2000-2024 the FFmpeg developers'; exit 0;;
              *-encoders*) printf ' ------\n{{string.Concat((encoders ?? ["libx264"]).Select(e => $" V....D {e} x\\n"))}}'; exit 0;;
              *color=c=black*) exit 0;;
              # Its formats: none for an encode in parts
              *-muxers*) exit 0;;
            esac
            echo "$*" >> '{{commands}}'
            for last; do case "$last" in *.mp4) echo x > "$last";; esac; done
            case "$*" in
              *vp9_superframe_split*) {{Answer("split", split, splitCode)}};;
              *libvpx-vp9*) {{Answer("libvpx", libvpx, 1)}};;
              *) {{Answer("plain", plain, 190)}};;
            esac
            """);
        static string Probe(string codec, int index, string seconds) =>
            $$$"""{"streams":[{"index":{{{index}}},"codec_type":"video","codec_name":"{{{codec}}}","profile":"Profile 0","pix_fmt":"yuv420p","width":640,"height":360,"avg_frame_rate":"25/1","duration":"{{{seconds}}}"}],"format":{"duration":"{{{seconds}}}"}}""";
        // The source has its video second; what is made of it is as long as the test says
        var ffprobe = Script("ffprobe", $$"""
            case "$*" in
              *lesson.mkv) cat '{{Say("source.json", Probe(codec, 1, Whole))}}';;
              *) cat '{{Say("made.json", Probe("h264", 0, made))}}';;
            esac
            """);
        var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>((ffmpeg, ffprobe)), hardware: () => encoders is not null);

        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mkv", 2500);
        var item = QueueItem.For(FolderScanner.Scan(dir, false, null).Videos[0], "b1", "ch1", DateTimeOffset.UtcNow);
        item.Sha256 = Temp.Sha(item.Video.Path);
        item.FingerprintHash = new string('c', 64);
        item.VideoChecked = item.VideoProbed = true;
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), new RenditionServer());
        var reported = new List<Exception>();
        var context = new RecordingContext();
        var step = new EncodeStep(api, new Uri("https://videos.api.example"), tools, new FakePackager(), Temp.Folder(), "Tools test", (ex, _) => reported.Add(ex), _ => long.MaxValue);
        var result = await step.RunAsync(item, context, default);
        return new Run(result, item, reported, context, File.ReadAllLines(commands));
    }

    [Fact]
    public async Task A_damaged_picture_that_stops_ffmpegs_decoder_is_decoded_again_here()
    {
        if (await Encode(Bug) is not { } run) return;
        Assert.Empty(run.Reported);
        Assert.Equal(StepResult.Done, run.Result);
        Assert.NotNull(run.Item.Renditions);
        Assert.Equal(2, run.Commands.Length);
        Assert.DoesNotContain("superframe", run.Commands[0], StringComparison.Ordinal);
        // The video's own stream, before the input: a cover picture is no VP9
        Assert.Contains("-bsf:1 vp9_superframe_split -i ", run.Commands[1], StringComparison.Ordinal);
        Assert.Contains(run.Context.Lines, l => l.Code == "decode_again" && l.Level == LogLevel.Warning);
        Assert.DoesNotContain(run.Context.Lines, l => l.Code == "encode_failed");
    }

    [Fact]
    public async Task An_ffmpeg_that_cannot_split_the_frames_decodes_with_libvpx()
    {
        if (await Encode(Bug, NoInputFilters) is not { } run) return;
        Assert.Equal(StepResult.Done, run.Result);
        Assert.Equal(3, run.Commands.Length);
        Assert.Contains("-c:1 libvpx-vp9 -i ", run.Commands[2], StringComparison.Ordinal);
        Assert.DoesNotContain("superframe", run.Commands[2], StringComparison.Ordinal);
    }

    [Theory]
    // Still too damaged, by ffmpeg's own measure; stopped in the same way; ended well with a part of it; no other way to decode it
    [InlineData(TooManyErrors, 69, "", Whole, 2)]
    [InlineData(Bug, 190, "", Whole, 2)]
    [InlineData("", 0, "", "0.12", 2)]
    [InlineData(NoInputFilters, 1, NoLibvpx, Whole, 3)]
    public async Task A_file_too_damaged_to_decode_says_so_and_is_not_tried_for_ever(string split, int splitCode, string libvpx, string made, int runs)
    {
        if (await Encode(Bug, split, libvpx, made: made, splitCode: splitCode) is not { } run) return;
        Assert.Equal(StepResult.Skipped, run.Result);
        Assert.Equal(runs, run.Commands.Length);
        var failed = Assert.IsType<LocalEncodeException>(Assert.Single(run.Reported));
        Assert.Equal("source_damaged", failed.Code);
        Assert.StartsWith("The file's video is damaged", failed.Message, StringComparison.Ordinal);
        Assert.Contains("The file's video is damaged (source_damaged", ErrorReporter.Plain(failed), StringComparison.Ordinal);
        Assert.Contains(run.Context.Lines, l => l.Code == "encode_failed" && l.Text.Contains("video is damaged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_newer_ffmpeg_that_gives_up_on_the_file_is_not_asked_again()
    {
        if (await Encode(TooManyErrors) is not { } run) return;
        Assert.Single(run.Commands);
        Assert.Equal("source_damaged", Assert.IsType<LocalEncodeException>(Assert.Single(run.Reported)).Code);
    }

    [Fact]
    public async Task Other_failures_and_other_codecs_are_as_before()
    {
        if (await Encode("[libx264 @ 0x1] [error] malloc failed") is not { } run) return;
        Assert.Single(run.Commands);
        Assert.Equal("ffmpeg_failed", Assert.IsType<LocalEncodeException>(Assert.Single(run.Reported)).Code);

        var av1 = (await Encode(Bug.Replace("vp9", "av1", StringComparison.Ordinal), codec: "av1"))!;
        Assert.Single(av1.Commands);
        Assert.Equal("ffmpeg_failed", Assert.IsType<LocalEncodeException>(Assert.Single(av1.Reported)).Code);
    }

    [Fact]
    public async Task A_damaged_file_is_not_held_against_the_graphics_card()
    {
        if (await Encode(Bug, TooManyErrors, encoders: [Gpu, "libx264"], splitCode: 69) is not { } run) return;
        Assert.Equal("source_damaged", Assert.IsType<LocalEncodeException>(Assert.Single(run.Reported)).Code);
        Assert.All(run.Commands, c => Assert.Contains(Gpu, c, StringComparison.Ordinal));
        Assert.DoesNotContain(run.Context.Lines, l => l.Code == "encoder_fallback");
        // A driver's error still goes to the next encoder
        var driver = (await Encode(DriverError, encoders: [Gpu, "libx264"]))!;
        Assert.Contains(driver.Context.Lines, l => l.Code == "encoder_fallback");
    }

    [Fact]
    public async Task A_failure_says_what_was_decoded_with_what_and_ffmpegs_last_words()
    {
        if (await Encode(Bug, Bug + "\n[error] lesson.mkv: x\n[error] /Users/someone/private/other.mkv: x") is not { } run) return;
        var extra = EncodeStep.FailureExtra(run.Reported.Single(), run.Item);
        Assert.Equal("7.1-essentials_build-www.gyan.dev", extra["ffmpeg"]);
        Assert.Equal("vp9, Profile 0, yuv420p, 640x360", extra["source"]);
        Assert.Equal("vp9, frames split; hardware decoding off", extra["decoder"]);
        Assert.Equal("libx264", extra["encoder"]);
        var log = string.Join(" ", extra.Where(e => e.Key.StartsWith("log", StringComparison.Ordinal)).Select(e => e.Value));
        Assert.Contains("Not all references are available", log, StringComparison.Ordinal);
        Assert.Contains("A decoder returned an unexpected error code", log, StringComparison.Ordinal);
        Assert.DoesNotContain("0x13ca", log, StringComparison.Ordinal);
        Assert.DoesNotContain("lesson", log, StringComparison.Ordinal);
        Assert.DoesNotContain("private", log, StringComparison.Ordinal);
        // The Errors page keeps 12 values of 200 characters
        Assert.InRange(extra.Count, 1, 12);
        Assert.All(extra.Values.OfType<string>(), v => Assert.InRange(v.Length, 0, 200));
        // Not an encode's failure: only what is known of the file
        Assert.DoesNotContain("ffmpeg", EncodeStep.FailureExtra(new IOException("x"), run.Item).Keys);
    }
}
