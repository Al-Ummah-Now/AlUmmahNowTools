using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>The renditions encoded on this computer for one file, until the server has them (TA-12).</summary>
public sealed class RenditionSet
{
    /// <summary>
    /// The folder with one sub-folder per rung: <c>index.m3u8</c> and <c>stream.mp4</c> (video only, with an <c>audio</c>
    /// rendition beside them), or from a server without that layout <c>index.m3u8</c>, <c>init.mp4</c>, <c>seg_00001.m4s</c>…
    /// </summary>
    public string Directory { get; set; } = "";
    /// <summary>The rungs, and <c>audio</c> when the sound is a rendition of its own</summary>
    public List<string> Rungs { get; set; } = new();
    public List<RenditionFile> Files { get; set; } = new();
    public long Bytes { get; set; }
    /// <summary>What encoded them, sent with the staging (e.g. "Al Ummah Now Tools 1.0, ffmpeg libx264")</summary>
    public string Encoder { get; set; } = "";
    public string? StagingId { get; set; }
    /// <summary>Every file was sent once; after a restart only the files the server says are missing go again</summary>
    public bool FirstPassDone { get; set; }
    /// <summary>The server took the staging; the local files are deleted</summary>
    public bool Sent { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    /// <summary>A file above this goes up in parts of <see cref="PartBytes"/>; 0: every file in one PUT</summary>
    public long MaxFileBytes { get; set; }
    public long PartBytes { get; set; }
    /// <summary>Parts the server took (<c>720p/stream.mp4#3</c>) to this staging: not sent again after a restart</summary>
    public List<string> SentParts { get; set; } = new();

    /// <summary>
    /// The same files for another video, with nothing sent yet. Null when the earlier video's staging took them: they are no
    /// longer on this computer, and the server encodes the new video itself.
    /// </summary>
    public RenditionSet? ForNewVideo()
    {
        if (Sent) return null;
        (StagingId, FirstPassDone) = (null, false);
        SentParts.Clear();
        return this;
    }

    /// <summary>How many PUTs a file takes: 1, or its parts (the server's prebuiltParts).</summary>
    public int Parts(long bytes) => MaxFileBytes <= 0 || PartBytes <= 0 || bytes <= MaxFileBytes ? 1 : (int)((bytes + PartBytes - 1) / PartBytes);
}

/// <summary>What the server did with the renditions once its transcode ran.</summary>
public sealed record RenditionVerdict(
    [property: JsonPropertyName("used")] bool Used,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("rung")] string? Rung,
    [property: JsonPropertyName("transcodeFailed")] bool TranscodeFailed = false);

/// <summary>A local encode that cannot be done here; the server then encodes the file itself.</summary>
public sealed class LocalEncodeException : Exception
{
    public LocalEncodeException(string code, string message, Exception? inner = null) : base(message, inner) => Code = code;

    /// <summary>source_read (the file stopped being readable), ffmpeg_missing, probe_failed, no_video (sound alone), no_media (neither), no_dimensions (a video whose size could not be told), no_audio, disk_space, ffmpeg_failed, too_short (the encoded video), copy_differs, took_too_long, package_failed, too_large, settings_invalid, colour_unsupported (no conversion shows it right), hdr_settings (the server's HDR tables are others), colour_tags (the encoder wrote other colours) or source_damaged (its video cannot be decoded)</summary>
    public string Code { get; }

    /// <summary>What ffmpeg or ffprobe ended with</summary>
    public int? ExitCode { get; init; }
    internal bool TimedOut { get; init; }

    /// <summary>ffmpeg's decoder stopped at a damaged picture, where it should have gone on (<see cref="SourceDecoding"/>)</summary>
    internal bool DecoderStopped { get; init; }

    /// <summary>This ffmpeg has no such option, or no such decoder</summary>
    internal bool NotOffered { get; init; }

    /// <summary>For the error report: which ffmpeg, what it decoded and encoded with what, its last words. No names, no paths</summary>
    internal IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// How a source's video is decoded, always in software. A VP9 packet may hold several frames; when one of them is damaged,
/// ffmpeg 6.1 to 7.1 sends the next packet too early and ends the whole encode with "Internal bug, should not have happened"
/// (-558323010; FFmpeg ticket 11553, fixed in 8.0).
/// </summary>
public enum SourceDecoding
{
    /// <summary>As ffmpeg does by itself</summary>
    Default,
    /// <summary>Each frame in a packet of its own, so that a damaged one is left out as in later versions (an option of ffmpeg 7.0 and later)</summary>
    SplitFrames,
    /// <summary>With libvpx, which takes such a packet whole</summary>
    Libvpx,
}

/// <summary>What ffprobe says of a video track.</summary>
/// <param name="Index">Its number among all the file's tracks</param>
public sealed record VideoTrack(int Index, string Codec, string Profile, string PixelFormat);

/// <summary>A source as ffprobe sees it.</summary>
/// <param name="DurationSeconds">How long the container says it is</param>
/// <param name="VideoSeconds">How long its video is; 0 when it does not say</param>
/// <param name="AudioSeconds">How long its first sound is; 0 when it does not say</param>
public sealed record SourceInfo(int Width, int Height, int Rotation, double Fps, bool HasAudio, double DurationSeconds, double VideoSeconds = 0, double AudioSeconds = 0)
{
    /// <summary>The picture's colours; null when nothing was read of them.</summary>
    public SourceColour? Colour { get; init; }

    /// <summary>The picture's track; null when nothing was read of it.</summary>
    public VideoTrack? Video { get; init; }

    /// <summary>What ffmpeg found the file to be, by its names for it ("mov,mp4,m4a,3gp,3g2,mj2"), whatever the file is called.</summary>
    public string Format { get; init; } = "";

    /// <summary>How its video is to be decoded.</summary>
    public SourceDecoding Decoding { get; init; }

    /// <summary>How long what is encoded of it is: a container is as long as its longest track, which may be a subtitle.</summary>
    public double Seconds
    {
        get
        {
            // Both known, or it is not known which is the longer
            var streams = VideoSeconds > 0 && (!HasAudio || AudioSeconds > 0) ? Math.Max(VideoSeconds, AudioSeconds) : 0;
            return streams <= 0 ? DurationSeconds : DurationSeconds <= 0 ? streams : Math.Min(streams, DurationSeconds);
        }
    }

    /// <summary>
    /// What is missing of what was encoded from it: its video and its sound each reach their own length in the source, to the
    /// second (half of it for a clip shorter than two). A track that does not say how long it is must be as long as the container.
    /// </summary>
    /// <returns>Null: nothing</returns>
    /// <param name="sound">Whether this file was to carry the sound (a lower rung beside the shared audio does not)</param>
    public string? Missing(SourceInfo made, bool sound = true)
    {
        // An encoded file that says neither (no MP4 of ours) is taken at its container's word
        var silent = made.VideoSeconds <= 0 && made.AudioSeconds <= 0;
        if (Short("video", VideoSeconds, silent ? made.DurationSeconds : made.VideoSeconds) is { } video) return video;
        if (!HasAudio || !sound) return null;
        return made.HasAudio ? Short("sound", AudioSeconds, silent ? made.DurationSeconds : made.AudioSeconds) : "The encoded video has no sound";
    }

    private string? Short(string what, double known, double made)
    {
        var all = known <= 0 ? DurationSeconds : DurationSeconds <= 0 ? known : Math.Min(known, DurationSeconds);
        if (made > 0 && made >= all - Math.Min(1, all / 2)) return null;
        return string.Create(CultureInfo.InvariantCulture, $"The encoded video's {what} is {made:0.##} s long and the file's {all:0.##} s");
    }
}

/// <summary>One rung to encode: the server's rung at this source's size.</summary>
public sealed record PlannedRung(string Name, int Width, int Height, int Maxrate, int Bufsize, int Audio, string Profile);

/// <summary>The server's ladder for a source, the same rule as the media container's <c>ladderFor</c> (apps/media/container/ladder.mjs).</summary>
public static class EncodeLadder
{
    /// <summary>A rung's name names its folder and files here, so only names like the server's ("360p", "1080p") are taken.</summary>
    private static readonly System.Text.RegularExpressions.Regex RungName = new("^[0-9]{3,4}p$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static IReadOnlyList<PlannedRung> For(SourceInfo source, EncodeLadderSettings settings)
    {
        if (settings.Rungs.Count == 0 || settings.Rungs.Any(r => r.Name is null || !RungName.IsMatch(r.Name)))
        {
            throw new LocalEncodeException("settings_invalid", "The server's encoding settings name a rung the app does not take");
        }
        var quarter = Math.Abs(source.Rotation) % 180 == 90;
        var width = quarter ? source.Height : source.Width;
        var height = quarter ? source.Width : source.Height;
        if (width <= 0 || height <= 0) throw new LocalEncodeException("no_dimensions", "The size of the picture could not be read");
        var portrait = height > width;
        var shortSide = Math.Min(width, height);
        var aspect = (double)width / height;
        var rungs = settings.Rungs.Where(r => r.Short <= shortSide + settings.ShortSideTolerance).ToList();
        if (rungs.Count == 0) rungs = new List<EncodeRungSetting> { settings.Rungs[0] with { Short = EvenDown(shortSide) } };
        var high = settings.Video.Profile?.High;
        return rungs.Select(r =>
        {
            var s = Math.Min(r.Short, EvenDown(shortSide));
            var w = portrait ? s : Even(s * aspect);
            var h = portrait ? Even(s / aspect) : s;
            var profile = h >= (high?.MinHeight ?? 720) || w >= (high?.MinWidth ?? 1280) ? "high" : "main";
            return new PlannedRung(r.Name, w, h, r.Maxrate, (int)(r.Maxrate * settings.Video.BufsizeFactor), r.Audio, profile);
        }).ToList();
    }

    /// <summary>The output frame rate: sources above the cap's threshold are encoded at the cap.</summary>
    public static double? CappedFps(SourceInfo source, EncodeLadderSettings settings) =>
        source.Fps > settings.Video.FpsCap.AboveFps ? settings.Video.FpsCap.Fps : null;

    // As JavaScript's Math.round (halves up), never below 2
    private static int Even(double n) => Math.Max(2, (int)Math.Round(n / 2, MidpointRounding.AwayFromZero) * 2);
    private static int EvenDown(int n) => Math.Max(2, n / 2 * 2);
}

/// <summary>
/// H.264 encoder detection, OS-scoped hardware-first ordering, probing, and fallback rules.
/// <para>
/// Ported from Maktaba (<c>github.com/Hamza-Labs-Core/Maktaba</c>, <c>origin/main</c>; same owner):
/// header-safe <c>ffmpeg -encoders</c> legend skipping (<c>cmd/maktaba-server/internal/ffmpeg/check.go:parseCodecs</c>),
/// OS-scoped hardware-first priority for macOS VideoToolbox, Linux NVENC → QSV → VA-API, and Windows NVENC → QSV
/// (<c>streaming/internal/ffmpeg/hwaccel.go</c>), 0.2 s black-frame null probing (<c>hwaccel.go:encodes</c>),
/// Linux <c>/dev/dri/renderD*</c> render-node discovery for <c>h264_vaapi</c> (<c>streaming/internal/ffmpeg/vaapi.go</c>;
/// Tools relies directly on the ffmpeg test encode as Maktaba does when <c>vainfo</c> is absent),
/// VideoToolbox <c>-allow_sw 0 -realtime 1</c> probe flags (<c>streaming/internal/channel/config.go</c> and <c>cluster/capability.go</c>),
/// and transient session-limit refusal detection + 30 s fallback window (<c>streaming/internal/ffmpeg/transcode.go</c>).
/// </para>
/// <para>
/// Extended in Tools for desktop/LGPL (TA-19) and TA-12 prebuilt parity:
/// Windows <c>h264_amf</c> and <c>h264_mf</c>, <c>libopenh264</c> LGPL software fallback,
/// per-file candidate-chain retry (committing permanent blacklisting only after a fallback succeeds),
/// and local output/segment verification aligned with <c>apps/media/container/prebuilt.mjs</c>.
/// </para>
/// </summary>
public static class H264Encoders
{
    public const string VaapiDevice = "/dev/dri/renderD128";

    /// <summary>
    /// Maktaba <c>transcode.go</c> fallback window: only a hardware failure that dies within 30 s is treated as an
    /// encoder-startup/compatibility failure eligible for local fallback; late failures avoid permanently blacklisting the GPU.
    /// </summary>
    public static readonly TimeSpan FallbackWindow = TimeSpan.FromSeconds(30);

    /// <summary>How long a transiently busy GPU encoder (e.g. NVENC session limit) is skipped before re-probing.</summary>
    public static readonly TimeSpan BusyCooldown = TimeSpan.FromSeconds(30);

    /// <summary>The order without "Use hardware encoding": software only, as the server encodes (no hardware encoder is probed).</summary>
    public static readonly string[] Software = { "libx264", "libopenh264" };

    /// <summary>Canonical hardware-first encoder order across all platforms, ending in software encoders (the setting on).</summary>
    public static readonly string[] Preferred = { "h264_videotoolbox", "h264_nvenc", "h264_qsv", "h264_amf", "h264_vaapi", "h264_mf", "libx264", "libopenh264" };

    public static bool IsHardware(string encoder) => encoder is not ("libx264" or "libopenh264");

    /// <summary>
    /// OS-scoped encoder priority order:
    /// macOS tries VideoToolbox then software (Maktaba <c>hwaccel.go</c>);
    /// Linux tries NVENC, QSV, VA-API then software (Maktaba <c>hwaccel.go</c> + <c>vaapi.go</c>);
    /// Windows tries NVENC, QSV (Maktaba), then AMF, Media Foundation (Tools extensions), then software.
    /// </summary>
    public static IReadOnlyList<string> PreferredForPlatform(string? os = null)
    {
        var kind = (os ?? CurrentOs()).ToLowerInvariant();
        return kind switch
        {
            "darwin" or "osx" or "macos" => new[] { "h264_videotoolbox", "libx264", "libopenh264" },
            "linux" => new[] { "h264_nvenc", "h264_qsv", "h264_vaapi", "libx264", "libopenh264" },
            "windows" => new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264", "libopenh264" },
            _ => Preferred,
        };
    }

    internal static string CurrentOs() =>
        OperatingSystem.IsMacOS() ? "darwin" :
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsWindows() ? "windows" : "other";

    /// <summary>
    /// Parses video encoder names from <c>ffmpeg -encoders</c> (skipping legend/header lines before <c>------</c>
    /// when present, matching Maktaba's <c>parseCodecs</c>).
    /// </summary>
    public static HashSet<string> ParseVideoEncoders(string encodersOutput)
    {
        var lines = encodersOutput.Split('\n');
        var hasSeparator = lines.Any(l =>
        {
            var trimmed = l.Trim();
            return trimmed.Length >= 3 && trimmed.All(c => c == '-');
        });
        var started = !hasSeparator;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (!started)
            {
                if (trimmed.Length >= 3 && trimmed.All(c => c == '-')) started = true;
                continue;
            }
            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // " V....D libx264  libx264 H.264 …": capabilities, then the name
            if (parts.Length >= 2 && parts[0].Length == 6 && parts[0][0] == 'V') names.Add(parts[1]);
        }
        return names;
    }

    /// <summary>
    /// Returns preferred encoders present in <c>ffmpeg -encoders</c>: software only (libx264, then libopenh264) unless
    /// <paramref name="hardware"/> ("Use hardware encoding (experimental)" is on), then hardware first, filtered by OS.
    /// An optional <paramref name="prefer"/> override (<c>TOOLS_ENCODER</c>: <c>auto</c>, <c>software</c>/<c>off</c>/<c>none</c>/<c>libx264</c>,
    /// or a specific encoder name, mirroring Maktaba's <c>MAKTABA_HWACCEL_PREFER</c>) wins over the setting.
    /// </summary>
    public static IReadOnlyList<string> Candidates(string encodersOutput, string? os = null, string? prefer = null, bool hardware = false)
    {
        var names = ParseVideoEncoders(encodersOutput);
        var mode = (prefer ?? "").Trim().ToLowerInvariant();
        if (mode is "software" or "off" or "none" or "cpu" or "libx264")
        {
            return Software.Where(names.Contains).ToList();
        }
        if (mode.Length > 0 && mode != "auto")
        {
            var explicitName = mode switch
            {
                "vt" or "videotoolbox" => "h264_videotoolbox",
                "nvenc" => "h264_nvenc",
                "qsv" => "h264_qsv",
                "amf" => "h264_amf",
                "vaapi" => "h264_vaapi",
                "mf" => "h264_mf",
                "openh264" => "libopenh264",
                _ => mode,
            };
            var list = new List<string>();
            if (names.Contains(explicitName)) list.Add(explicitName);
            foreach (var sw in new[] { "libx264", "libopenh264" })
            {
                if (names.Contains(sw) && !list.Contains(sw, StringComparer.Ordinal)) list.Add(sw);
            }
            return list;
        }
        if (!hardware) return Software.Where(names.Contains).ToList();
        var order = os is null ? Preferred : PreferredForPlatform(os);
        return order.Where(names.Contains).ToList();
    }

    /// <summary>The first preferred encoder in <c>ffmpeg -encoders</c>' list, or null. VAAPI is opt-in unless <paramref name="vaapiAvailable"/> is true.</summary>
    public static string? Pick(string encodersOutput, bool vaapiAvailable = false, bool hardware = false) =>
        Candidates(encodersOutput, hardware: hardware).FirstOrDefault(name => vaapiAvailable || name != "h264_vaapi");

    /// <summary>DRM render nodes on Linux, sorted so <c>renderD128</c> is probed before <c>renderD129</c> on dual-GPU machines.</summary>
    public static IReadOnlyList<string> FindVaapiDevices(string driDirectory = "/dev/dri")
    {
        if (!Directory.Exists(driDirectory)) return Array.Empty<string>();
        try
        {
            return Directory.EnumerateFileSystemEntries(driDirectory, "renderD*")
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Arguments for a short test encode (0.2 s black 256×144 to null, matching Maktaba's <c>hwaccel.go:encodes</c>
    /// and <c>channel/config.go:DetectEncoderFor</c>) that verifies a hardware encoder's device and driver actually work.
    /// VideoToolbox is probed with <c>-allow_sw 0 -realtime 1</c> so a Mac without hardware VideoToolbox falls back to <c>libx264</c>,
    /// and Media Foundation with <c>-hw_encoding 1</c>: without it, it is always Microsoft's own software encoder.
    /// </summary>
    public static IReadOnlyList<string> ProbeArguments(string encoder, string? vaapiDevice = null)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        if (encoder == "h264_vaapi") args.AddRange(new[] { "-vaapi_device", vaapiDevice ?? VaapiDevice });
        args.AddRange(new[]
        {
            "-f", "lavfi", "-i", "color=c=black:s=256x144:r=25:d=0.2",
            "-vf", FilterFormat(encoder),
            "-c:v", encoder,
        });
        if (encoder == "h264_videotoolbox") args.AddRange(new[] { "-allow_sw", "0", "-realtime", "1" });
        if (encoder == "h264_mf") args.AddRange(new[] { "-hw_encoding", "1" });
        args.AddRange(new[] { "-f", "null", "-" });
        return args;
    }

    /// <summary>
    /// True when ffmpeg's stderr indicates a transient GPU session-limit refusal rather than missing hardware
    /// (ported from Maktaba <c>streaming/internal/ffmpeg/transcode.go:refusedSession</c>).
    /// </summary>
    public static bool IsRefusedSession(string stderr)
    {
        var lower = stderr.ToLowerInvariant();
        return lower.Contains("openencodesessionex failed", StringComparison.Ordinal)
            && !lower.Contains("unsupported device", StringComparison.Ordinal);
    }

    /// <summary>
    /// True when ffmpeg's stderr clearly points to a corrupt/missing source or full disk rather than an encoder/device failure,
    /// so hardware encoders are not permanently blacklisted for the rest of the session.
    /// </summary>
    public static bool IsSourceOrDiskError(string stderr, string? sourcePath = null)
    {
        var lower = stderr.ToLowerInvariant();
        if (lower.Contains("no space left on device", StringComparison.Ordinal)
            || lower.Contains("disk full", StringComparison.Ordinal)
            || lower.Contains("invalid data found when processing input", StringComparison.Ordinal)
            || lower.Contains("moov atom not found", StringComparison.Ordinal)
            || lower.Contains("input/output error", StringComparison.Ordinal))
        {
            return true;
        }

        // Only treat missing-file / permission errors as source errors when they do not point at a GPU/DRM device or driver library.
        var mentionsHardware = lower.Contains("/dev/dri", StringComparison.Ordinal)
            || lower.Contains("libcuda", StringComparison.Ordinal)
            || lower.Contains("vaapi", StringComparison.Ordinal)
            || lower.Contains("nvenc", StringComparison.Ordinal)
            || lower.Contains("qsv", StringComparison.Ordinal)
            || lower.Contains("amf", StringComparison.Ordinal)
            || lower.Contains("videotoolbox", StringComparison.Ordinal);
        if (mentionsHardware) return false;

        var isFileAccessError = lower.Contains("no such file or directory", StringComparison.Ordinal)
            || lower.Contains("permission denied", StringComparison.Ordinal);
        if (!isFileAccessError) return false;

        return string.IsNullOrEmpty(sourcePath)
            || lower.Contains(sourcePath.ToLowerInvariant(), StringComparison.Ordinal)
            || lower.Contains(Path.GetFileName(sourcePath).ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>The encoder's rate and keyframe options for one output: a keyframe every GOP and never one from a scene cut.</summary>
    public static IEnumerable<string> Options(string encoder, PlannedRung rung, int crf, int keyint, int index)
    {
        string S(string name) => $"-{name}:v:{index}";
        var average = (rung.Maxrate * 6 / 10).ToString(CultureInfo.InvariantCulture);
        var max = rung.Maxrate.ToString(CultureInfo.InvariantCulture);
        var buf = rung.Bufsize.ToString(CultureInfo.InvariantCulture);
        var gop = keyint.ToString(CultureInfo.InvariantCulture);
        // Media Foundation's takes the profile by its number in H.264 only, and refuses the whole encode for a name
        var profile = encoder != "h264_mf" ? rung.Profile : rung.Profile == "high" ? "100" : "77";
        var common = new[] { S("profile"), profile, S("g"), gop };
        var rate = encoder switch
        {
            "libx264" => new[] { S("crf"), crf.ToString(CultureInfo.InvariantCulture), S("maxrate"), max, S("bufsize"), buf, S("preset"), "veryfast", S("sc_threshold"), "0" },
            // The probe uses -allow_sw 0 (hardware-only) so Apple's software VideoToolbox never masks libx264;
            // once hardware VideoToolbox is confirmed, real encodes keep allow_sw 1 to survive transient VT contention.
            "h264_videotoolbox" => new[] { S("b"), average, S("maxrate"), max, S("bufsize"), buf, S("allow_sw"), "1" },
            "h264_nvenc" => new[] { S("rc"), "vbr", S("cq"), crf.ToString(CultureInfo.InvariantCulture), S("b"), average, S("maxrate"), max, S("bufsize"), buf, S("no-scenecut"), "1", S("forced-idr"), "1" },
            "h264_qsv" => new[] { S("b"), average, S("maxrate"), max, S("bufsize"), buf, S("forced_idr"), "1", S("idr_interval"), "0" },
            "h264_amf" => new[] { S("rc"), "vbr_peak", S("b"), average, S("maxrate"), max, S("bufsize"), buf },
            "h264_vaapi" => new[] { S("rc_mode"), "VBR", S("b"), average, S("maxrate"), max, S("bufsize"), buf },
            // Hardware only, as it was probed: it does not fall back by itself, and its software encoder would mask libx264
            "h264_mf" => new[] { S("rate_control"), "pc_vbr", S("b"), average, S("maxrate"), max, S("bufsize"), buf, S("hw_encoding"), "1" },
            _ => new[] { S("b"), average, S("maxrate"), max, S("bufsize"), buf },
        };
        return common.Concat(rate);
    }

    /// <summary>The pixel format the encoder takes from the scaler (the stream it writes is 4:2:0 either way).</summary>
    public static string InputFormat(string encoder) => encoder is "h264_qsv" or "h264_vaapi" or "h264_mf" ? "nv12" : "yuv420p";

    /// <summary>Filter tail after <c>scale</c> for the encoder: VAAPI uploads <c>nv12</c> frames to the hardware surface.</summary>
    public static string FilterFormat(string encoder) => encoder == "h264_vaapi" ? "format=nv12,hwupload" : $"format={InputFormat(encoder)}";
}

/// <summary>Runs ffprobe and ffmpeg.</summary>
public interface IMediaTools
{
    Task<SourceInfo> ProbeAsync(string path, CancellationToken ct);
    /// <summary>The H.264 encoder to use, or null when this ffmpeg has none of the preferred ones.</summary>
    Task<string?> PickEncoderAsync(CancellationToken ct);
    /// <summary>Picks the best working H.264 encoder, skipping any encoders already attempted for the current file.</summary>
    Task<string?> PickEncoderAsync(IReadOnlySet<string>? skipEncoders, CancellationToken ct) => PickEncoderAsync(ct);
    /// <summary>
    /// Marks a hardware encoder unusable for the rest of this session so the next pick falls back.
    /// When <paramref name="transientBusy"/> is true (e.g. NVENC session limit reached, Maktaba <c>refusedSession</c>),
    /// the encoder enters a temporary cooldown without being permanently blacklisted for later files.
    /// </summary>
    void MarkEncoderFailed(string encoder, bool transientBusy = false) { }
    /// <summary>One decode, one progressive MP4 per rung (<paramref name="outputs"/>, in rung order). Progress 0–1.</summary>
    Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, IProgress<double> progress, CancellationToken ct);
    /// <summary>The same, going on from what an encode that was stopped had finished, and keeping what this one finishes.</summary>
    Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, KeptEncode kept, IProgress<double> progress, CancellationToken ct) =>
        EncodeAsync(source, info, rungs, outputs, encoder, settings, progress, ct);
    /// <summary>
    /// Verifies each encoded rung MP4 matches the server's structural prebuilt checks (H.264, yuv420p, rung dimensions,
    /// stereo AAC or absent audio on silent sources, duration within slack, keyframe gaps ≤ GOP×2+0.05) before packaging and uploading.
    /// Throws <see cref="LocalEncodeException"/> with code <c>output_invalid</c> on mismatch so hardware encoders fall back locally.
    /// </summary>
    Task VerifyOutputsAsync(IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, bool expectAudio, CancellationToken ct) => Task.CompletedTask;
    /// <summary>Full local output verification including source duration slack and keyframe-gap checks matching <c>prebuilt.mjs:verifyRenditions</c>.</summary>
    Task VerifyOutputsAsync(IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, SourceInfo source, EncodeLadderSettings settings, CancellationToken ct) =>
        VerifyOutputsAsync(rungs, outputs, source.HasAudio, ct);
    /// <summary>
    /// The first audio track as 16 kHz mono 16-bit WAV, what whisper reads (TA-13): any container and codec ffmpeg
    /// reads, where aun-core's own decoder takes only WAV, MP3, AAC/M4A, FLAC and Vorbis.
    /// </summary>
    Task ExtractAudioAsync(string source, string wavPath, CancellationToken ct);

    /// <summary>
    /// Packages one track of a rung's MP4 as fMP4 HLS, no re-encoding: <c>index.m3u8</c> and one byte-range <c>stream.mp4</c>
    /// (<paramref name="singleFile"/>), else <c>init.mp4</c> and segments, as the server's own encode writes them.
    /// </summary>
    Task PackageHlsAsync(string mp4, string outputDirectory, HlsTrack track, bool singleFile, int segmentSeconds, CancellationToken ct) =>
        throw new LocalEncodeException("package_failed", "This media tool cannot package renditions");
}

/// <summary>What a rendition carries of a rung's MP4.</summary>
public enum HlsTrack
{
    Video,
    Audio,
}

/// <summary>The files of a rendition in the server's single-file layout, as its media container checks them (prebuilt.mjs).</summary>
public static class HlsLayout
{
    public const string Playlist = "index.m3u8";
    public const string SingleFile = "stream.mp4";

    /// <summary>
    /// Why a single-file playlist does not cover its file, or null: the init at 0, then every segment right after the one before,
    /// the last one ending at the file's end.
    /// </summary>
    public static string? ByteRangeProblem(string playlist, long fileBytes)
    {
        long next = 0;
        var ranges = 0;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            long length, offset;
            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var m = Regex.Match(line, "BYTERANGE=\"([0-9]+)@([0-9]+)\"", RegexOptions.CultureInvariant);
                if (!m.Success) return "The init has no byte range";
                if (!line.Contains("URI=\"" + SingleFile + "\"", StringComparison.Ordinal)) return "The init is not in " + SingleFile;
                length = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                offset = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (ranges > 0 || offset != 0) return "The init is not at the start of the file";
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                var m = Regex.Match(line, "^#EXT-X-BYTERANGE:([0-9]+)(?:@([0-9]+))?$", RegexOptions.CultureInvariant);
                if (!m.Success) return "A byte range cannot be read";
                length = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                // Without an offset a range follows the segment before it: the first one has none to follow
                if (!m.Groups[2].Success && ranges < 2) return "The first segment's byte range has no offset";
                offset = m.Groups[2].Success ? long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : next;
            }
            else if (line.Length > 0 && !line.StartsWith('#') && line != SingleFile)
            {
                return "A segment is not in " + SingleFile;
            }
            else continue;
            if (offset != next || length <= 0) return "The byte ranges leave a gap or overlap";
            next = offset + length;
            ranges++;
        }
        if (ranges < 2) return "The playlist has no segments";
        return next == fileBytes ? null : string.Create(CultureInfo.InvariantCulture, $"The byte ranges end at {next} and the file at {fileBytes}");
    }
}

/// <summary>Packages a rung's MP4 into fMP4 HLS cut like the server's encode (aun-core <c>hls_package_mp4</c>).</summary>
public interface IRenditionPackager
{
    Task PackageAsync(string mp4, string outputDirectory, int segmentSeconds, CancellationToken ct);
}

/// <summary>aun-core's packaging: no re-encoding, segments cut on the keyframes the encode placed.</summary>
public sealed class CoreRenditionPackager : IRenditionPackager
{
    public async Task PackageAsync(string mp4, string outputDirectory, int segmentSeconds, CancellationToken ct)
    {
        System.IO.Directory.CreateDirectory(outputDirectory);
        using var cancel = new AlUmmahNow.Core.MediaCancel();
        using var registration = ct.Register(cancel.Cancel);
        try
        {
            await AlUmmahNow.Core.AunCoreMethods.HlsPackageMp4(mp4, outputDirectory, (uint)segmentSeconds, cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new LocalEncodeException("package_failed", "The renditions could not be packaged: " + ex.Message, ex);
        }
        ct.ThrowIfCancellationRequested();
    }
}

/// <summary>ffprobe and ffmpeg from the paths the app found (the FFmpeg settings page, or the system's).</summary>
public sealed partial class FfmpegMediaTools : IMediaTools
{
    private readonly Func<CancellationToken, Task<(string Ffmpeg, string Ffprobe)?>> _locate;
    private readonly TimeProvider _time;
    private readonly string? _osOverride;
    private readonly Func<string?> _preferOverride;
    private readonly Func<IReadOnlyList<string>> _findVaapiDevices;
    // Shared across concurrent EncodeStep workers (up to MaxEncodes = 4); all mutable encoder state is guarded by _stateLock.
    private readonly object _stateLock = new();
    private readonly HashSet<string> _failedEncoders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedVaapiDevices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _busyUntil = new(StringComparer.Ordinal);
    private string? _encoder;
    private string? _vaapiDevice;

    private readonly SourceAccess _source;
    private readonly Func<bool> _hardware;
    // The setting the cached encoder was picked under: turning it on or off picks again
    private bool? _pickedWithHardware;

    /// <summary>How long ffprobe may take to read what a file is (a slow share)</summary>
    internal TimeSpan ProbeLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long ffmpeg may go without getting any further (it moves each MP4's index to its front at the end, which says nothing)</summary>
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long packaging (a stream copy, no encode) may go without getting any further</summary>
    internal TimeSpan PackageStallLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <param name="hardware">
    /// The "Use hardware encoding (experimental)" setting, read at each pick. Off (the default): libx264, then libopenh264,
    /// and no hardware encoder is ever probed. <c>TOOLS_ENCODER</c> overrides it either way.
    /// </param>
    public FfmpegMediaTools(Func<CancellationToken, Task<(string Ffmpeg, string Ffprobe)?>> locate, SourceAccess? source = null, Func<bool>? hardware = null, TimeProvider? time = null)
        : this(locate, time, osOverride: null, preferOverride: null, findVaapiDevices: null, source, hardware)
    {
    }

    internal FfmpegMediaTools(
        Func<CancellationToken, Task<(string Ffmpeg, string Ffprobe)?>> locate,
        TimeProvider? time,
        string? osOverride,
        Func<string?>? preferOverride,
        Func<IReadOnlyList<string>>? findVaapiDevices,
        SourceAccess? source = null,
        Func<bool>? hardware = null)
    {
        _locate = locate;
        _source = source ?? SourceAccess.Default;
        _hardware = hardware ?? (() => false);
        _time = time ?? TimeProvider.System;
        _osOverride = osOverride;
        _preferOverride = preferOverride ?? (() => Environment.GetEnvironmentVariable("TOOLS_ENCODER"));
        _findVaapiDevices = findVaapiDevices ?? (() => H264Encoders.FindVaapiDevices());
    }

    private async Task<(string Ffmpeg, string Ffprobe)> Paths(CancellationToken ct) =>
        await _locate(ct).ConfigureAwait(false) ?? throw new LocalEncodeException("ffmpeg_missing", "ffmpeg was not found on this computer");

    public async Task<SourceInfo> ProbeAsync(string path, CancellationToken ct)
    {
        var (_, ffprobe) = await Paths(ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ProbeLimit);
        int code;
        string output, error;
        try
        {
            (code, output, error) = await RunAsync(ffprobe, new[] { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", path }, null, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw await StalledAsync(path, "ffprobe", ProbeLimit, "probe_failed", ct).ConfigureAwait(false);
        }
        // Also when it ended well: what it could not read is not what the file lacks
        if (await SourceStoppedAsync(path, error, code, ct).ConfigureAwait(false) is { } stopped) throw stopped;
        // It says so itself: what it was given is no media file, or not a whole one. Anything else it ends with says nothing of the file
        if (code != 0) throw new LocalEncodeException(code == 1 && NoMedia.IsMatch(error) ? "no_media" : "probe_failed", "ffprobe could not read the file: " + Why(error, path)) { ExitCode = code };
        return ParseProbe(output);
    }

    private async Task<LocalEncodeException> StalledAsync(string source, string tool, TimeSpan limit, string code, CancellationToken ct) =>
        new(await _source.IsNetworkAsync(source, ct).ConfigureAwait(false) ? "source_read" : code,
            string.Create(CultureInfo.InvariantCulture, $"{tool} got no further for {limit.TotalMinutes:0.##} minutes")) { TimedOut = true };

    /// <summary>ffprobe's JSON: the first video stream's size, rotation and frame rate, whether there is sound, the duration.</summary>
    public static SourceInfo ParseProbe(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new LocalEncodeException("probe_failed", "ffprobe answered something the app cannot read", ex);
        }
        var streams = root?["streams"]?.AsArray() ?? new JsonArray();
        var video = streams.FirstOrDefault(s => s?["codec_type"]?.GetValue<string>() == "video" && s?["disposition"]?["attached_pic"]?.GetValue<int>() != 1);
        if (video is null)
        {
            throw streams.Any(s => s?["codec_type"]?.GetValue<string>() == "audio")
                ? new LocalEncodeException("no_video", "The file has sound and no video track")
                : new LocalEncodeException("no_media", "The file has neither a video nor a sound track");
        }
        var rotation = 0;
        foreach (var side in video["side_data_list"]?.AsArray() ?? new JsonArray())
        {
            if (side?["rotation"] is JsonNode r) rotation = (int)Math.Round(Number(r));
        }
        if (rotation == 0 && video["tags"]?["rotate"] is JsonNode rotate) rotation = (int)Math.Round(Number(rotate));
        var fps = Rate(video["avg_frame_rate"]?.GetValue<string>());
        if (fps <= 0) fps = Rate(video["r_frame_rate"]?.GetValue<string>());
        var duration = root?["format"]?["duration"] is JsonNode d ? Number(d) : video["duration"] is JsonNode vd ? Number(vd) : 0;
        var sound = streams.FirstOrDefault(s => s?["codec_type"]?.GetValue<string>() == "audio");
        return new SourceInfo(
            (int)Number(video["width"]),
            (int)Number(video["height"]),
            rotation,
            fps,
            sound is not null,
            duration,
            Length(video),
            sound is null ? 0 : Length(sound))
        {
            Colour = SourceColour.Of(video),
            Format = Text(root?["format"]?["format_name"]),
            Video = Text(video["codec_name"]) is { Length: > 0 } codec ? new VideoTrack((int)Number(video["index"]), codec, Text(video["profile"]), Text(video["pix_fmt"])) : null,
        };
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>A stream's own length; Matroska keeps where it ends in a tag ("00:00:10.023000000").</summary>
    private static double Length(JsonNode stream)
    {
        if (Number(stream["duration"]) is > 0 and var seconds) return seconds;
        var tag = stream["tags"]?.AsObject().FirstOrDefault(t => t.Key.Equals("DURATION", StringComparison.OrdinalIgnoreCase)).Value;
        var parts = (tag is JsonValue value && value.TryGetValue<string>(out var text) ? text : "").Split(':');
        if (parts.Length != 3) return 0;
        var numbers = parts.Select(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
        if (numbers.Any(n => n < 0)) return 0;
        return Math.Max(0, (numbers[0] * 3600) + (numbers[1] * 60) + numbers[2] - Math.Max(0, Number(stream["start_time"])));
    }

    public Task<string?> PickEncoderAsync(CancellationToken ct) => PickEncoderAsync(null, ct);

    public async Task<string?> PickEncoderAsync(IReadOnlySet<string>? skipEncoders, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var hardware = _hardware();
        HashSet<string> failedSnapshot;
        HashSet<string> failedVaapiSnapshot;
        HashSet<string> transientSkip;

        lock (_stateLock)
        {
            foreach (var expired in _busyUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            {
                _busyUntil.Remove(expired);
            }
            // "Use hardware encoding" was turned on or off since the last pick
            if (_pickedWithHardware != hardware) _encoder = null;

            if (_encoder is not null
                && !_failedEncoders.Contains(_encoder)
                && !_busyUntil.ContainsKey(_encoder)
                && (skipEncoders is null || !skipEncoders.Contains(_encoder)))
            {
                return _encoder;
            }

            failedSnapshot = new HashSet<string>(_failedEncoders, StringComparer.Ordinal);
            failedVaapiSnapshot = new HashSet<string>(_failedVaapiDevices, StringComparer.Ordinal);
            transientSkip = new HashSet<string>(_busyUntil.Keys, StringComparer.Ordinal);
        }

        if (skipEncoders is not null) transientSkip.UnionWith(skipEncoders);

        var (ffmpeg, _) = await Paths(ct).ConfigureAwait(false);
        var (_, output, _) = await RunAsync(ffmpeg, new[] { "-hide_banner", "-encoders" }, null, ct).ConfigureAwait(false);
        var os = _osOverride ?? H264Encoders.CurrentOs();
        var prefer = _preferOverride();
        var candidates = H264Encoders.Candidates(output, os, prefer, hardware);
        // Off (the default): software only, and no render node is even looked for
        var vaapiDevices = os == "linux" && candidates.Contains("h264_vaapi")
            ? _findVaapiDevices().Where(d => !failedVaapiSnapshot.Contains(d)).ToList()
            : (IReadOnlyList<string>)Array.Empty<string>();

        var sawBusyOrSkipped = false;
        var (encoder, device) = await SelectWorkingEncoderAsync(
            candidates,
            failedSnapshot,
            transientSkip,
            vaapiDevices,
            async (candidate, vaapiDevice, token) =>
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                probeCts.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var (code, _, err) = await RunAsync(ffmpeg, H264Encoders.ProbeArguments(candidate, vaapiDevice), null, probeCts.Token).ConfigureAwait(false);
                    if (code == 0) return (true, false);
                    if (H264Encoders.IsRefusedSession(err))
                    {
                        lock (_stateLock)
                        {
                            _busyUntil[candidate] = _time.GetUtcNow() + H264Encoders.BusyCooldown;
                        }
                        sawBusyOrSkipped = true;
                        return (false, true);
                    }
                    return (false, false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return (false, false);
                }
            },
            onTransientSkip: () => sawBusyOrSkipped = true,
            ct).ConfigureAwait(false);

        lock (_stateLock)
        {
            _vaapiDevice = device;
            _pickedWithHardware = hardware;
            // Never permanently cache a lower-priority/software fallback while a higher-priority GPU was only skipped
            // for this file or transiently busy (mirrors Maktaba's non-sticky busy fallback).
            var stillUsable = encoder is not null && !_failedEncoders.Contains(encoder) && !_busyUntil.ContainsKey(encoder);
            _encoder = sawBusyOrSkipped || !stillUsable ? null : encoder;
        }
        return encoder;
    }

    public void MarkEncoderFailed(string encoder, bool transientBusy = false)
    {
        string? failedVaapiDevice = null;
        lock (_stateLock)
        {
            if (transientBusy)
            {
                _busyUntil[encoder] = _time.GetUtcNow() + H264Encoders.BusyCooldown;
            }
            else if (encoder == "h264_vaapi" && _vaapiDevice is not null)
            {
                failedVaapiDevice = _vaapiDevice;
                _failedVaapiDevices.Add(failedVaapiDevice);
            }
            else
            {
                _failedEncoders.Add(encoder);
            }

            if (string.Equals(_encoder, encoder, StringComparison.Ordinal))
            {
                _encoder = null;
                if (encoder == "h264_vaapi") _vaapiDevice = null;
            }
        }

        if (failedVaapiDevice is not null)
        {
            var allDevices = _findVaapiDevices();
            lock (_stateLock)
            {
                if (!allDevices.Any(d => !_failedVaapiDevices.Contains(d)))
                {
                    _failedEncoders.Add(encoder);
                }
            }
        }
    }

    public Task VerifyOutputsAsync(IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, bool expectAudio, CancellationToken ct) =>
        VerifyOutputsCoreAsync(rungs, outputs, new SourceInfo(0, 0, 0, 0, expectAudio, 0), settings: null, ct);

    public Task VerifyOutputsAsync(IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, SourceInfo source, EncodeLadderSettings settings, CancellationToken ct) =>
        VerifyOutputsCoreAsync(rungs, outputs, source, settings, ct);

    private async Task VerifyOutputsCoreAsync(IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, SourceInfo source, EncodeLadderSettings? settings, CancellationToken ct)
    {
        var (_, ffprobe) = await Paths(ct).ConfigureAwait(false);
        for (var i = 0; i < rungs.Count; i++)
        {
            var (code, output, error) = await RunAsync(ffprobe, new[] { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", outputs[i] }, null, ct).ConfigureAwait(false);
            if (code != 0) throw new LocalEncodeException("output_invalid", $"ffprobe could not verify {rungs[i].Name}: " + Why(error, outputs[i]));
            // The rung carries the sound unless it shares the top rung's (the single-file layout)
            VerifyEncodedRungJson(output, rungs[i], source.HasAudio && rungs[i].Audio > 0, source.Seconds);

            if (settings is not null)
            {
                var (kfCode, kfOutput, kfError) = await RunAsync(ffprobe, new[]
                {
                    "-v", "error",
                    "-select_streams", "v:0",
                    "-skip_frame", "nokey",
                    "-show_entries", "frame=pts_time,best_effort_timestamp_time",
                    "-print_format", "json",
                    outputs[i]
                }, null, ct).ConfigureAwait(false);
                if (kfCode != 0) throw new LocalEncodeException("output_invalid", $"ffprobe could not read keyframes for {rungs[i].Name}: " + Why(kfError, outputs[i]));
                VerifyKeyframesJson(kfOutput, rungs[i], settings.GopSeconds, source.Seconds);
            }
        }
    }

    /// <summary>
    /// Verifies an encoded rung's <c>ffprobe</c> JSON against <c>apps/media/container/prebuilt.mjs:verifyRenditions</c>
    /// (H.264 video, <c>yuv420p</c> 4:2:0 pixel format, matching dimensions, positive duration within source slack,
    /// stereo AAC when expected, and no audio stream on silent sources).
    /// </summary>
    public static void VerifyEncodedRungJson(string json, PlannedRung rung, bool expectAudio, double sourceDurationSeconds = 0)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new LocalEncodeException("output_invalid", $"ffprobe returned unreadable JSON for {rung.Name}", ex);
        }
        var streams = root?["streams"]?.AsArray() ?? new JsonArray();
        var video = streams.FirstOrDefault(s => s?["codec_type"]?.GetValue<string>() == "video" && s?["disposition"]?["attached_pic"]?.GetValue<int>() != 1);
        if (video is null) throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} has no video stream");
        var codec = video["codec_name"]?.GetValue<string>();
        if (!string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase))
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} uses codec '{codec}', expected h264");
        var pixFmt = video["pix_fmt"]?.GetValue<string>();
        if (!string.Equals(pixFmt, "yuv420p", StringComparison.OrdinalIgnoreCase))
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} uses pixel format '{pixFmt}', expected yuv420p");
        var w = (int)Number(video["width"]);
        var h = (int)Number(video["height"]);
        if (w != rung.Width || h != rung.Height)
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} is {w}x{h}, expected {rung.Width}x{rung.Height}");
        var duration = root?["format"]?["duration"] is JsonNode d ? Number(d) : video["duration"] is JsonNode vd ? Number(vd) : 0;
        if (duration <= 0)
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} has zero duration");
        if (sourceDurationSeconds > 0)
        {
            var slack = Math.Max(1.0, sourceDurationSeconds * 0.01);
            if (Math.Abs(duration - sourceDurationSeconds) > slack)
                throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} duration {duration:0.##}s differs from source {sourceDurationSeconds:0.##}s beyond {slack:0.##}s slack");
        }
        var audio = streams.FirstOrDefault(s => s?["codec_type"]?.GetValue<string>() == "audio");
        if (expectAudio)
        {
            var audioCodec = audio?["codec_name"]?.GetValue<string>();
            var channels = (int)Number(audio?["channels"]);
            if (!string.Equals(audioCodec, "aac", StringComparison.OrdinalIgnoreCase) || channels != 2)
                throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} has audio '{audioCodec ?? "none"}' ({channels}ch), expected stereo aac");
        }
        else if (audio is not null)
        {
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} has an unexpected audio stream for a silent source");
        }
    }

    /// <summary>
    /// Verifies keyframe intervals from <c>ffprobe -skip_frame nokey</c> JSON stay within
    /// <c>GOP_SECONDS * 2 + 0.05</c>, matching <c>apps/media/container/prebuilt.mjs:verifyRenditions</c>.
    /// </summary>
    public static void VerifyKeyframesJson(string json, PlannedRung rung, int gopSeconds, double sourceDurationSeconds = 0)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new LocalEncodeException("output_invalid", $"ffprobe returned unreadable keyframe JSON for {rung.Name}", ex);
        }
        var frames = root?["frames"]?.AsArray() ?? new JsonArray();
        var times = new List<double>(frames.Count);
        foreach (var frame in frames)
        {
            if (frame is null) continue;
            var node = frame["pts_time"] ?? frame["best_effort_timestamp_time"];
            if (node is not null) times.Add(Number(node));
        }
        times.Sort();
        var maxGapAllowed = gopSeconds * 2 + 0.05;
        if (sourceDurationSeconds > maxGapAllowed && times.Count <= 1)
        {
            throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} has too few keyframes ({times.Count}) for {sourceDurationSeconds:0.##}s duration");
        }
        for (var i = 1; i < times.Count; i++)
        {
            var gap = times[i] - times[i - 1];
            if (gap > maxGapAllowed)
            {
                throw new LocalEncodeException("output_invalid", $"Encoded {rung.Name} keyframe gap {gap:0.##}s exceeds {maxGapAllowed:0.##}s");
            }
        }
    }

    /// <summary>
    /// Verifies packaged HLS segment lengths, total duration slack, and peak segment bitrate against
    /// <c>apps/media/container/prebuilt.mjs:verifyRenditions</c> (<c>SEGMENT_SLACK_SECONDS = 1</c>, <c>PEAK_FACTOR = 1.5</c>).
    /// </summary>
    public static void VerifyPackagedRung(string rungDirectory, PlannedRung rung, SourceInfo source, EncodeLadderSettings settings)
    {
        var playlistPath = Path.Combine(rungDirectory, "index.m3u8");
        if (!File.Exists(playlistPath))
            throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} is missing index.m3u8");

        var lines = File.ReadAllLines(playlistPath);
        double? pendingSeconds = null;
        long? pendingBytes = null;
        // A segment's bytes: its own file, or its range of the single file (#EXT-X-BYTERANGE)
        var segments = new List<(string File, double Seconds, long? Bytes)>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line[8..].TrimEnd(',');
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) || secs <= 0)
                    throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} has invalid EXTINF '{line}'");
                pendingSeconds = secs;
                continue;
            }
            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                var length = line["#EXT-X-BYTERANGE:".Length..].Split('@')[0];
                if (!long.TryParse(length, NumberStyles.Integer, CultureInfo.InvariantCulture, out var range) || range <= 0)
                    throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} has invalid BYTERANGE '{line}'");
                pendingBytes = range;
                continue;
            }
            if (line.StartsWith('#')) continue;
            if (pendingSeconds is { } s)
            {
                segments.Add((line, s, pendingBytes));
                pendingSeconds = null;
                pendingBytes = null;
            }
        }

        if (segments.Count == 0)
            throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} playlist has no segments");

        const double segmentSlackSeconds = 1.0;
        const double peakFactor = 1.5;
        var maxSegSeconds = settings.SegmentSeconds + segmentSlackSeconds;
        // Match apps/media/container/prebuilt.mjs:verifyRenditions (always adds rung.Audio to the budget).
        var maxPeakBitrate = (rung.Maxrate + rung.Audio) * peakFactor;
        var totalSeconds = 0.0;

        foreach (var (file, seconds, range) in segments)
        {
            if (seconds > maxSegSeconds)
                throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} segment {file} is {seconds:0.##}s, exceeding {maxSegSeconds:0.##}s");
            var fullPath = Path.Combine(rungDirectory, file);
            if (!File.Exists(fullPath))
                throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} segment {file} is missing");
            var bytes = range ?? new FileInfo(fullPath).Length;
            if (bytes <= 0)
                throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} segment {file} is empty");
            var bitrate = (bytes * 8.0) / seconds;
            if (bitrate > maxPeakBitrate)
                throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} peak segment bitrate {bitrate:0} bps exceeds {maxPeakBitrate:0} bps");
            totalSeconds += seconds;
        }

        if (source.Seconds > 0)
        {
            var slack = Math.Max(1.0, source.Seconds * 0.01);
            if (Math.Abs(totalSeconds - source.Seconds) > slack)
                throw new LocalEncodeException("output_invalid", $"Packaged {rung.Name} duration {totalSeconds:0.##}s differs from source {source.Seconds:0.##}s beyond {slack:0.##}s slack");
        }
    }

    /// <summary>
    /// Walks preferred encoder candidates in priority order, probing hardware encoders with a 0.2 s test encode
    /// (trying each Linux DRM render node for VAAPI) so missing drivers/GPUs fall cleanly down to the next working encoder.
    /// </summary>
    internal static Task<(string? Encoder, string? VaapiDevice)> SelectWorkingEncoderAsync(
        IReadOnlyList<string> candidates,
        IReadOnlySet<string> failedEncoders,
        IReadOnlyList<string> vaapiDevices,
        Func<string, string?, CancellationToken, Task<bool>> probeAsync,
        CancellationToken ct) =>
        SelectWorkingEncoderAsync(
            candidates,
            failedEncoders,
            transientSkippedEncoders: new HashSet<string>(StringComparer.Ordinal),
            vaapiDevices,
            async (enc, dev, token) => (await probeAsync(enc, dev, token).ConfigureAwait(false), false),
            onTransientSkip: null,
            ct);

    internal static async Task<(string? Encoder, string? VaapiDevice)> SelectWorkingEncoderAsync(
        IReadOnlyList<string> candidates,
        IReadOnlySet<string> failedEncoders,
        IReadOnlySet<string> transientSkippedEncoders,
        IReadOnlyList<string> vaapiDevices,
        Func<string, string?, CancellationToken, Task<(bool Ok, bool Busy)>> probeAsync,
        Action? onTransientSkip,
        CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            if (failedEncoders.Contains(candidate)) continue;
            if (transientSkippedEncoders.Contains(candidate))
            {
                onTransientSkip?.Invoke();
                continue;
            }
            if (!H264Encoders.IsHardware(candidate)) return (candidate, null);
            if (candidate == "h264_vaapi")
            {
                foreach (var device in vaapiDevices)
                {
                    var (ok, busy) = await probeAsync(candidate, device, ct).ConfigureAwait(false);
                    if (ok) return (candidate, device);
                    if (busy) onTransientSkip?.Invoke();
                }
                continue;
            }
            var (probeOk, probeBusy) = await probeAsync(candidate, null, ct).ConfigureAwait(false);
            if (probeOk) return (candidate, null);
            if (probeBusy) onTransientSkip?.Invoke();
        }
        return (null, null);
    }

    public async Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, IProgress<double> progress, CancellationToken ct)
    {
        var (ffmpeg, _) = await Paths(ct).ConfigureAwait(false);
        string? vaapiDevice;
        lock (_stateLock)
        {
            vaapiDevice = _vaapiDevice;
        }
        var args = Arguments(source, info, rungs, outputs, encoder, settings, vaapiDevice);
        string? folder = null;
        if (SdrPlan.For(info.Colour) is { IsHdr: true } hdr)
        {
            // ffmpeg reads the table by its bare name, from the folder it runs in
            folder = Path.GetDirectoryName(Path.GetFullPath(outputs[0]))!;
            await File.WriteAllBytesAsync(Path.Combine(folder, HdrCubes.FileName), HdrCubes.For(hdr, settings), ct).ConfigureAwait(false);
        }
        var duration = info.Seconds;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallLimit);
        long furthest = 0;
        void OnLine(string line)
        {
            // -progress pipe:1 writes "out_time_us=12345678" lines, also while it waits
            if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)) return;
            if (us > furthest)
            {
                furthest = us;
                stall.CancelAfter(StallLimit);
            }
            if (duration > 0) progress.Report(Math.Clamp(us / 1_000_000.0 / duration, 0, 1));
        }
        int code;
        string error;
        try
        {
            (code, _, error) = await RunAsync(ffmpeg, args, OnLine, stall.Token, folder).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw await StalledAsync(source, "ffmpeg", StallLimit, "ffmpeg_failed", ct).ConfigureAwait(false);
        }
        finally
        {
            if (folder is not null) File.Delete(Path.Combine(folder, HdrCubes.FileName));
        }
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () => IsWholeAsync(info, rungs, outputs, ct), ct).ConfigureAwait(false);
    }

    /// <summary>What went wrong in an encode that has ended, if anything did.</summary>
    /// <param name="whole">Whether what was made is as long as the file</param>
    private async Task ThrowIfStoppedAsync(string ffmpeg, string source, SourceInfo info, string encoder, int code, string error, Func<Task<bool>> whole, CancellationToken ct)
    {
        var network = await _source.IsNetworkAsync(source, ct).ConfigureAwait(false);
        // It ends well all the same, with what it had: whether it read the file to its end is in what it made. The same words come
        // from a file whose last bytes make no sense
        if (StoppedLine(source, error, network) is { } line && (code != 0 || !await whole().ConfigureAwait(false))) throw Stopped(line, source, code);
        // A GPU that has no session free now (NVENC's limit): another encoder here, and this one again in a while
        var busy = code != 0 && H264Encoders.IsHardware(encoder) && H264Encoders.IsRefusedSession(error);
        if (code == 0) return;
        var details = await DetailsAsync(ffmpeg, source, info, encoder, error).ConfigureAwait(false);
        // By its own measure: more of the pictures failed than not
        if (Lines(error).LastOrDefault(l => l.Contains("Decode error rate", StringComparison.Ordinal) && IsError(l)) is { } most)
        {
            throw Damaged(Shown(most, source), code, details);
        }
        throw new LocalEncodeException(busy ? "gpu_busy" : "ffmpeg_failed", $"ffmpeg stopped ({encoder}, {code.ToString(CultureInfo.InvariantCulture)}): " + Why(error, source))
        {
            ExitCode = code,
            DecoderStopped = DecoderBug.IsMatch(error),
            NotOffered = info.Decoding != SourceDecoding.Default && NoSuchDecoding.IsMatch(error),
            Details = details,
        };
    }

    internal static LocalEncodeException Damaged(string why, int? code, IReadOnlyDictionary<string, string> details, Exception? inner = null) =>
        new("source_damaged", "The file's video is damaged and could not be decoded here: " + why, inner) { ExitCode = code, Details = details };

    /// <summary>ffmpeg's decoder thread ending with AVERROR_BUG. The exit code is no sign of it: outside Windows it is cut to a byte.</summary>
    private static readonly Regex DecoderBug = new(@"A decoder returned an unexpected error code|\[dec:[^\]\n]*\][^\n]*-558323010", RegexOptions.CultureInvariant);

    private static readonly Regex NoSuchDecoding = new("(cannot be applied to input|Unknown decoder)", RegexOptions.CultureInvariant);

    private static readonly Regex Address = new(" @ (0x)?[0-9a-fA-F]+", RegexOptions.CultureInvariant);

    /// <summary>What every failure ends with, whatever it was.</summary>
    private static readonly Regex Closing = new("(Task finished with error code|Terminating thread with return code|Conversion failed)", RegexOptions.CultureInvariant);

    /// <summary>The Errors page keeps this much of a value, and 12 values</summary>
    private const int DetailLength = 200;
    private const int LogDetails = 3;

    private static async Task<IReadOnlyDictionary<string, string>> DetailsAsync(string ffmpeg, string source, SourceInfo info, string encoder, string error)
    {
        var details = new Dictionary<string, string>();
        void Add(string key, string value)
        {
            if (value.Length > 0) details[key] = value.Length > DetailLength ? value[..DetailLength] : value;
        }
        Add("ffmpeg", await VersionAsync(ffmpeg).ConfigureAwait(false));
        var size = string.Create(CultureInfo.InvariantCulture, $"{info.Width}x{info.Height}");
        Add("source", string.Join(", ", new[] { info.Video?.Codec, info.Video?.Profile, info.Video?.PixelFormat, size }.Where(s => !string.IsNullOrEmpty(s))));
        // No hardware decoding is ever asked for (Arguments)
        Add("decoder", info.Decoding switch
        {
            SourceDecoding.SplitFrames => $"{info.Video?.Codec}, frames split",
            SourceDecoding.Libvpx => "libvpx-vp9",
            _ => info.Video?.Codec is { Length: > 0 } codec ? codec : "default",
        } + "; hardware decoding off");
        Add("encoder", encoder);
        var log = LogTail(error, source);
        for (var i = 0; i < log.Count; i++) Add("log" + (i + 1).ToString(CultureInfo.InvariantCulture), log[i]);
        return details;
    }

    /// <summary>ffmpeg's last lines, each once, in as many values as the report has room for: without addresses, names and paths.</summary>
    private static IReadOnlyList<string> LogTail(string error, string source)
    {
        var name = Path.GetFileName(source);
        var lines = Lines(error).Where(l => !Closing.IsMatch(l))
            .Select(l => Address.Replace(Level.Replace(l, "", 1), "").Replace(source, "file", StringComparison.Ordinal).Replace(name, "file", StringComparison.Ordinal))
            .Reverse().Distinct().Take(20)
            .Select(l => LocalPaths.Clean(l, "…"));
        // From the last one back, whole lines while they fit
        var parts = new List<string>();
        foreach (var line in lines)
        {
            var shown = line.Length > DetailLength ? line[..DetailLength] : line;
            if (parts.Count > 0 && shown.Length + 3 + parts[^1].Length <= DetailLength) parts[^1] = shown + " | " + parts[^1];
            else if (parts.Count < LogDetails) parts.Add(shown);
            else break;
        }
        parts.Reverse();
        return parts;
    }

    private static async Task<string> VersionAsync(string ffmpeg)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var (_, output, _) = await RunAsync(ffmpeg, new[] { "-version" }, null, limit.Token).ConfigureAwait(false);
            var said = Regex.Match(output, @"^ffmpeg version (\S+)", RegexOptions.CultureInvariant);
            return said.Success ? said.Groups[1].Value : "";
        }
        catch (Exception ex) when (ex is OperationCanceledException or LocalEncodeException)
        {
            // The report goes without it
            return "";
        }
    }

    /// <summary>Nothing is missing of any rung.</summary>
    private async Task<bool> IsWholeAsync(SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, CancellationToken ct)
    {
        if (info.Seconds <= 0) return false;
        try
        {
            for (var i = 0; i < outputs.Count; i++)
            {
                // Sound where the rung was to carry it (an output without its rung is held to the source's)
                var sound = i >= rungs.Count || rungs[i].Audio > 0;
                if (info.Missing(await ProbeAsync(outputs[i], ct).ConfigureAwait(false), sound) is not null) return false;
            }
            return true;
        }
        catch (LocalEncodeException)
        {
            // Not even a file
            return false;
        }
    }

    /// <summary>
    /// One decode split to every rung, scaled with bicubic to the rung's size, a keyframe every GOP from the start
    /// (as the server's <c>-force_key_frames</c>), AAC stereo at the rung's rate when there is sound and the rung carries it
    /// (in the single-file layout only the top rung does, at the shared audio's rate: <see cref="EncodeStep.SharedAudioRungs"/>).
    /// </summary>
    public static IReadOnlyList<string> Arguments(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, string? vaapiDevice = null)
    {
        var format = H264Encoders.InputFormat(encoder);
        // A hardware surface takes the frames once they are SDR BT.709 and tagged
        var upload = encoder == "h264_vaapi" ? ",hwupload" : "";
        // Every rung is SDR BT.709 and says so, whatever the source (Colour.cs)
        var sdr = rungs.Count == 0 ? "" : SdrPlan.For(info.Colour).Filters(rungs[^1].Width, rungs[^1].Height, HdrCubes.FileName);
        var split = $"[0:v]{sdr}{(sdr.Length > 0 ? "," : "")}split={rungs.Count}" + string.Concat(rungs.Select((_, i) => $"[v{i}]"));
        var scales = rungs.Select((r, i) => $"[v{i}]scale=w={r.Width}:h={r.Height}:flags=bicubic,format={format},{SdrPlan.End}{upload}[v{i}o]");
        // Its warnings and errors, each with its level: the encoders' closing figures are no reason for anything
        var args = new List<string> { "-hide_banner", "-loglevel", "level+warning", "-nostdin", "-y" };
        if (encoder == "h264_vaapi") args.AddRange(new[] { "-vaapi_device", vaapiDevice ?? H264Encoders.VaapiDevice });
        if (info is { Decoding: not SourceDecoding.Default, Video: { } track })
        {
            var stream = track.Index.ToString(CultureInfo.InvariantCulture);
            args.AddRange(info.Decoding == SourceDecoding.SplitFrames ? new[] { "-bsf:" + stream, "vp9_superframe_split" } : new[] { "-c:" + stream, "libvpx-vp9" });
        }
        args.AddRange(new[] { "-i", source, "-filter_complex", string.Join(";", new[] { split }.Concat(scales)) });
        var fps = EncodeLadder.CappedFps(info, settings);
        var outFps = fps ?? (info.Fps > 0 ? info.Fps : 30);
        var keyint = Math.Max(1, (int)Math.Round(outFps * settings.GopSeconds));
        var gop = settings.GopSeconds.ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < rungs.Count; i++)
        {
            var r = rungs[i];
            args.AddRange(new[] { "-map", $"[v{i}o]" });
            var sound = info.HasAudio && r.Audio > 0;
            if (sound) args.AddRange(new[] { "-map", "0:a:0" });
            args.AddRange(new[] { "-c:v:0", encoder });
            args.AddRange(new[] { "-color_range:v:0", "tv", "-colorspace:v:0", "bt709", "-color_trc:v:0", "bt709", "-color_primaries:v:0", "bt709" });
            args.AddRange(H264Encoders.Options(encoder, r, settings.Video.Crf, keyint, 0));
            if (fps is { } f) args.AddRange(new[] { "-r:v:0", f.ToString(CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-force_key_frames:v:0", $"expr:gte(t,n_forced*{gop})" });
            if (sound) args.AddRange(new[] { "-c:a:0", "aac", "-b:a:0", r.Audio.ToString(CultureInfo.InvariantCulture), "-ac:a:0", "2" });
            args.AddRange(new[] { "-movflags", "+faststart", outputs[i] });
        }
        args.AddRange(new[] { "-progress", "pipe:1", "-nostats" });
        return args;
    }

    private static double Number(JsonNode? node) => node switch
    {
        null => 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
        _ => 0,
    };

    private static double Rate(string? fraction)
    {
        if (string.IsNullOrEmpty(fraction)) return 0;
        var parts = fraction.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) return n / d;
        return double.TryParse(fraction, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    /// <summary>
    /// ffmpeg's own words for a read that failed half way. It ends well all the same (exit code 0, a short output), so its
    /// messages count; Windows' network errors reach it as "Invalid argument", which is no read error on a local disk.
    /// </summary>
    private static readonly Regex ReadError = new(
        @"(Input/output error|Stale (NFS )?file handle|timed out|Host is down|No route to host|Network is (down|unreachable)|Socket is not connected|No such device|Device not configured|Unknown error)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NetworkReadError = new("(Invalid argument|Bad file descriptor|Permission denied)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NoMedia = new("(Invalid data found when processing input|moov atom not found|EBML header parsing failed)", RegexOptions.CultureInvariant);

    internal static bool IsReading(string line) => Reading.IsMatch(line);

    internal static bool IsError(string line) => line.Contains("[error]", StringComparison.Ordinal) || line.Contains("[fatal]", StringComparison.Ordinal) || line.Contains("[panic]", StringComparison.Ordinal);

    /// <summary>The lines that are about reading the source, not about an output.</summary>
    private static readonly Regex Reading = new("(Error during demuxing|Error reading|Error opening input|Error retrieving a packet)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static bool SourceStopped(string source, string error, bool network) => StoppedLine(source, error, network) is not null;

    /// <summary>The line that says the source could not be read.</summary>
    internal static string? StoppedLine(string source, string error, bool network) => Lines(error).FirstOrDefault(line =>
        (Reading.IsMatch(line) || line.Contains(source + ":", StringComparison.Ordinal)) && (ReadError.IsMatch(line) || (network && NetworkReadError.IsMatch(line))));

    private async Task<LocalEncodeException?> SourceStoppedAsync(string source, string error, int code, CancellationToken ct)
    {
        var network = await _source.IsNetworkAsync(source, ct).ConfigureAwait(false);
        // On a local disk only a run that failed is one that could not read
        return (network || code != 0) && StoppedLine(source, error, network) is { } line ? Stopped(line, source, code) : null;
    }

    private static LocalEncodeException Stopped(string line, string source, int code) =>
        new("source_read", $"ffmpeg could not read the file to its end ({code.ToString(CultureInfo.InvariantCulture)}): " + Shown(line, source)) { ExitCode = code };

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static readonly Regex Level = new(@"\[(panic|fatal|error|warning|info|verbose|debug)\] ?", RegexOptions.CultureInvariant);

    /// <summary>
    /// Why ffmpeg failed: its last error line but for what it says after every failure; else its last line. (The encoders' closing
    /// figures come last of all, also when everything went well.)
    /// </summary>
    internal static string Why(string text, string source)
    {
        var lines = Lines(text);
        var said = lines.LastOrDefault(l => IsError(l) && !l.Contains("Conversion failed", StringComparison.Ordinal))
            ?? lines.LastOrDefault() ?? "";
        return Shown(said, source);
    }

    /// <summary>A line of ffmpeg's, without its level and with the file's name in place of its path (it may be reported).</summary>
    private static string Shown(string line, string source)
    {
        line = Level.Replace(line, "", 1).Replace(source, Path.GetFileName(source), StringComparison.Ordinal);
        return line.Length > 300 ? line[..300] : line;
    }

    public async Task PackageHlsAsync(string mp4, string outputDirectory, HlsTrack track, bool singleFile, int segmentSeconds, CancellationToken ct)
    {
        var (ffmpeg, _) = await Paths(ct).ConfigureAwait(false);
        Directory.CreateDirectory(outputDirectory);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(PackageStallLimit);
        long furthest = 0;
        void OnLine(string line)
        {
            if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) || us <= furthest) return;
            furthest = us;
            stall.CancelAfter(PackageStallLimit);
        }
        int code;
        string error;
        try
        {
            (code, _, error) = await RunAsync(ffmpeg, PackageArguments(mp4, outputDirectory, track, singleFile, segmentSeconds), OnLine, stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LocalEncodeException("package_failed", string.Create(CultureInfo.InvariantCulture, $"ffmpeg packaged nothing more for {PackageStallLimit.TotalMinutes:0} minutes"));
        }
        if (code != 0) throw new LocalEncodeException("package_failed", "ffmpeg could not package the renditions: " + Why(error, mp4)) { ExitCode = code };
        if (!singleFile) return;
        var file = new FileInfo(Path.Combine(outputDirectory, HlsLayout.SingleFile));
        var playlist = Path.Combine(outputDirectory, HlsLayout.Playlist);
        if (!file.Exists || !File.Exists(playlist)) throw new LocalEncodeException("package_failed", "ffmpeg wrote no single-file rendition");
        // The server refuses byte ranges that leave part of the file out; better known here
        if (HlsLayout.ByteRangeProblem(await File.ReadAllTextAsync(playlist, ct).ConfigureAwait(false), file.Length) is { } problem)
        {
            throw new LocalEncodeException("package_failed", "The packaged rendition is not whole: " + problem);
        }
    }

    /// <summary>
    /// Stream copy of one track into fMP4 HLS, cut on the keyframes the encode placed: one byte-range <c>stream.mp4</c>, or
    /// <c>init.mp4</c> and <c>seg_00000.m4s</c>… as the server's encode writes them (apps/media/container/ladder.mjs).
    /// </summary>
    public static IReadOnlyList<string> PackageArguments(string mp4, string outputDirectory, HlsTrack track, bool singleFile, int segmentSeconds)
    {
        var args = new List<string>
        {
            "-nostdin", "-y", "-v", "error", "-i", mp4, "-map", track == HlsTrack.Video ? "0:v:0" : "0:a:0", "-c", "copy",
            "-f", "hls", "-hls_time", segmentSeconds.ToString(CultureInfo.InvariantCulture), "-hls_playlist_type", "vod", "-hls_segment_type", "fmp4",
        };
        if (singleFile) args.AddRange(new[] { "-hls_flags", "single_file+independent_segments", "-hls_segment_filename", Path.Combine(outputDirectory, HlsLayout.SingleFile) });
        else args.AddRange(new[] { "-hls_fmp4_init_filename", "init.mp4", "-hls_flags", "independent_segments", "-hls_segment_filename", Path.Combine(outputDirectory, "seg_%05d.m4s") });
        args.AddRange(new[] { "-progress", "pipe:1", "-nostats", Path.Combine(outputDirectory, HlsLayout.Playlist) });
        return args;
    }

    public async Task ExtractAudioAsync(string source, string wavPath, CancellationToken ct)
    {
        var (ffmpeg, _) = await Paths(ct).ConfigureAwait(false);
        var (code, _, error) = await RunAsync(ffmpeg, new[] { "-nostdin", "-y", "-v", "error", "-i", source, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wavPath }, null, ct).ConfigureAwait(false);
        var stopped = await SourceStoppedAsync(source, error, code, ct).ConfigureAwait(false);
        if (code == 0 && stopped is null) return;
        try { File.Delete(wavPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (stopped is not null) throw stopped;
        // "-map 0:a:0" matches nothing in a file without sound
        throw new LocalEncodeException(error.Contains("matches no streams", StringComparison.Ordinal) ? "no_audio" : "ffmpeg_failed", "ffmpeg could not read the file's sound: " + Why(error, source)) { ExitCode = code };
    }

    public async Task ExtractDubAsync(string source, string output, CancellationToken ct)
    {
        var (ffmpeg, ffprobe) = await Paths(ct).ConfigureAwait(false);
        var (probeCode, probe, probeError) = await RunAsync(ffprobe,
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name", "-of", "csv=p=0", source],
            null, ct).ConfigureAwait(false);
        if (probeCode != 0 || string.IsNullOrWhiteSpace(probe))
            throw new LocalEncodeException("dub_extract", "Could not read the dub's audio stream: " + Why(probeError, source));

        Task<(int Code, string Output, string Error)> Extract(string codec) => RunAsync(ffmpeg,
            ["-nostdin", "-y", "-v", "error", "-i", source, "-map", "0:a:0", "-map_metadata", "-1", "-vn", "-c:a", codec, output],
            null, ct);
        if (probe.Trim() is "aac" or "alac" or "mp3" && (await Extract("copy").ConfigureAwait(false)).Code == 0)
            return;
        var (code, _, error) = await Extract("aac").ConfigureAwait(false);
        if (code != 0)
            throw new LocalEncodeException("dub_extract", "Could not extract the dub's audio: " + Why(error, source)) { ExitCode = code };
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(string exe, IEnumerable<string> args, Action<string>? onLine, CancellationToken ct, string? folder = null)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };
        if (folder is not null) start.WorkingDirectory = folder;
        foreach (var a in args) start.ArgumentList.Add(a);
        using var process = new Process { StartInfo = start };
        var output = new StringBuilder();
        var error = new FfmpegMessages();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (onLine is not null) onLine(e.Data);
            else output.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) error.Add(e.Data);
        };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new LocalEncodeException("ffmpeg_missing", $"{Path.GetFileName(exe)} could not be started: {ex.Message}", ex);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                // Gone, with its files let go, before the step says it has stopped
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException or TimeoutException)
            {
                // It had already ended, or is ending
            }
            throw;
        }
        return (process.ExitCode, output.ToString(), error.ToString());
    }
}

/// <summary>
/// What ffmpeg says, which may be a lot: its end, and apart from that what its warnings must not push out, the lines about
/// reading a file and its errors (the first and the last of them).
/// </summary>
internal sealed class FfmpegMessages
{
    private const int Most = 100;
    private readonly List<string> _reading = new();
    private readonly List<string> _first = new();
    private readonly Queue<string> _last = new();
    private readonly StringBuilder _end = new();

    public void Add(string line)
    {
        // Added on one thread, asked for after the end
        lock (_end)
        {
            if (FfmpegMediaTools.IsReading(line) && _reading.Count < Most) _reading.Add(line);
            else if (FfmpegMediaTools.IsError(line))
            {
                if (_first.Count < Most) _first.Add(line);
                else
                {
                    _last.Enqueue(line);
                    if (_last.Count > Most) _last.Dequeue();
                }
            }
            if (_end.Length > 64_000) _end.Remove(0, 32_000);
            _end.AppendLine(line);
        }
    }

    public override string ToString()
    {
        lock (_end) return string.Concat(_reading.Concat(_first).Concat(_last).Select(line => line + "\n")) + _end;
    }
}

/// <summary>
/// The free space the encodes of a queue share: each says how much it will write in all, and what the others have yet to write
/// is not free.
/// </summary>
internal sealed class SpaceReservations
{
    private readonly Func<string, long?> _free;
    private readonly long _margin;
    private readonly Dictionary<string, long> _taken = new();

    /// <param name="margin">Left free whatever is written: the queue itself is saved there too</param>
    public SpaceReservations(Func<string, long?> free, long margin) => (_free, _margin) = (free, margin);

    public enum Answer
    {
        Yes,
        /// <summary>Once the others are done</summary>
        Later,
        No,
    }

    /// <summary>Takes (or changes) what the folder will hold in all.</summary>
    public Answer Take(string directory, long bytes)
    {
        lock (_taken)
        {
            if (_free(directory) is { } free)
            {
                free -= _margin;
                var needed = Left(directory, bytes);
                if (free < needed) return Answer.No;
                if (free - _taken.Where(t => t.Key != directory).Sum(t => Left(t.Key, t.Value)) < needed) return Answer.Later;
            }
            _taken[directory] = bytes;
            return Answer.Yes;
        }
    }

    public void Give(string directory)
    {
        lock (_taken) _taken.Remove(directory);
    }

    /// <summary>What of it is not written yet.</summary>
    private static long Left(string directory, long bytes)
    {
        try
        {
            var folder = new DirectoryInfo(directory);
            return folder.Exists ? Math.Max(0, bytes - folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)) : bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return bytes;
        }
    }
}

/// <summary>
/// Encodes the server's HLS ladder on this computer (wiki TOOLS-ADMIN TA-12), unless the file was left to the
/// server ("Encode on this computer" off) or the server does not take renditions for the file (its delivery target is not R2).
/// Probes the source before opening it on admin-api, then encodes only if the channel still needs it. A local failure is not the file's failure:
/// the step logs why, reports it, and the server encodes the file as it would any upload.
/// </summary>
public sealed class EncodeStep : IImportStep
{
    private readonly ImportApiClient _api;
    private readonly Uri _tusEndpoint;
    private readonly IMediaTools _media;
    private readonly IRenditionPackager _packager;
    private readonly string _workRoot;
    private readonly string _encoderName;
    private readonly Action<Exception, QueueItem>? _report;
    private readonly SpaceReservations _space;
    private readonly SourceAccess _source;
    private readonly TimeProvider _time;
    private EncodingSettings? _settings;

    /// <summary>The copy of a file that could not be read from its share: this and the file's own extension</summary>
    internal const string CopyName = "source";

    /// <summary>Left free on the disk, whatever is made here</summary>
    internal const long SpaceMargin = 512L << 20;

    /// <summary>How long all of it may take: a slow computer, and a share that answers now and then, are no reason to hold a file for days.</summary>
    internal Func<double, long, TimeSpan> Limit { get; init; } = (seconds, bytes) =>
        TimeSpan.FromHours(1) + TimeSpan.FromSeconds(Math.Min(20 * 86_400, (Math.Max(0, seconds) * 20) + (bytes / (double)(1 << 20))));

    /// <summary>How often another encode's space is looked at again</summary>
    internal TimeSpan SpacePause { get; init; } = TimeSpan.FromSeconds(5);

    public EncodeStep(ImportApiClient api, Uri videosApi, IMediaTools media, IRenditionPackager packager, string workRoot, string encoderName, Action<Exception, QueueItem>? report = null, Func<string, long?>? freeSpace = null, SourceAccess? source = null, TimeProvider? time = null)
    {
        _source = source ?? SourceAccess.Default;
        _api = api;
        _tusEndpoint = new Uri(videosApi, "/api/videos/tus");
        _media = media;
        _packager = packager;
        _workRoot = workRoot;
        _encoderName = encoderName;
        _report = report;
        _space = new SpaceReservations(freeSpace ?? FreeSpace, SpaceMargin);
        _time = time ?? TimeProvider.System;
    }

    public ImportStepKind Kind => ImportStepKind.Encode;

    public static string DefaultWorkRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlUmmahNowTools", "renditions");

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (item.AlreadyImported)
        {
            // What an encode that was stopped had made
            if (item.Renditions is null) WorkFiles.DeleteFolder(Path.Combine(_workRoot, item.Id), _workRoot, item.Id);
            return StepResult.AlreadyUploaded;
        }
        // The choice this run was started for: one made meanwhile starts it again (ImportQueue)
        var server = item.EncodeRun ?? item.ServerEncodes;
        // Left to the server after all, or of another file that was in this one's place
        if (server) item.Renditions = null;
        if (item.Renditions is null) WorkFiles.DeleteFolder(Path.Combine(_workRoot, item.Id), _workRoot, item.Id, keepParts: !server);
        if (server)
        {
            context.Log(LogLevel.Info, "server_encode_chosen", "Let the server encode was chosen: the server encodes this file");
            return StepResult.Skipped;
        }
        // Encoded before the app stopped: kept while every file is still there
        if (item.Renditions is { } done && (done.Sent || done.Files.All(f => File.Exists(Path.Combine(done.Directory, f.Path))))) return StepResult.Done;
        if (item.Sha256 is null || item.FingerprintHash is null) throw new StepFailedException("not_hashed", "The file has not been checked yet", retryable: false);
        var directory = Path.Combine(_workRoot, item.Id);
        // What it had encoded when it was stopped, and how far that was
        var kept = new KeptEncode(directory, $"{item.Sha256} {item.Video.Size.ToString(CultureInfo.InvariantCulture)}", context);
        kept.Show(0);
        await _source.CheckUnchangedAsync(item.Video, context, ct).ConfigureAwait(false);
        var index = await VideoCheck.ReadIndexAsync(item, _source, context, ct).ConfigureAwait(false);
        if (index == VideoContent.NoVideo) return StepResult.NoVideo;
        if (index == VideoContent.Damaged) throw VideoCheck.Unreadable();

        item.Renditions = null;
        var sourceProbed = false;
        // Stopped, or to be tried again: what is encoded stays for the next run. Not once it is done, or left to the server
        var goesOn = false;
        try
        {
            WorkFiles.DeleteFolder(directory, _workRoot, item.Id, keepParts: true);
            var (info, copy) = await ProbeSourceAsync(item, directory, context, ct).ConfigureAwait(false);
            sourceProbed = item.VideoChecked = item.VideoProbed = true;

            // Confirm the source has video before any request for this item.
            if (item.ServerItemId is null || item.TusSessionId is null)
            {
                if (!await UploadStep.OpenAsync(_api, _tusEndpoint, item, context, ct).ConfigureAwait(false)) return StepResult.AlreadyUploaded;
            }
            var delivery = await DeliveryAsync(item, context, ct).ConfigureAwait(false);
            if (delivery is null) return StepResult.AlreadyUploaded;
            if (!delivery.TakesRenditions)
            {
                context.Log(LogLevel.Info, "server_encodes_target", "This channel's videos are encoded by its delivery service: nothing to encode here");
                return StepResult.Skipped;
            }
            if (delivery.R2 is not null)
            {
                context.Log(LogLevel.Info, "server_encodes_started", "The server already started encoding this file: nothing to encode here");
                return StepResult.Skipped;
            }
            _settings ??= await _api.GetEncodingAsync(null, ct).ConfigureAwait(false);
            var settings = _settings;
            var limits = settings.PrebuiltLimits;
            var single = UsesSingleFile(settings);

            // A hardware encoder (only with "Use hardware encoding" on, or TOOLS_ENCODER) that fails within Maktaba's 30 s
            // fallback window, hits a GPU session limit, or makes renditions the server's checks would refuse, gives the file
            // to the next encoder here before the server. It is set aside for the session only once a later encoder made the
            // same file, so a broken source or a full disk never turns the GPU off. Software encodes run as they always have.
            var tried = new HashSet<string>(StringComparer.Ordinal);
            var pendingBlacklist = new List<string>();
            var encoder = await kept.PickAsync(tried, failed => _media.PickEncoderAsync(failed, ct)).ConfigureAwait(false)
                ?? throw new LocalEncodeException("ffmpeg_failed", "This ffmpeg has no H.264 encoder");
            IReadOnlyList<PlannedRung> rungs;
            List<string> names;
            while (true)
            {
                tried.Add(encoder);
                var hardware = H264Encoders.IsHardware(encoder);
                var startedAt = _time.GetUtcNow();
                IReadOnlyList<string> outputs = Array.Empty<string>();
                names = new List<string>();
                try
                {
                    // A copy made for an earlier encoder is gone once that encode ended
                    (rungs, outputs) = await MakeAsync(item, info, copy is not null && File.Exists(copy) ? copy : null, settings, directory, encoder, kept, context, ct).ConfigureAwait(false);
                    if (hardware) await _media.VerifyOutputsAsync(rungs, outputs, info, settings.Ladder, ct).ConfigureAwait(false);
                    names = rungs.Select(r => r.Name).ToList();
                    if (single)
                    {
                        // The server's own layout: every rung video only in one byte-range file, the sound once beside them
                        var steps = rungs.Count + (info.HasAudio ? 1 : 0);
                        if (info.HasAudio)
                        {
                            // From the top rung, whose sound is the best of them (the same source, encoded once per rung)
                            await PackageSingleAsync(outputs[^1], Path.Combine(directory, AudioRendition(settings)), HlsTrack.Audio, settings, ct).ConfigureAwait(false);
                            names.Add(AudioRendition(settings));
                            kept.Show(0.9 + (0.1 / steps));
                        }
                        for (var i = 0; i < rungs.Count; i++)
                        {
                            await PackageSingleAsync(outputs[i], Path.Combine(directory, rungs[i].Name), HlsTrack.Video, settings, ct).ConfigureAwait(false);
                            if (hardware) FfmpegMediaTools.VerifyPackagedRung(Path.Combine(directory, rungs[i].Name), rungs[i], info, settings.Ladder);
                            kept.Show(0.9 + (0.1 * (i + 1 + steps - rungs.Count) / steps));
                        }
                    }
                    else
                    {
                        for (var i = 0; i < rungs.Count; i++)
                        {
                            await _packager.PackageAsync(outputs[i], Path.Combine(directory, rungs[i].Name), settings.Ladder.SegmentSeconds, ct).ConfigureAwait(false);
                            if (hardware) FfmpegMediaTools.VerifyPackagedRung(Path.Combine(directory, rungs[i].Name), rungs[i], info, settings.Ladder);
                            kept.Show(0.9 + (0.1 * (i + 1) / rungs.Count));
                        }
                    }
                    foreach (var failed in pendingBlacklist) _media.MarkEncoderFailed(failed, transientBusy: false);
                    break;
                }
                catch (LocalEncodeException ex) when (!ct.IsCancellationRequested && hardware && ex.Code is "ffmpeg_failed" or "gpu_busy" or "output_invalid" or "too_short" or "colour_tags")
                {
                    foreach (var o in outputs) KeptEncode.Try(() => File.Delete(o));
                    foreach (var name in names) WorkFiles.DeleteRendition(_workRoot, item.Id, name);
                    if (ex.Code == "gpu_busy")
                    {
                        _media.MarkEncoderFailed(encoder, transientBusy: true);
                    }
                    else if (ex.Code == "ffmpeg_failed" && _time.GetUtcNow() - startedAt > H264Encoders.FallbackWindow)
                    {
                        // Past Maktaba's 30 s fallback window: a short cool-down, not the GPU off for the session
                        _media.MarkEncoderFailed(encoder, transientBusy: true);
                        throw;
                    }
                    else
                    {
                        pendingBlacklist.Add(encoder);
                    }
                    var next = await _media.PickEncoderAsync(tried, ct).ConfigureAwait(false);
                    if (next is null || tried.Contains(next)) throw;
                    kept.EncoderFailed(tried);
                    context.Log(LogLevel.Warning, "encoder_fallback", $"Hardware encoder {encoder} failed ({ex.Message}); retrying with {next}", encoder, next);
                    encoder = next;
                }
            }

            var files = ListFiles(directory, names);
            var bytes = files.Sum(f => f.Bytes);
            if (files.Count > limits.MaxFiles || bytes > limits.MaxTotalBytes || files.Any(f => f.Bytes > MaxBytes(f, limits, single)))
            {
                throw new LocalEncodeException("too_large", "The renditions are larger than the server takes");
            }
            item.Renditions = new RenditionSet
            {
                Directory = directory,
                Rungs = names,
                Files = files.ToList(),
                Bytes = bytes,
                Encoder = $"{_encoderName}, ffmpeg {encoder}",
                MaxFileBytes = single ? limits.MaxFileBytes : 0,
                PartBytes = single ? limits.PartBytes : 0,
            };
            context.Save();
            // Only now that the file is known to be done: a stop until then has the joined files to go on from, and one of these that
            // cannot be deleted costs no more than its room, until the work folder goes
            kept.Delete();
            var size = (bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture);
            // Args: rungs, encoded bytes, the original file's bytes (shown beside each other)
            // The rungs alone: the shared audio is not one
            context.Log(LogLevel.Info, "encoded", $"Encoded {rungs.Count} rungs here ({size} MB); they go with the upload", rungs.Count.ToString(CultureInfo.InvariantCulture), bytes.ToString(CultureInfo.InvariantCulture), item.Video.Size.ToString(CultureInfo.InvariantCulture));
            return StepResult.Done;
        }
        catch (LocalEncodeException ex) when (ex.Code is "no_video" or "no_media")
        {
            // The server would find the same once everything was sent: refused as when it is checked
            if (ex.Code == "no_video") return StepResult.NoVideo;
            context.Log(LogLevel.Warning, "unreadable", $"ffprobe cannot read it: {ex.Message}", ex.Message);
            throw VideoCheck.Unreadable(ex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SourceReadException &&
            ex is LocalEncodeException or IOException or UnauthorizedAccessException)
        {
            // The server encodes it if it passes the upload's source check.
            if (!sourceProbed) item.VideoProbed = false;
            context.Save();
            var code = ex is LocalEncodeException local ? local.Code : "disk";
            var why = ImportQueue.Describe(ex);
            context.Log(LogLevel.Warning, "encode_failed", $"Could not encode here: {why}. The server encodes this file", code, why);
            // An inconclusive probe may still be followed by a local no-video result at upload.
            if (sourceProbed) _report?.Invoke(ex, item);
            return StepResult.Skipped;
        }
        catch (Exception)
        {
            goesOn = true;
            throw;
        }
        finally
        {
            if (item.Renditions is null) WorkFiles.DeleteFolder(directory, _workRoot, item.Id, keepParts: goesOn);
            _space.Give(directory);
        }
    }

    /// <summary>What the report of an encode that failed here says beside its message (the Errors page keeps 12 values).</summary>
    public static Dictionary<string, object?> FailureExtra(Exception error, QueueItem item)
    {
        var extra = new Dictionary<string, object?>
        {
            ["step"] = nameof(ImportStepKind.Encode),
            ["code"] = (error as LocalEncodeException)?.Code ?? "disk",
            ["itemId"] = item.ServerItemId,
            ["videoId"] = item.VideoId,
            ["fileSize"] = item.Video.Size,
        };
        foreach (var (key, value) in (error as LocalEncodeException)?.Details ?? new Dictionary<string, string>()) extra[key] = value;
        return extra;
    }

    /// <summary>How the file's video is encoded; null when the channel has the file by now. A video gone since it was opened is opened again, once.</summary>
    private async Task<DeliveryState?> DeliveryAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        try
        {
            return await _api.GetDeliveryAsync(item.ServerItemId!, ct).ConfigureAwait(false);
        }
        catch (ImportApiException gone) when (gone.IsVideoGone)
        {
            if (!await UploadStep.OpenAsync(_api, _tusEndpoint, item, context, ct).ConfigureAwait(false)) return null;
        }
        try
        {
            return await _api.GetDeliveryAsync(item.ServerItemId!, ct).ConfigureAwait(false);
        }
        catch (ImportApiException again) when (again.IsVideoGone)
        {
            throw UploadStep.VideoGone(again);
        }
    }

    private static string AudioRendition(EncodingSettings settings) => settings.Ladder.Hls!.SharedAudio!.Rendition!;

    /// <summary>
    /// The server's own layout: its ladder says so, and it takes a file above one PUT in parts. A server that says the first but
    /// not the second could not take a rung's one file, so the older layout goes.
    /// </summary>
    internal static bool UsesSingleFile(EncodingSettings settings) =>
        settings.Ladder.SingleFile && settings.PrebuiltLimits is { MaxSingleFileBytes: > 0, PartBytes: > 0 };

    /// <summary>The shared audio's rate when the server does not say (its SHARED_AUDIO_BITRATE)</summary>
    internal const int SharedAudioBitrate = 128_000;

    /// <summary>
    /// The rungs as encoded for the single-file layout: the sound once, in the top rung at the shared audio's rate, from which it
    /// is packaged as the audio rendition; the other rungs video only, as they are sent.
    /// </summary>
    public static IReadOnlyList<PlannedRung> SharedAudioRungs(IReadOnlyList<PlannedRung> rungs, EncodeLadderSettings ladder)
    {
        var rate = ladder.Hls?.SharedAudio?.Bitrate is int b && b > 0 ? b : SharedAudioBitrate;
        return rungs.Select((r, i) => r with { Audio = i == rungs.Count - 1 ? rate : 0 }).ToList();
    }

    /// <summary>The largest a file may be: a rendition's one file far larger than a segment, and sent in parts.</summary>
    private static long MaxBytes(RenditionFile file, PrebuiltLimits limits, bool single) =>
        single && file.Path.EndsWith("/" + HlsLayout.SingleFile, StringComparison.Ordinal)
            ? limits.MaxSingleFileBytes
            : limits.MaxFileBytes;

    /// <summary>
    /// One rendition as one byte-range file, or as init and segments when that file would be larger than one stored object
    /// takes (a very long video at a high rung), as the server's own encode does.
    /// </summary>
    private async Task PackageSingleAsync(string mp4, string folder, HlsTrack track, EncodingSettings settings, CancellationToken ct)
    {
        var segment = settings.Ladder.SegmentSeconds;
        await _media.PackageHlsAsync(mp4, folder, track, true, segment, ct).ConfigureAwait(false);
        var max = settings.Ladder.Hls!.SingleFile!.MaxBytes;
        if (settings.PrebuiltLimits.MaxSingleFileBytes > 0) max = Math.Min(max, settings.PrebuiltLimits.MaxSingleFileBytes);
        if (new FileInfo(Path.Combine(folder, HlsLayout.SingleFile)).Length <= max) return;
        System.IO.Directory.Delete(folder, true);
        await _media.PackageHlsAsync(mp4, folder, track, false, segment, ct).ConfigureAwait(false);
    }

    private async Task<(SourceInfo Info, string? Copy)> ProbeSourceAsync(QueueItem item, string directory, IStepContext context, CancellationToken ct)
    {
        var video = item.Video;
        try
        {
            return (await _source.ProbeAsync(_media, video.Path, context, ct).ConfigureAwait(false), null);
        }
        catch (LocalEncodeException stopped) when (stopped.Code == "source_read")
        {
            if (!await _source.IsNetworkAsync(video.Path, ct).ConfigureAwait(false)) throw;
            if (_space.Take(directory, video.Size) != SpaceReservations.Answer.Yes) throw;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit(0, video.Size));
            try
            {
                var copy = await CopySourceAsync(item, directory, stopped, context, limit.Token).ConfigureAwait(false);
                return (await _media.ProbeAsync(copy, limit.Token).ConfigureAwait(false), copy);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
            {
                throw new LocalEncodeException("took_too_long", "Encoding here took too long");
            }
        }
    }

    private Task<string> CopySourceAsync(QueueItem item, string directory, LocalEncodeException stopped, IStepContext context, CancellationToken ct)
    {
        context.Log(LogLevel.Info, "encode_copy", $"{stopped.Message}. Copied here first, and encoded from the copy", stopped.Message);
        Directory.CreateDirectory(directory);
        return CopyAsync(item, directory, context, ct);
    }

    /// <summary>What is made of a source: what it is, the rungs, their MP4s and the encoder.</summary>
    private sealed record Plan(SourceInfo Info, IReadOnlyList<PlannedRung> Rungs, IReadOnlyList<string> Outputs, string Encoder)
    {
        /// <summary>Room for the rungs at their peak rates, and the same again for the MP4s before packaging.</summary>
        public long Bytes => Estimate(Info, Rungs);
    }

    internal static long Estimate(SourceInfo info, IReadOnlyList<PlannedRung> rungs) =>
        (long)(rungs.Sum(r => (double)(r.Maxrate + r.Audio)) / 8 * Math.Max(1, info.Seconds) * 2.2);

    /// <summary>Every rung's MP4, as whole as the source: read from where the file is, else from a copy of it.</summary>
    private async Task<(IReadOnlyList<PlannedRung> Rungs, IReadOnlyList<string> Outputs)> MakeAsync(QueueItem item, SourceInfo info, string? copy, EncodingSettings settings, string directory, string encoder, KeptEncode kept, IStepContext context, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var time = limit.Token;
        var video = item.Video;
        Plan MakePlan(SourceInfo info)
        {
            var rungs = EncodeLadder.For(info, settings.Ladder);
            if (UsesSingleFile(settings)) rungs = SharedAudioRungs(rungs, settings.Ladder);
            // What cannot be shown right, or not as the server would, is the server's: before anything is encoded
            if (SdrPlan.For(info.Colour) is { IsHdr: true } hdr) HdrCubes.For(hdr, settings.Ladder);
            return new Plan(info, rungs, rungs.Select(r => kept.PathOf(r.Name + ".mp4")).ToList(), encoder);
        }
        // ffmpeg's decoder stopped at a damaged picture, and the file was decoded in another way
        LocalEncodeException? again = null;
        // 90% for the encode, 10% for packaging
        Task Decode(string path, Plan made, SourceDecoding decoding) =>
            _media.EncodeAsync(path, made.Info with { Decoding = decoding }, made.Rungs, made.Outputs, made.Encoder, settings.Ladder, kept, new DirectProgress(p => kept.Show(p * KeptEncode.EncodeShare)), time);
        async Task<bool> EncodeAsync(string path, Plan made)
        {
            // Stopped after ffmpeg had met the damaged picture: as it was being read then
            if (kept.Decoding is { } before and not SourceDecoding.Default && made.Info.Video?.Codec == "vp9")
            {
                again = new LocalEncodeException("source_damaged", "Part of this video is damaged") { DecoderStopped = true };
                await Decode(path, made, before).ConfigureAwait(false);
                return true;
            }
            try
            {
                await Decode(path, made, SourceDecoding.Default).ConfigureAwait(false);
                return true;
            }
            catch (LocalEncodeException stopped) when (stopped.DecoderStopped && made.Info.Video?.Codec == "vp9")
            {
                again = stopped;
            }
            context.Log(LogLevel.Warning, "decode_again", "Part of this video is damaged, and ffmpeg stopped there. Decoding it another way, without the damaged part");
            try
            {
                try
                {
                    await Decode(path, made, SourceDecoding.SplitFrames).ConfigureAwait(false);
                }
                catch (LocalEncodeException older) when (older.NotOffered)
                {
                    await Decode(path, made, SourceDecoding.Libvpx).ConfigureAwait(false);
                }
                return true;
            }
            catch (LocalEncodeException failed) when (failed.DecoderStopped || failed.NotOffered)
            {
                throw FfmpegMediaTools.Damaged(failed.Message, failed.ExitCode, failed.Details, failed);
            }
        }
        void Start(Plan made)
        {
            System.IO.Directory.CreateDirectory(kept.Folder);
            var names = string.Join(", ", made.Rungs.Select(r => r.Name));
            context.Log(LogLevel.Info, "encode_plan", $"Encoding {names} with {made.Encoder}", made.Encoder, names);
            if (SdrPlan.For(made.Info.Colour) is { IsHdr: true } hdr)
            {
                var kind = hdr.Kind == SdrPlan.Hlg ? "HLG" : "PQ";
                context.Log(LogLevel.Info, "encode_hdr", $"HDR ({kind}), converted to standard colors", kind);
            }
        }
        var plan = MakePlan(info);
        try
        {
            if (copy is null) await RoomAsync(directory, plan.Bytes, context, time).ConfigureAwait(false);
            else if (_space.Take(directory, video.Size + plan.Bytes) != SpaceReservations.Answer.Yes) throw NoRoom(video.Size + plan.Bytes);
            limit.CancelAfter(Limit(info.Seconds, video.Size));
            Start(plan);
            if (copy is null)
            {
                try
                {
                    await _source.WithPathAsync(video.Path, context, p => EncodeAsync(p, plan), time, tries: 2).ConfigureAwait(false);
                }
                catch (LocalEncodeException stopped) when (stopped.Code == "source_read")
                {
                    // The copy is verified against the source hash, so the same probe and plan still apply.
                    if (!await _source.IsNetworkAsync(video.Path, time).ConfigureAwait(false)) throw;
                    if (_space.Take(directory, video.Size + plan.Bytes) != SpaceReservations.Answer.Yes) throw;
                    copy = await CopySourceAsync(item, directory, stopped, context, time).ConfigureAwait(false);
                }
            }
            if (copy is not null)
            {
                await EncodeAsync(copy, plan).ConfigureAwait(false);
                File.Delete(copy);
                _space.Take(directory, plan.Bytes);
            }
            await _source.CheckUnchangedAsync(video, context, time, read: true).ConfigureAwait(false);
            // A read that stops half way may end ffmpeg well, with a short video or without its sound
            for (var i = 0; i < plan.Outputs.Count; i++)
            {
                SourceInfo made;
                try
                {
                    made = await _media.ProbeAsync(plan.Outputs[i], time).ConfigureAwait(false);
                }
                catch (LocalEncodeException unreadable)
                {
                    // Of a source whose damaged part was left out, nothing was left
                    if (again is not null) throw FfmpegMediaTools.Damaged(unreadable.Message, again.ExitCode, again.Details, again);
                    // That is what was made, not the file
                    throw new LocalEncodeException("ffmpeg_failed", "The encoded video cannot be read: " + unreadable.Message, unreadable) { ExitCode = unreadable.ExitCode };
                }
                if (plan.Info.Missing(made, plan.Rungs[i].Audio > 0) is { } missing)
                {
                    throw again is null ? new LocalEncodeException("too_short", missing) : FfmpegMediaTools.Damaged(missing, again.ExitCode, again.Details, again);
                }
                if (made.Colour is { } colours && SdrPlan.For(plan.Info.Colour).Wrong(colours) is { } wrong) throw new LocalEncodeException("colour_tags", wrong);
            }
            return (plan.Rungs, plan.Outputs);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new LocalEncodeException("took_too_long", "Encoding here took too long");
        }
    }

    private static LocalEncodeException NoRoom(long bytes) => new("disk_space", $"Not enough free space for the renditions (about {bytes / 1048576} MB needed)");

    /// <summary>Takes the space of an encode, waiting for the others' when it is only theirs that is in the way.</summary>
    private async Task RoomAsync(string directory, long bytes, IStepContext context, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                switch (_space.Take(directory, bytes))
                {
                    case SpaceReservations.Answer.Yes: return;
                    case SpaceReservations.Answer.No: throw NoRoom(bytes);
                }
                context.Waiting(StepWait.Space);
                await Task.Delay(SpacePause, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            context.Waiting(StepWait.None);
        }
    }

    /// <summary>The renditions' files in the server's order: playlist, init (or the one file), then the segments.</summary>
    public static IReadOnlyList<RenditionFile> ListFiles(string root, IReadOnlyList<string> rungs)
    {
        var files = new List<RenditionFile>();
        foreach (var rung in rungs)
        {
            var dir = new DirectoryInfo(Path.Combine(root, rung));
            if (!dir.Exists) throw new LocalEncodeException("package_failed", $"No files were written for {rung}");
            foreach (var f in dir.EnumerateFiles().OrderBy(f => f.Name == "index.m3u8" ? 0 : f.Name == "init.mp4" ? 1 : 2).ThenBy(f => f.Name, StringComparer.Ordinal))
            {
                files.Add(new RenditionFile($"{rung}/{f.Name}", f.Length));
            }
        }
        return files;
    }

    /// <summary>
    /// The source, read as the upload reads it, beside what is made of it (and deleted with it). A share may read differently the
    /// second time: it is the file that was checked, to the byte, or nothing is made of it.
    /// </summary>
    private async Task<string> CopyAsync(QueueItem item, string directory, IStepContext context, CancellationToken ct)
    {
        var video = item.Video;
        var path = Path.Combine(directory, CopyName + Path.GetExtension(video.Path));
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        context.Copying(true);
        context.Progress(0);
        try
        {
            var from = _source.Open(video.Path, video.Size, video.LastModifiedMs, context);
            await using (from.ConfigureAwait(false))
            {
                var to = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
                await using (to.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 20];
                    long done = 0;
                    int n;
                    while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, n);
                        await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        done += n;
                        context.Progress(video.Size == 0 ? 1 : (double)done / video.Size);
                    }
                }
            }
        }
        finally
        {
            context.Copying(false);
            context.Progress(0);
        }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != item.Sha256)
        {
            await _source.CheckUnchangedAsync(video, context, ct, read: true).ConfigureAwait(false);
            throw new LocalEncodeException("copy_differs", "What was read to be copied here is not what was checked before");
        }
        return path;
    }

    private static long? FreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Sends a file's renditions to the server before its original completes (the server takes them only until its
/// transcode starts): stage, send each file, complete. After a restart, only what the server says is missing goes
/// again. When the server cannot take them (too late, or it refuses the plan) they are dropped and the server encodes.
/// </summary>
public sealed class RenditionSender
{
    /// <summary>PUTs at once: two parts of 32 MiB in flight is what a slow uplink carries within a request's limit</summary>
    private const int Parallel = 2;
    /// <summary>Tries of one file or part before the send fails (and the step is retried later)</summary>
    internal const int Attempts = 4;
    private readonly ImportApiClient _api;
    private readonly string _workRoot;
    private readonly object _sentLock = new();

    /// <summary>The wait before a file or part is sent again, times its try</summary>
    internal TimeSpan RetryPause { get; init; } = TimeSpan.FromSeconds(2);

    public RenditionSender(ImportApiClient api, string? workRoot = null)
    {
        _api = api;
        _workRoot = workRoot ?? EncodeStep.DefaultWorkRoot;
    }

    /// <param name="progress">0–1 over the renditions' bytes.</param>
    public async Task SendAsync(QueueItem item, IStepContext context, IProgress<double> progress, CancellationToken ct)
    {
        var set = item.Renditions!;
        var restaged = false;
        while (true)
        {
            try
            {
                await SendOnceAsync(item, set, context, progress, ct).ConfigureAwait(false);
                return;
            }
            catch (ImportApiException gone) when (gone.Code == "staging_not_found" && !restaged)
            {
                // Replaced or too old on the server: stage again and send everything
                restaged = true;
                set.StagingId = null;
                set.FirstPassDone = false;
                set.SentParts.Clear();
                context.Save();
            }
            catch (ImportApiException refused) when (refused.Code is "too_late" or "not_uploading" || (refused.Status == 400 && !refused.IsRetryable))
            {
                Drop(item, context, refused.Code, refused.Message);
                return;
            }
        }
    }

    private async Task SendOnceAsync(QueueItem item, RenditionSet set, IStepContext context, IProgress<double> progress, CancellationToken ct)
    {
        if (set.Files.Any(f => !File.Exists(Path.Combine(set.Directory, f.Path))))
        {
            if (set.StagingId is { } stale) await _api.CancelRenditionsAsync(item.ServerItemId!, stale, ct).ConfigureAwait(false);
            Drop(item, context, "local_files_missing", "The encoded files are no longer on this computer");
            return;
        }
        if (set.StagingId is null)
        {
            var staging = await _api.StageRenditionsAsync(item.ServerItemId!, set.Rungs, set.Files, set.Encoder, ct).ConfigureAwait(false);
            set.StagingId = staging.StagingId;
            // What the server cuts a large file into, when it says
            if (staging.PartBytes > 0 && set.PartBytes > 0) set.PartBytes = staging.PartBytes;
            set.FirstPassDone = false;
            set.SentParts.Clear();
            context.Save();
            context.Log(LogLevel.Info, "renditions_staged", $"Sending the renditions ({set.Files.Count} files)", set.Files.Count.ToString(CultureInfo.InvariantCulture), set.Bytes.ToString(CultureInfo.InvariantCulture));
        }
        var sent = 0L;
        if (!set.FirstPassDone)
        {
            await PutAllAsync(item, set, set.Files, b => progress.Report(set.Bytes == 0 ? 1 : (double)Interlocked.Add(ref sent, b) / set.Bytes), context, ct).ConfigureAwait(false);
            set.FirstPassDone = true;
            context.Save();
        }
        // The server lists what it does not have, at most 50 at a time
        for (var round = 0; round < 1000; round++)
        {
            var missing = await _api.CompleteRenditionsAsync(item.ServerItemId!, set.StagingId!, ct).ConfigureAwait(false);
            if (missing.Count == 0)
            {
                set.Sent = true;
                set.SentAt = DateTimeOffset.UtcNow;
                WorkFiles.DeleteFolder(set.Directory, _workRoot, item.Id);
                context.Save();
                progress.Report(1);
                context.Log(LogLevel.Info, "renditions_sent", "The server has the renditions; it checks them when it processes the video");
                return;
            }
            var again = set.Files.Where(f => missing.Contains(f.Path)).ToList();
            if (again.Count == 0) throw new StepFailedException("renditions_unknown", "The server is missing files that were not encoded here", retryable: false);
            // A file the server says is missing goes again whole, whatever parts of it were taken
            lock (_sentLock) set.SentParts.RemoveAll(p => again.Any(f => p.StartsWith(f.Path + "#", StringComparison.Ordinal)));
            await PutAllAsync(item, set, again, _ => { }, context, ct).ConfigureAwait(false);
        }
        throw new StepFailedException("renditions_incomplete", "The server kept missing rendition files", retryable: true);
    }

    private async Task PutAllAsync(QueueItem item, RenditionSet set, IReadOnlyList<RenditionFile> files, Action<long> sent, IStepContext context, CancellationToken ct)
    {
        // A single-file rendition's stream.mp4 is far above one PUT: it goes as parts, side by side with the other files
        var puts = files.SelectMany(f =>
        {
            var parts = set.Parts(f.Bytes);
            return Enumerable.Range(1, parts).Select(n => (File: f, Part: parts == 1 ? 0 : n));
        }).ToList();
        await System.Threading.Tasks.Parallel.ForEachAsync(puts, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = ct }, async (put, token) =>
        {
            var (file, part) = put;
            var offset = part == 0 ? 0 : (part - 1) * set.PartBytes;
            var length = part == 0 ? file.Bytes : Math.Min(set.PartBytes, file.Bytes - offset);
            var key = file.Path + "#" + part.ToString(CultureInfo.InvariantCulture);
            // Taken before the app stopped: the server has it
            bool done;
            lock (_sentLock) done = part > 0 && set.SentParts.Contains(key);
            if (!done)
            {
                await PutWithRetriesAsync(item, set, file, part, offset, length, token).ConfigureAwait(false);
                if (part > 0)
                {
                    lock (_sentLock)
                    {
                        set.SentParts.Add(key);
                        context.Save();
                    }
                }
            }
            sent(length);
        }).ConfigureAwait(false);
    }

    /// <summary>One file or part, from a fresh read of its bytes each try: a lost connection or a busy server is tried again.</summary>
    private async Task PutWithRetriesAsync(QueueItem item, RenditionSet set, RenditionFile file, int part, long offset, long length, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(Path.Combine(set.Directory, file.Path), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
                if (part == 0)
                {
                    await _api.PutRenditionFileAsync(item.ServerItemId!, set.StagingId!, file.Path, stream, length, ct).ConfigureAwait(false);
                    return;
                }
                stream.Seek(offset, SeekOrigin.Begin);
                await using var slice = new StreamSlice(stream, length);
                await _api.PutRenditionPartAsync(item.ServerItemId!, set.StagingId!, file.Path, part, slice, length, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < Attempts && !ct.IsCancellationRequested && ex is ImportApiException { IsRetryable: true } or HttpRequestException)
            {
                // The server's Retry-After when it asks for longer, within reason
                var wait = RetryPause * attempt;
                if (ex is ImportApiException { RetryAfter: { } after } && after > wait) wait = after < TimeSpan.FromMinutes(1) ? after : TimeSpan.FromMinutes(1);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    private void Drop(QueueItem item, IStepContext context, string code, string reason)
    {
        WorkFiles.DeleteFolder(item.Renditions?.Directory, _workRoot, item.Id);
        item.Renditions = null;
        context.Save();
        context.Log(LogLevel.Warning, "renditions_dropped", $"The server did not take the renditions ({reason}); it encodes this file itself", code, reason);
    }
}

/// <summary>
/// Waits, without holding a slot, for the server's transcode of a file whose renditions it took, and records what it
/// did: used them as they are, or encoded again and why (shared-types PREBUILT_REJECTIONS). Gives up waiting after a day.
/// </summary>
public sealed class CheckStep : IImportStep
{
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);
    private readonly ImportApiClient _api;
    private readonly TimeProvider _time;

    public CheckStep(ImportApiClient api, TimeProvider? time = null)
    {
        _api = api;
        _time = time ?? TimeProvider.System;
    }

    public ImportStepKind Kind => ImportStepKind.Check;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (item.Renditions is not { Sent: true } set || item.ServerItemId is null) return StepResult.Skipped;
        var delivery = await _api.GetDeliveryAsync(item.ServerItemId, ct).ConfigureAwait(false);
        var r2 = delivery.R2;
        switch (r2?.Status)
        {
            case "ready":
                var outcome = r2.Prebuilt;
                item.Verdict = new RenditionVerdict(outcome?.Used ?? false, outcome is null ? "not_carried" : outcome.Reason, outcome?.Rung);
                if (item.Verdict.Used)
                {
                    context.Log(LogLevel.Info, "renditions_used", "The server checked the renditions and serves them as they are");
                }
                else
                {
                    var reason = item.Verdict.Reason ?? "error";
                    var rung = item.Verdict.Rung ?? "";
                    context.Log(LogLevel.Warning, "renditions_rejected", $"The server encoded this file itself: {reason}{(rung.Length > 0 ? " (" + rung + ")" : "")}", reason, rung);
                }
                return StepResult.Done;
            case "failed" or "cancelled":
                item.Verdict = new RenditionVerdict(false, null, null, TranscodeFailed: true);
                context.Log(LogLevel.Warning, "transcode_failed", $"The server's processing of this file stopped: {r2.Error ?? r2.Status}. Videos admin shows it with Retry", r2.Error ?? r2.Status);
                return StepResult.Done;
        }
        var waited = _time.GetUtcNow() - (set.SentAt ?? _time.GetUtcNow());
        if (waited > GiveUpAfter)
        {
            context.Log(LogLevel.Warning, "check_gave_up", "The server has not processed this file after a day; videos admin shows where it is");
            return StepResult.Done;
        }
        // Soon after the upload, then less often
        context.Later(waited < TimeSpan.FromMinutes(10) ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(2));
        return StepResult.Later;
    }
}

/// <summary>The next <c>length</c> bytes of a stream, read forward only (one part of a file sent in parts).</summary>
internal sealed class StreamSlice : Stream
{
    private readonly Stream _inner;
    private long _left;

    public StreamSlice(Stream inner, long length) => (_inner, _left) = (inner, length);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_left <= 0) return 0;
        var n = _inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        _left -= n;
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_left <= 0) return 0;
        var n = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], cancellationToken).ConfigureAwait(false);
        _left -= n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
