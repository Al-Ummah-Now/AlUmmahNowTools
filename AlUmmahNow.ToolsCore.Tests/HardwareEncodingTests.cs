using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// "Use hardware encoding (experimental)" (owner 2026-12-18: shipped switched off, on only by the setting): off, the encode is
/// libx264 then libopenh264 and no hardware encoder is ever probed; on, hardware first with a test encode each.
/// </summary>
public sealed class HardwareEncodingTests
{
    /// <summary>A fake ffmpeg with every encoder, whose test encodes all work; each run is written to <c>calls.log</c>.</summary>
    private static (string Ffmpeg, string Log) FakeFfmpeg()
    {
        var dir = Temp.Folder();
        var ffmpeg = Path.Combine(dir, "ffmpeg.sh");
        var log = Path.Combine(dir, "calls.log");
        Temp.Script(ffmpeg, """
            #!/bin/sh
            echo "$*" >> "__LOG__"
            for a in "$@"; do
              if [ "$a" = "-encoders" ]; then
                printf 'Encoders:\n V..... = Video\n ------\n V....D h264_videotoolbox VideoToolbox\n V....D h264_nvenc NVIDIA NVENC\n V....D h264_qsv Intel QSV\n V....D h264_vaapi VAAPI\n V....D libx264 libx264 H.264\n V....D libopenh264 OpenH264\n'
                exit 0
              fi
            done
            exit 0
            """.Replace("__LOG__", log));
        return (ffmpeg, log);
    }

    /// <summary>What the scripts of these tests rely on, while other tests start programs at the same moment ("Text file busy" on Linux).</summary>
    [Fact]
    public async Task A_script_can_be_started_as_soon_as_it_is_written()
    {
        if (OperatingSystem.IsWindows()) return;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                var path = Path.Combine(Temp.Folder(), "script.sh");
                Temp.Script(path, "#!/bin/sh\nexit 3\n");
                using var process = System.Diagnostics.Process.Start(path);
                process.WaitForExit();
                Assert.Equal(3, process.ExitCode);
            }
        })));
    }

    private static string[] Probes(string log) =>
        File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Contains("-f null", StringComparison.Ordinal)).ToArray() : [];

    private static FfmpegMediaTools Tools(string ffmpeg, string os, Func<bool>? hardware, Func<string?>? prefer = null, Action? lookedForRenderNodes = null) =>
        new(
            _ => Task.FromResult<(string, string)?>((ffmpeg, ffmpeg)),
            time: null,
            osOverride: os,
            preferOverride: prefer ?? (() => null),
            findVaapiDevices: () =>
            {
                lookedForRenderNodes?.Invoke();
                return ["/dev/dri/renderD128"];
            },
            hardware: hardware);

    [Theory]
    [InlineData("darwin")]
    [InlineData("linux")]
    [InlineData("windows")]
    public async Task Off_by_default_picks_libx264_without_probing_any_hardware_encoder(string os)
    {
        if (OperatingSystem.IsWindows()) return;
        var (ffmpeg, log) = FakeFfmpeg();
        var renderNodes = 0;
        // No setting given: what every caller that does not pass one gets
        var tools = Tools(ffmpeg, os, hardware: null, lookedForRenderNodes: () => renderNodes++);

        Assert.Equal("libx264", await tools.PickEncoderAsync(default));
        // libx264 cannot be used: libopenh264, still no hardware
        Assert.Equal("libopenh264", await tools.PickEncoderAsync(new HashSet<string> { "libx264" }, default));
        Assert.Empty(Probes(log));
        Assert.Equal(0, renderNodes);
    }

    [Fact]
    public async Task Off_in_the_settings_is_the_same_as_no_setting()
    {
        if (OperatingSystem.IsWindows()) return;
        var (ffmpeg, log) = FakeFfmpeg();
        Assert.Equal("libx264", await Tools(ffmpeg, "linux", hardware: () => false).PickEncoderAsync(default));
        Assert.Empty(Probes(log));
        Assert.False(new ToolsPreferences().HardwareEncoding);
    }

    [Theory]
    [InlineData("darwin", "h264_videotoolbox")]
    [InlineData("linux", "h264_nvenc")]
    [InlineData("windows", "h264_nvenc")]
    public async Task On_picks_the_platforms_first_hardware_encoder_after_a_test_encode(string os, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var (ffmpeg, log) = FakeFfmpeg();
        Assert.Equal(expected, await Tools(ffmpeg, os, hardware: () => true).PickEncoderAsync(default));
        Assert.Contains(Probes(log), l => l.Contains("-c:v " + expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Turning_it_on_or_off_holds_from_the_next_pick()
    {
        if (OperatingSystem.IsWindows()) return;
        var (ffmpeg, log) = FakeFfmpeg();
        var on = false;
        var tools = Tools(ffmpeg, "linux", hardware: () => on);

        Assert.Equal("libx264", await tools.PickEncoderAsync(default));
        Assert.Empty(Probes(log));
        on = true;
        Assert.Equal("h264_nvenc", await tools.PickEncoderAsync(default));
        on = false;
        Assert.Equal("libx264", await tools.PickEncoderAsync(default));
    }

    [Fact]
    public async Task TOOLS_ENCODER_still_wins_over_the_setting()
    {
        if (OperatingSystem.IsWindows()) return;
        var (ffmpeg, _) = FakeFfmpeg();
        // An encoder named for support or debugging: used with the setting off
        Assert.Equal("h264_qsv", await Tools(ffmpeg, "linux", hardware: () => false, prefer: () => "qsv").PickEncoderAsync(default));
        // Software asked for: no hardware with the setting on
        var (ffmpeg2, log2) = FakeFfmpeg();
        Assert.Equal("libx264", await Tools(ffmpeg2, "linux", hardware: () => true, prefer: () => "software").PickEncoderAsync(default));
        Assert.Empty(Probes(log2));
    }

    [Fact]
    public void The_setting_is_remembered_and_an_older_preferences_file_reads_as_off()
    {
        var path = Path.Combine(Temp.Folder(), "preferences.json");
        File.WriteAllText(path, """{ "Language": "ar", "EncodeHere": true }""");
        Assert.False(ToolsPreferences.Load(path).HardwareEncoding);

        var prefs = new ToolsPreferences { HardwareEncoding = true };
        prefs.Save(path);
        Assert.True(ToolsPreferences.Load(path).HardwareEncoding);
    }

    [Fact]
    public async Task A_software_encode_runs_as_before_without_the_local_hardware_checks()
    {
        var (item, _, api, work) = EncodeStepTests.Setup();
        // Renditions the hardware check would refuse: a software encode is not held to it (the server checks it, as before)
        var media = new FakeMedia { InvalidOutputEncoders = { "libx264" } };
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await EncodeStepTests.Step(api, work, media).RunAsync(item, context, default));
        Assert.Equal("Tools test, ffmpeg libx264", item.Renditions!.Encoder);
        Assert.DoesNotContain(context.Lines, l => l.Code == "encoder_fallback");
    }
}
