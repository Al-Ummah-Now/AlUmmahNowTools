using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Windows' own encoder (<c>h264_mf</c>). It refused every encode for <c>-profile main</c>. The command is checked everywhere; on
/// Windows with an ffmpeg the real encoder takes each of its options, on Microsoft's software encoder where there is no hardware.
/// </summary>
public sealed class MediaFoundationTests
{
    private const string Encoder = "h264_mf";

    private static (int Code, string Output, string Error) Run(string exe, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, error.Result);
    }

    private static bool Real()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return Run("ffmpeg", ["-hide_banner", "-encoders"]).Output.Contains(Encoder, StringComparison.Ordinal); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static PlannedRung Rung(string profile) => new("x", 1280, 720, 2_800_000, 5_600_000, 0, profile);

    [Theory]
    [InlineData("main", "77")]
    [InlineData("high", "100")]
    public void It_is_told_the_profile_by_number_and_to_use_hardware_only(string profile, string number)
    {
        var options = string.Join(" ", H264Encoders.Options(Encoder, Rung(profile), 23, 60, 0));
        Assert.StartsWith($"-profile:v:0 {number} -g:v:0 60 ", options);
        Assert.EndsWith("-hw_encoding:v:0 1", options);
        Assert.Contains("-c:v h264_mf -hw_encoding 1 -f null -", string.Join(" ", H264Encoders.ProbeArguments(Encoder)));
        // Hardware encoders take NV12; not all take the planar format
        Assert.Equal("format=nv12", H264Encoders.FilterFormat(Encoder));
        // The others know the names
        foreach (var other in H264Encoders.Preferred.Where(e => e != Encoder)) Assert.Contains($"-profile:v:0 {profile} ", string.Join(" ", H264Encoders.Options(other, Rung(profile), 23, 60, 0)));
    }

    [Fact]
    public void Where_ffmpeg_is_asked_for_the_encoder_is_there() => Assert.True(Real() || Environment.GetEnvironmentVariable("TOOLS_TESTS_NEED_MF") != "1");

    /// <summary>Each alone, so that a refusal says which</summary>
    [Fact]
    public void Windows_encoder_takes_every_option_it_is_given()
    {
        if (!Real()) return;
        var refused = new List<string>();
        foreach (var profile in new[] { "main", "high" })
        foreach (var pair in H264Encoders.Options(Encoder, Rung(profile), 23, 60, 0).Chunk(2))
        {
            var (code, _, error) = Run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "warning", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=1", "-vf", H264Encoders.FilterFormat(Encoder), "-c:v:0", Encoder, .. pair, "-f", "null", "-"]);
            Console.WriteLine($"{string.Join(" ", pair)}: {code} {error.Trim()}");
            // No hardware is no refusal of the option, which is said before any encoder is looked for
            var hardware = pair[0].StartsWith("-hw_encoding", StringComparison.Ordinal);
            if ((code != 0 && !hardware) || error.Contains("option", StringComparison.OrdinalIgnoreCase)) refused.Add($"{string.Join(" ", pair)}: {error.Trim()}");
        }
        Assert.Empty(refused);
    }

    [Fact]
    public async Task What_it_makes_passes_the_servers_checks()
    {
        if (!Real()) return;
        var dir = Temp.Folder();
        var source = Path.Combine(dir, "source.mp4");
        var made = Run("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=9", "-f", "lavfi", "-i", "sine=d=9", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", source]);
        Assert.True(made.Code == 0, made.Error);
        var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe")));
        var ladder = Ladder.Settings.Ladder;
        var info = await tools.ProbeAsync(source, default);
        var rungs = EncodeLadder.For(info, ladder);
        Assert.Equal(["high", "main"], rungs.Select(r => r.Profile).Distinct().Order());
        var outputs = rungs.Select(r => Path.Combine(dir, r.Name + ".mp4")).ToList();

        // With hardware, the app's own command; without (a runner in the cloud), the same one on the software encoder
        var probe = Run("ffmpeg", H264Encoders.ProbeArguments(Encoder));
        Console.WriteLine($"Hardware Media Foundation: {(probe.Code == 0 ? "yes" : "no")} {probe.Error.Trim()}");
        var args = FfmpegMediaTools.Arguments(source, info, rungs, outputs, Encoder, ladder).ToList();
        if (probe.Code != 0)
        {
            for (var i = 0; i < args.Count; i++) if (args[i].StartsWith("-hw_encoding", StringComparison.Ordinal)) args[i + 1] = "0";
        }
        var (code, _, error) = Run("ffmpeg", args);
        Console.WriteLine(error);
        Assert.True(code == 0, error);

        await tools.VerifyOutputsAsync(rungs, outputs, info, ladder, default);
        for (var i = 0; i < rungs.Count; i++)
        {
            var stream = JsonNode.Parse(Run("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_streams", "-of", "json", outputs[i]]).Output)!["streams"]![0]!;
            Console.WriteLine($"{rungs[i].Name}: {stream["profile"]}, {stream["bit_rate"]} b/s of {rungs[i].Maxrate}, b-frames {stream["has_b_frames"]}, {stream["color_space"]}");
            Assert.Contains(rungs[i].Profile, stream["profile"]!.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.InRange(double.Parse(stream["bit_rate"]!.ToString(), CultureInfo.InvariantCulture), 1, rungs[i].Maxrate);
            Assert.Equal("bt709", stream["color_space"]!.ToString());
        }
    }
}
