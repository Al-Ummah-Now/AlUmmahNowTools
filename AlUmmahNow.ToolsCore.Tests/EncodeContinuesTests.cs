using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Its encodes take the whole computer: not beside tests that wait for something only so long.</summary>
[CollectionDefinition("Real encodes", DisableParallelization = true)]
public sealed class RealEncodes;

/// <summary>
/// An encode that was stopped goes on ("encoding restarts from 0%?", owner 2026-12-31), with the real ffmpeg: what it makes is
/// held against the same encode never stopped, frame by frame. Nothing is checked where there is no ffmpeg 5.1 or later, and what
/// needs an ffmpeg that misbehaves (a shell script before it) is not checked on Windows.
/// </summary>
[Collection("Real encodes")]
public sealed class EncodeContinuesTests
{
    private static readonly bool HasFfmpeg = Has("ffmpeg", "-h", "long") && Has("ffprobe", "-version");
    private static readonly bool CanScript = HasFfmpeg && !OperatingSystem.IsWindows();
    private static readonly ConcurrentDictionary<string, Lazy<string>> Sources = new();

    private static bool Has(string tool, params string[] args)
    {
        try { return Run(tool, args) is var said && (tool == "ffprobe" || said.Contains("-fps_mode", StringComparison.Ordinal)); }
        catch (Exception) { return false; }
    }

    private static string Run(string exe, params string[] args) => RunIn(null, exe, args);

    private static string RunIn(string? folder, string exe, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (folder is not null) start.WorkingDirectory = folder;
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException(exe + ": " + error.Result);
        return output + error.Result;
    }

    private const int Length = 24;

    private static string Make(string kind) => Sources.GetOrAdd(kind, k => new Lazy<string>(() =>
    {
        var dir = Temp.Folder();
        if (k.StartsWith("clock", StringComparison.Ordinal)) return Restarted(dir, k);
        if (k.StartsWith("edit", StringComparison.Ordinal)) return Edited(dir, k);
        if (k == "damaged") return Damaged(dir);
        string[] Video(string rate, int seconds = Length) => ["-f", "lavfi", "-i", $"testsrc2=s=640x360:r={rate}:d={seconds}"];
        string[] sound = ["-f", "lavfi", "-i", $"aevalsrc=0.3*sin(2*PI*(200+20*t)*t)|0.3*sin(2*PI*330*t):s=44100:d={Length}"];
        string[] h264 = ["-c:v", "libx264", "-preset", "ultrafast", "-bf", "2", "-g", "120", "-c:a", "aac"];
        (string name, string[] args) = k switch
        {
            // Pictures 0.7 s after the sound, 29.97 fps: no time in it is a round number
            "late picture" => ("a.mp4", (string[])["-itsoffset", "0.7", .. Video("30000/1001"), .. sound, "-map", "0:v", "-map", "1:a", .. h264]),
            // A broadcast recording: its times begin anywhere, it has no index, and its sound begins 1.3 s after its pictures
            "transport stream" => ("a.ts", [.. Video("25"), "-itsoffset", "1.3", .. sound, "-map", "0:v", "-map", "1:a", .. h264, "-t", Length.ToString(CultureInfo.InvariantCulture), "-output_ts_offset", "5000"]),
            // A phone's recording: no steady rate
            "changing rate" => ("a.mp4", [.. Video("30"), .. sound, "-vf", "select='not(mod(n,7))+gt(mod(n,5),1)'", "-fps_mode", "vfr", .. h264]),
            "rotated" or "rotated, before" => ("a.mp4", [.. Video("30"), .. sound, .. h264]),
            // The pictures begin 4.4 s after the sound, in the second part of an encode with a steady rate
            "very late picture" => ("a.mkv", ["-itsoffset", "4.4", .. Video("25"), .. sound, "-map", "0:v", "-map", "1:a", .. h264, "-t", Length.ToString(CultureInfo.InvariantCulture)]),
            // Encoded at 30 here
            "60 fps" => ("a.mp4", [.. Video("60"), .. sound, .. h264]),
            // A lecture in two languages with subtitles: the sound that is not used begins before all else
            "several tracks" => ("a.mkv", ["-itsoffset", "0.72", .. Video("25"), "-itsoffset", "0.4", .. sound, "-f", "lavfi", "-i", $"sine=300:d={Length}", "-i", Subtitles(dir),
                "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-c:s", "srt", .. h264]),
            "no sound" => ("a.mkv", [.. Video("24"), "-c:v", "libx264", "-preset", "ultrafast"]),
            "hdr" => ("a.mkv", [.. Video("25"), .. sound, "-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv", "-c:v", "ffv1", "-g", "25", "-c:a", "aac"]),
            // Slides, and clips whose last part is one frame or two, or that are one frame in all
            "slides" => ("a.mp4", [.. Video("1", 40), .. sound, .. h264]),
            "one frame" => ("a.mp4", [.. Video("30"), "-frames:v", "1", "-c:v", "libx264"]),
            "481 frames" => ("a.mp4", [.. Video("30"), .. sound, "-frames:v", "481", .. h264]),
            "482 frames" => ("a.mp4", [.. Video("30"), .. sound, "-frames:v", "482", .. h264]),
            // A recorded screen on which nothing moves for 9 s, or 13
            "still" => ("a.mp4", [.. Video("30", 40), .. sound, "-vf", "select='lt(t,6.3)+between(t,15.7,20.1)+gt(t,33)'", "-fps_mode", "vfr", .. h264]),
            // The same at 60 fps for 1.2 s, over the place where the second part ends
            "still at 60 fps" => ("a.mp4", [.. Video("60"), .. sound, "-vf", "select='not(between(t,7.5,8.7))'", "-fps_mode", "vfr", .. h264]),
            // A slide that stays on from 6 s to 18, each of its frames in the file
            "held" => ("a.mkv", [.. Video("25"), .. sound, "-vf", "select='lt(t,6)+gt(t,18)',fps=25", "-c:v", "ffv1", "-c:a", "aac"]),
            "long" => ("a.mp4", ["-f", "lavfi", "-i", "testsrc2=s=320x180:r=10:d=1800", "-f", "lavfi", "-i", "sine=d=1800", .. h264]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var path = Path.Combine(dir, name);
        Run("ffmpeg", ["-v", "error", "-y", .. args, path]);
        if (kind != "rotated") return path;
        // As a phone writes it: the pictures lie on their side, and the file says how to turn them
        var turned = Path.Combine(dir, "turned.mp4");
        Run("ffmpeg", "-v", "error", "-display_rotation", "90", "-i", path, "-c", "copy", turned);
        return turned;
    })).Value;

    /// <summary>
    /// A recording of 48 s whose clock goes back after 24 s, to 10 s, while one picture stays on (18 to 40 s): two places in it have
    /// the same time and the same picture. Its name says MP4 whatever it is.
    /// </summary>
    private static string Restarted(string dir, string kind)
    {
        string In(string name) => Path.Combine(dir, name);
        Run("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=25:d=48", "-f", "lavfi", "-i", "aevalsrc=0.3*sin(2*PI*(200+10*t)*t):s=44100:d=48",
            "-vf", "select='lt(t,18)+gt(t,40)',fps=25", "-c:v", "ffv1", "-c:a", "pcm_s16le", In("all.mkv"));
        string[] format = kind switch
        {
            "clock back, mpegts" => ["-f", "mpegts"],
            "clock back, matroska" => ["-f", "matroska"],
            _ => ["-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof"],
        };
        // With nothing lost, so that the still picture is the very same in every frame
        string[] h264 = ["-c:v", "libx264", "-preset", "ultrafast", "-qp", "0", "-bf", "2", "-g", "50", "-c:a", "aac"];
        Run("ffmpeg", ["-v", "error", "-i", In("all.mkv"), "-t", "24", .. h264, .. format, In("one")]);
        Run("ffmpeg", ["-v", "error", "-ss", "24", "-i", In("all.mkv"), .. h264, "-output_ts_offset", "10", .. format, In("two")]);
        File.WriteAllBytes(In("a.mp4"), [.. File.ReadAllBytes(In("one")), .. File.ReadAllBytes(In("two"))]);
        return In("a.mp4");
    }

    /// <summary>A file an editor trimmed: all its pictures are still in it, and its edit list says which are shown.</summary>
    private static string Edited(string dir, string kind)
    {
        // Where each piece begins in what was recorded, and its length, in seconds
        (double From, double Length)[] pieces = kind switch
        {
            "edit, end" => [(0, 17)],
            "edit, both ends" => [(4.5, 14)],
            _ => [(0, 9), (13, 9)],
        };
        var path = Path.Combine(dir, "a.mp4");
        var recorded = File.ReadAllBytes(Make("rotated, before"));
        // The unit of an edit's length is the whole file's. ffmpeg writes 1/1000 s, and 9.1 one that the sound's and the pictures' times fit in
        var whole = Unit(recorded, "mvhd"u8);
        // Its index is at the end, so nothing moves when it grows
        File.WriteAllBytes(path, Box(recorded, 0));
        // It is as long as it is meant to be for ffprobe too
        Assert.Equal(pieces.Sum(p => p.Length), double.Parse(Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "csv=p=0", path), CultureInfo.InvariantCulture), 0.1);
        return path;

        byte[] Box(ReadOnlySpan<byte> inside, long scale)
        {
            var made = new List<byte>();
            for (var at = 0; at < inside.Length;)
            {
                var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(inside[at..]);
                var name = System.Text.Encoding.ASCII.GetString(inside.Slice(at + 4, 4));
                var body = inside.Slice(at + 8, size - 8);
                // The track's own unit, which its edit list comes before
                var unit = name == "trak" ? Unit(body, "mdhd"u8) : scale;
                byte[] now = name is "moov" or "trak" or "edts" ? Box(body, unit) : name == "elst" ? List(body, scale) : body.ToArray();
                made.AddRange(Number(now.Length + 8));
                made.AddRange(inside.Slice(at + 4, 4).ToArray());
                made.AddRange(now);
                at += size;
            }
            return [.. made];
        }
        static long Unit(ReadOnlySpan<byte> inside, ReadOnlySpan<byte> header) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(inside[(inside.IndexOf(header) + 16)..]);
        byte[] List(ReadOnlySpan<byte> old, long unit)
        {
            var start = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(old[12..]);
            return [0, 0, 0, 0, .. Number(pieces.Length), .. pieces.SelectMany(p => (byte[])[.. Number((int)(p.Length * whole)), .. Number(start + (int)(p.From * unit)), 0, 1, 0, 0])];
        }
        static byte[] Number(int value)
        {
            var bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            return bytes;
        }
    }

    /// <summary>Of what was recorded from 16 s on, 1.5 s was never written: the pictures are in its index, and nothing can be decoded of them.</summary>
    private static string Damaged(string dir)
    {
        var path = Path.Combine(dir, "a.mp4");
        var bytes = File.ReadAllBytes(Make("rotated, before"));
        foreach (var line in Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,size,pos", "-of", "csv=p=0", Make("rotated, before")).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cells = line.Split(',');
            if (double.Parse(cells[0], CultureInfo.InvariantCulture) is >= 16 and < 17.5) Array.Clear(bytes, int.Parse(cells[2], CultureInfo.InvariantCulture), int.Parse(cells[1], CultureInfo.InvariantCulture));
        }
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Subtitles(string dir)
    {
        var path = Path.Combine(dir, "a.srt");
        File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:05,000\nOne\n\n2\n00:00:09,000 --> 00:00:22,000\nTwo\n");
        return path;
    }

    /// <summary>A folder's worth of one encode, and an ffmpeg that reads a file at so many times its speed.</summary>
    private sealed class Rig
    {
        public readonly string Work = Temp.Folder();
        public readonly RecordingContext Context = new();
        public readonly List<double> Shown = new();
        public readonly List<IReadOnlyList<string>> Runs = new();
        public EncodeLadderSettings Ladder = Tests.Ladder.Settings.Ladder;
        public string Encoder = "libx264";
        public string Sha = "aa";
        public double Parts = 4;
        public string Ffmpeg = "ffmpeg";
        public string Ffprobe = "ffprobe";
        public TimeSpan StallLimit = TimeSpan.FromMinutes(30);
        /// <summary>The user's pause, at any time</summary>
        public CancellationToken Pause;
        public KeptEncode? Last;
        public TimeSpan AskLimit = TimeSpan.FromMinutes(1);
        public Func<SdrPlan, EncodeLadderSettings, byte[]> Cube = HdrCubes.For;
        /// <summary>It is stopped only when this is so as well</summary>
        public Func<bool> StopWhen = () => true;
        /// <summary>Before each time ffmpeg encodes or joins</summary>
        public Action<IReadOnlyList<string>>? AtRun;

        public async Task<IReadOnlyList<string>> Encode(string source, double? stopAt = null, double? speed = null, Action<KeptEncode>? atStop = null, string? work = null)
        {
            var plain = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>((Ffmpeg, "ffprobe")));
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>((Ffmpeg, Ffprobe))) { StallLimit = StallLimit, Before = speed is { } times ? Slow(times) : [], PartSeconds = Parts, AskLimit = AskLimit, Cube = Cube, OnRun = a => { Runs.Add(a); AtRun?.Invoke(a); } };
            var info = await plain.ProbeAsync(source, default);
            var rungs = Planned(info, Ladder);
            var kept = Last = new KeptEncode(work ?? Work, Sha, Context);
            var outputs = rungs.Select(r => kept.PathOf(r.Name + ".mp4")).ToList();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Pause);
            stop.CancelAfter(TimeSpan.FromMinutes(3));
            var progress = new Now(p =>
            {
                kept.Show(p * KeptEncode.EncodeShare);
                Shown.Add(Context.LastProgress);
                if (stopAt is { } at && p >= at && StopWhen() && !stop.IsCancellationRequested)
                {
                    atStop?.Invoke(kept);
                    stop.Cancel();
                }
            });
            if (stopAt is null) await tools.EncodeAsync(source, info, rungs, outputs, Encoder, Ladder, kept, progress, stop.Token);
            else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.EncodeAsync(source, info, rungs, outputs, Encoder, Ladder, kept, progress, stop.Token));
            return outputs;
        }

        /// <summary>Every part is made, and the join is stopped.</summary>
        public async Task StopAtJoin(string source)
        {
            var runs = 0;
            using var stop = new CancellationTokenSource();
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>((Ffmpeg, "ffprobe"))) { PartSeconds = Parts, OnRun = _ => { if (++runs == 2) stop.Cancel(); } };
            var info = await tools.ProbeAsync(source, default);
            var rungs = Planned(info, Ladder);
            var kept = Last = new KeptEncode(Work, Sha, Context);
            var outputs = rungs.Select(r => kept.PathOf(r.Name + ".mp4")).ToList();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.EncodeAsync(source, info, rungs, outputs, Encoder, Ladder, kept, new Now(_ => { }), stop.Token));
        }

        /// <summary>The encode as it is without parts</summary>
        public async Task<IReadOnlyList<string>> Whole(string source, bool verify = true)
        {
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe")));
            var info = await tools.ProbeAsync(source, default);
            var rungs = Planned(info, Ladder);
            var dir = Temp.Folder();
            var outputs = rungs.Select(r => Path.Combine(dir, r.Name + ".mp4")).ToList();
            await tools.EncodeAsync(source, info, rungs, outputs, Encoder, Ladder, new Now(_ => { }), default);
            if (verify) await tools.VerifyOutputsAsync(rungs, outputs, info, Ladder, default);
            return outputs;
        }

        public async Task Verify(string source, IReadOnlyList<string> outputs)
        {
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe")));
            var info = await tools.ProbeAsync(source, default);
            var rungs = Planned(info, Ladder);
            await tools.VerifyOutputsAsync(rungs, outputs, info, Ladder, default);
            for (var i = 0; i < outputs.Count; i++) Assert.Null(info.Missing(await tools.ProbeAsync(outputs[i], default), rungs[i].Audio > 0));
        }

        /// <summary>What was said when it began again</summary>
        public string Again => string.Join("; ", Context.Entries.Where(e => e.Code == "encode_restarted").Select(e => e.Text).Append(Context.Restarted).Where(t => t is not null));

        public string[] Codes => Context.Lines.Select(l => l.Code).ToArray();

        /// <summary>An ffmpeg that does something else for some of its arguments</summary>
        public static string Script(string cases, string tool = "ffmpeg")
        {
            var path = Path.Combine(Temp.Folder(), tool);
            Temp.Script(path, $"#!/bin/sh\ncase \"$*\" in\n{cases}\nesac\nexec {tool} \"$@\"\n");
            return path;
        }

        /// <summary>The names of the parts of a run that ffmpeg finished, of the first rung</summary>
        public List<string> PartsOf(int run) => Directory.EnumerateFiles(Last!.Folder, $"r{run}-*.nut").Order().GroupBy(f => Path.GetFileName(f).Split('-')[1]).First().ToList();

        public static string[] Slow(double times) => ["-stats_period", "0.05", .. times > 0 ? (string[])["-readrate", times.ToString(CultureInfo.InvariantCulture)] : []];
    }

    private static IReadOnlyList<PlannedRung> Planned(SourceInfo info, EncodeLadderSettings ladder) =>
        ladder.Hls?.SharedAudio is null ? EncodeLadder.For(info, ladder) : EncodeStep.SharedAudioRungs(EncodeLadder.For(info, ladder), ladder);

    private sealed class Now(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Each packet's time (and whether it is a keyframe), in the order they are shown</summary>
    private static List<(double Time, bool Key)> Packets(string path, string track) =>
        Run("ffprobe", "-v", "error", "-select_streams", track, "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", path)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')).Where(c => c.Length > 1)
            .Select(c => (double.Parse(c[0], CultureInfo.InvariantCulture), c[1].StartsWith('K'))).Order().ToList();

    private static string Sound(string path) => Run("ffmpeg", "-v", "error", "-i", path, "-map", "0:a:0", "-c", "copy", "-f", "framehash", "-");

    /// <summary>The worst and the average picture of one against the other, in dB</summary>
    private static (double Worst, double Average) Likeness(string path, string other)
    {
        var said = Regex.Match(Run("ffmpeg", "-hide_banner", "-i", path, "-i", other, "-lavfi", "[0:v][1:v]psnr", "-f", "null", "-"), @"average:(\S+) min:(\S+)");
        double Of(int group) => said.Groups[group].Value == "inf" ? 100 : double.Parse(said.Groups[group].Value, CultureInfo.InvariantCulture);
        return (Of(2), Of(1));
    }

    /// <summary>
    /// Every frame shows the picture the file has at that time, whatever ffmpeg would do in one go. Each is compared with the
    /// file's own pictures around it: it is wrong when another is clearly nearer than the one that was due. (The next picture is
    /// some twenty times as far as the right one, and one the file has twice as near.)
    /// </summary>
    /// <param name="pictures">The file's pictures after a conversion that changes them, one for one; null: the file's own</param>
    /// <returns>How many show another</returns>
    private static int WrongPictures(string source, string path, string? pictures = null)
    {
        string Of(string file, string what) => Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", what, "-of", "csv=p=0", file).Split('\n')[0].Trim().Trim(',');
        // The file's times count from the first of its tracks
        var zero = double.Parse(Of(source, "format=start_time"), CultureInfo.InvariantCulture);
        var due = Packets(source, "v:0").Select(p => p.Time - zero).ToList();
        var shown = Packets(path, "v:0").Select(p => p.Time).ToList();
        var rate = Of(source, "stream=r_frame_rate").Split('/').Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
        // With a steady rate a picture is at the nearest frame, else at its own time
        var half = rate[0] / rate[1] > 31 ? 0.5 / 30 : Steady ? 0.5 * rate[1] / rate[0] : 0;
        var (from, made) = (Small(pictures ?? source), Small(path));
        Assert.Equal(due.Count, from.Count);
        Assert.Equal(shown.Count, made.Count);
        var wrong = 0;
        for (var f = 0; f < shown.Count; f++)
        {
            // Either of two when it is half way between two frames; at its own time there is only one (a file may round it to the millisecond)
            var late = Due(shown[f] + half + 0.002);
            var early = half > 0 ? Due(shown[f] + half - 0.002) : late;
            // Far enough around it to see one that is half a second off
            var around = Enumerable.Range(Math.Max(0, early - 15), Math.Min(from.Count, late + 16) - Math.Max(0, early - 15));
            // Never below 0, which the rounding of two pictures that are the same can be
            double Far(int i) => Math.Max(0, 1 - from[i].Zip(made[f], (a, b) => (double)a * b).Sum());
            if (Math.Min(Far(early), Far(late)) > 2 * around.Min(Far)) wrong++;
        }
        return wrong;

        int Due(double time) => Math.Max(0, due.FindLastIndex(t => t <= time));

        // Small, grey, and without its brightness and contrast
        static List<float[]> Small(string file)
        {
            const int size = 160 * 90;
            var raw = Path.Combine(Temp.Folder(), "small.raw");
            Run("ffmpeg", "-v", "error", "-i", file, "-map", "0:v:0", "-vf", "scale=160:90,format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", raw);
            return File.ReadAllBytes(raw).Chunk(size).Select(picture =>
            {
                var mean = picture.Average(b => (double)b);
                var length = Math.Sqrt(picture.Sum(b => (b - mean) * (b - mean)));
                return picture.Select(b => (float)((b - mean) / length)).ToArray();
            }).ToList();
        }
    }

    /// <summary>The HDR clip's pictures as SDR, one for one and with nothing lost: no encode of the app's has a part in it.</summary>
    private static async Task<string> Converted(string source)
    {
        var dir = Temp.Folder();
        var info = await new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))).ProbeAsync(source, default);
        var plan = SdrPlan.For(info.Colour);
        File.WriteAllBytes(Path.Combine(dir, HdrCubes.FileName), HdrCubes.Read(plan.Kind));
        RunIn(dir, "ffmpeg", "-v", "error", "-i", source, "-map", "0:v:0", "-vf", plan.Filters(640, 360, HdrCubes.FileName), "-fps_mode", "passthrough", "-c:v", "ffv1", "sdr.mkv");
        return Path.Combine(dir, "sdr.mkv");
    }

    /// <summary>The same encode in parts, never stopped</summary>
    private static async Task<IReadOnlyList<string>> InParts(string source)
    {
        var rig = new Rig();
        var made = await rig.Encode(source);
        Assert.Single(rig.Last!.Now.Runs);
        return made;
    }

    private static bool Steady => FfmpegMediaTools.IsSteady(Run("ffmpeg", "-version"));

    private static void Same(IReadOnlyList<string> whole, IReadOnlyList<string> joined, bool sameTimes = true)
    {
        Assert.Equal(whole.Count, joined.Count);
        for (var i = 0; i < whole.Count; i++)
        {
            var (a, b) = (Packets(whole[i], "v:0"), Packets(joined[i], "v:0"));
            // Before 7.1, ffmpeg in one go may show the last picture once more after the end, or the first once before its time
            if (Steady && a.Count == b.Count + 1) a.RemoveAt(b[0].Time - a[0].Time > 0.0015 ? 0 : a.Count - 1);
            if (sameTimes)
            {
                Assert.Equal(a.Count, b.Count);
                for (var f = 0; f < a.Count; f++) Assert.True(Math.Abs(a[f].Time - b[f].Time) < 0.0015, $"Frame {f} is at {b[f].Time}, not {a[f].Time}");
            }
        }
        if (Packets(whole[^1], "a:0").Count == 0) return;
        Assert.Equal(Sound(whole[^1]), Sound(joined[^1]));
        // And what a player makes of it: where it begins and ends, which no packet says
        static string Heard(string path) => Run("ffmpeg", "-v", "error", "-i", path, "-map", "0:a:0", "-f", "framehash", "-");
        Assert.Equal(Heard(whole[^1]), Heard(joined[^1]));
    }

    private static void NeverBack(IReadOnlyList<double> shown)
    {
        // But for how the same place is rounded when it is worked out another way
        for (var i = 1; i < shown.Count; i++) Assert.True(shown[i] >= shown[i - 1] - 1e-9, $"{shown[i - 1]} went back to {shown[i]}");
    }

    [Fact]
    public void Where_ffmpeg_is_asked_for_it_is_there() => Assert.True(HasFfmpeg || Environment.GetEnvironmentVariable("TOOLS_TESTS_NEED_FFMPEG") != "1");

    [Theory]
    [InlineData("late picture")]
    [InlineData("transport stream")]
    [InlineData("changing rate")]
    [InlineData("60 fps")]
    [InlineData("no sound")]
    [InlineData("hdr")]
    [InlineData("several tracks")]
    [InlineData("rotated")]
    [InlineData("very late picture")]
    public async Task An_encode_stopped_twice_ends_as_one_that_never_stopped(string kind)
    {
        if (!HasFfmpeg) return;
        var source = Make(kind);
        var rig = new Rig();
        var whole = rig.Whole(source);
        await rig.Encode(source, stopAt: 0.4, speed: 8);
        await rig.Encode(source, stopAt: 0.75, speed: 8);
        var joined = await rig.Encode(source);

        // 30 of 60 frames a second are chosen by time here, and by what came before in one go: the same length, not the same frames
        Same(await whole, joined, sameTimes: kind != "60 fps");
        await rig.Verify(source, joined);
        Assert.True(rig.Codes.Count(c => c == "encode_continued") == 2, string.Join(", ", rig.Codes) + "; " + rig.Again);
        Assert.Equal("", rig.Again);
        NeverBack(rig.Shown);
        // Only what was missing was encoded
        Assert.True(rig.Last!.Now.Runs.Count >= 2);
        // The parts are gone, the MP4s are there
        Assert.DoesNotContain(Directory.EnumerateFiles(rig.Last.Folder), f => f.EndsWith(".nut", StringComparison.Ordinal));
        // Each frame shows what the file does then, at the joins too
        Assert.Equal(0, WrongPictures(source, joined[^1], kind == "hdr" ? await Converted(source) : null));
        if (kind == "rotated")
        {
            var upright = await new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))).ProbeAsync(joined[^1], default);
            Assert.True(upright.Height > upright.Width, $"{upright.Width}x{upright.Height}");
        }
        // As good as one that never stopped: the worst picture of each against the other
        Alike(joined, await InParts(source));
        // And as in one go. Before 7.1 that shows some pictures too early when the rate changes (the test below)
        if (kind is "late picture" or "no sound" or "hdr" or "several tracks" or "rotated" or "very late picture" || (kind == "changing rate" && !Steady)) Alike(joined, await whole);
    }

    private static void Alike(IReadOnlyList<string> joined, IReadOnlyList<string> other)
    {
        var (worst, average) = Likeness(joined[^1], other[^1]);
        Assert.True(worst > 30 && average > 38, $"worst {worst} dB, average {average} dB");
    }

    /// <summary>The comparison itself: a picture that stays on for some frames too long, and all after it late, is seen; the right ones are not.</summary>
    [Theory]
    [InlineData("hdr", 1)]
    [InlineData("no sound", 1)]
    [InlineData("no sound", 8)]
    public async Task Pictures_that_are_late_are_seen(string kind, int frames)
    {
        if (!HasFfmpeg) return;
        var source = Make(kind);
        var pictures = kind == "hdr" ? await Converted(source) : source;
        var made = (await InParts(source))[^1];
        Assert.Equal(0, WrongPictures(source, made, pictures));
        // A picture that is the very one it should be is not wrong either
        Assert.Equal(0, WrongPictures(source, pictures, pictures));
        var late = Path.Combine(Temp.Folder(), "late.mkv");
        var (rate, all) = kind == "hdr" ? (25, 25 * Length) : (24, 24 * Length);
        Run("ffmpeg", "-v", "error", "-i", made, "-an", "-vf", $"loop={frames}:1:300,setpts=N/{rate}/TB,trim=end_frame={all}", "-fps_mode", "passthrough", "-c:v", "ffv1", late);
        // Not every one: two pictures that follow each other may be nearly the same once they are encoded
        Assert.InRange(WrongPictures(source, late, pictures), (all - 300) / 2, all - 298);
    }

    /// <summary>
    /// Why the two are not compared there: ffmpeg's own steady rate shows the next picture a frame early where the file has none.
    /// Should that change, this fails, and the encode in one go can be compared again.
    /// </summary>
    [Fact]
    public async Task Before_7_1_an_encode_in_one_go_shows_pictures_early_and_one_in_parts_does_not()
    {
        if (!HasFfmpeg || !Steady) return;
        var source = Make("changing rate");
        Assert.InRange(WrongPictures(source, (await new Rig().Whole(source))[^1]), 60, 180);
        Assert.Equal(0, WrongPictures(source, (await InParts(source))[^1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pictures_shown_when_the_file_has_others_are_never_joined(bool stopped)
    {
        if (!CanScript) return;
        var source = Make("changing rate");
        // The right number of frames at the right times, of an ffmpeg from before 7.1, and in every five some show another picture
        const string old = "-version) echo 'ffmpeg version 7.0.2'; echo 'libavformat    61.  1.100 / 61.  1.100'; exit 0;;";
        const string shift = """
            *framehash*) for a; do shift; case "$a" in *source_fps*) a=$(printf %s "$a" | sed "s/source_fps,30)':start_time=0,/source_fps,30)':start_time=0,shuffleframes=1 2 3 4 0,/;s/source_fps,30)',/source_fps,30)',shuffleframes=1 2 3 4 0,/");; esac; set -- "$@" "$a"; done;;
            """;
        var rig = new Rig { Ffmpeg = Rig.Script(old + "\n" + shift) };
        if (stopped)
        {
            var normal = rig.Ffmpeg;
            var slow = Path.Combine(Temp.Folder(), "ffmpeg");
            Temp.Script(slow, File.ReadAllText(normal).Replace("exec ffmpeg", "exec ffmpeg -stats_period 0.05 -readrate 8", StringComparison.Ordinal));
            rig.Ffmpeg = slow;
            await rig.Encode(source, stopAt: 0.6);
            rig.Ffmpeg = normal;
        }
        var made = await rig.Encode(source);
        Assert.True(rig.Last!.Now.Whole);
        Assert.Contains("a picture was encoded that the file does not have then", rig.Again, StringComparison.Ordinal);
        await rig.Verify(source, made);
    }

    [Fact]
    public async Task At_60_fps_the_pictures_keep_up_with_the_files_own()
    {
        if (!HasFfmpeg) return;
        var source = Make("60 fps");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        var joined = await rig.Encode(source);
        var info = await new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))).ProbeAsync(joined[^1], default);
        Assert.Equal(30, info.Fps, 1);
        Assert.Equal(Length * 30, Packets(joined[^1], "v:0").Count);
    }

    [Fact]
    public async Task After_a_crash_it_goes_on_from_what_was_on_the_disk()
    {
        if (!HasFfmpeg) return;
        var source = Make("late picture");
        var rig = new Rig();
        var reopened = Temp.Folder();
        // The folder as it is in the middle of a run: nothing was told that it ends
        await rig.Encode(source, stopAt: 0.6, speed: 8, atStop: kept =>
        {
            var to = Directory.CreateDirectory(Path.Combine(reopened, KeptEncode.FolderName)).FullName;
            foreach (var file in Directory.EnumerateFiles(kept.Folder)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            // The last line of the list was being written
            var list = Directory.EnumerateFiles(to, "*-frames.txt").Single();
            File.AppendAllText(list, "0,      99999,      99");
        });
        var shown = rig.Context.LastProgress;
        var again = new Rig();
        var joined = await again.Encode(source, work: reopened);

        Assert.Contains("encode_continued", again.Codes);
        Assert.True(again.Shown[0] >= shown - 0.1, $"{shown} before, {again.Shown[0]} after");
        Same(await again.Whole(source), joined);
        // The first run of the reopened app did not begin at the file's beginning
        Assert.Contains("-ss", again.Runs[0]);
    }

    [Fact]
    public async Task Stopped_while_the_parts_are_joined_nothing_is_encoded_again()
    {
        if (!HasFfmpeg) return;
        var source = Make("late picture");
        var rig = new Rig();
        await rig.StopAtJoin(source);

        rig.Runs.Clear();
        var joined = await rig.Encode(source);
        // Nor is its sound: it was made beside the pictures
        Assert.DoesNotContain(rig.Runs, r => r.Contains("framehash") || r.Contains("aac"));
        Same(await rig.Whole(source), joined);

        // And once they are joined, not even that
        rig.Runs.Clear();
        await rig.Encode(source);
        Assert.Empty(rig.Runs);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("settings")]
    [InlineData("encoder")]
    [InlineData("not_kept")]
    public async Task Another_file_or_other_settings_begin_again_and_say_why(string why)
    {
        if (!HasFfmpeg || (!CanScript && why is "encoder" or "not_kept")) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        Assert.True(rig.Context.LastProgress > 0.4);
        // Everything the row shows from here on
        var row = new List<double>();
        rig.Context.OnProgress = row.Add;

        if (why == "source") (rig.Sha, source) = ("bb", Make("changing rate"));
        if (why == "settings") rig.Ladder = rig.Ladder with { Video = rig.Ladder.Video with { Crf = rig.Ladder.Video.Crf + 5 } };
        if (why == "encoder") rig.Ffmpeg = Other("echo 'ffmpeg version 99.9 Copyright'; exit 0", "-version");
        if (why == "not_kept") rig.Ffmpeg = Other("exit 0", "-hide_banner -muxers");
        var made = await rig.Encode(source);

        Assert.Equal(why, rig.Context.Restarted);
        Assert.Equal([why], rig.Context.Entries.Single(e => e.Code == "encode_restarted").Args);
        Assert.DoesNotContain("encode_continued", rig.Codes);
        // Back to 0 once, where it says why, and never again
        var back = row.IndexOf(0);
        Assert.InRange(back, 0, 1);
        NeverBack(row.Skip(back).ToList());
        await rig.Verify(source, made);

        static string Other(string answer, string to)
        {
            var path = Path.Combine(Temp.Folder(), "ffmpeg");
            Temp.Script(path, $"#!/bin/sh\n[ \"$*\" = \"{to}\" ] && {{ {answer}; }}\nexec ffmpeg \"$@\"\n");
            return path;
        }
    }

    [Theory]
    [InlineData("part")]
    [InlineData("list")]
    public async Task Parts_that_were_damaged_are_never_joined(string what)
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.7, speed: 8);
        // The state is counted at the next start, so it is started and stopped once more
        await rig.Encode(source, stopAt: 0.72, speed: 8);
        var folder = rig.Last!.Folder;
        if (what == "part")
        {
            var part = Directory.EnumerateFiles(folder, "*.nut").Order().First();
            var bytes = File.ReadAllBytes(part);
            File.WriteAllBytes(part, bytes[..(bytes.Length / 2)]);
        }
        else
        {
            // The pictures it had read are not those it reads now
            foreach (var list in Directory.EnumerateFiles(folder, "*-frames.txt")) File.WriteAllLines(list, File.ReadAllLines(list).Select(l => l.StartsWith('#') ? l : l[..^4] + "0000"));
        }
        var made = await rig.Encode(source);
        Assert.Equal("unusable", rig.Context.Restarted);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task Other_settings_of_the_sound_begin_again_as_well()
    {
        if (!HasFfmpeg) return;
        var source = Make("late picture");
        var rig = new Rig();
        // All is joined, its sound with it, and only the packaging was left
        var first = Sound((await rig.Encode(source))[0]);
        rig.Ladder = rig.Ladder with { Rungs = rig.Ladder.Rungs.Select(r => r with { Audio = r.Audio / 2 }).ToList() };
        var made = await rig.Encode(source);
        Assert.Equal("settings", rig.Context.Restarted);
        Assert.NotEqual(first, Sound(made[0]));
        Same(await rig.Whole(source), made);
    }

    [Theory]
    [InlineData("zeros")]
    [InlineData("cut short")]
    public async Task What_was_kept_and_cannot_be_read_begins_again_and_says_why(string how)
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        // The power went while it was written
        var state = rig.Last!.PathOf("kept.json");
        var bytes = File.ReadAllBytes(state);
        File.WriteAllBytes(state, how == "zeros" ? new byte[bytes.Length] : bytes[..(bytes.Length / 2)]);
        var made = await rig.Encode(source);
        Assert.Equal("unusable", rig.Context.Restarted);
        Assert.DoesNotContain("encode_continued", rig.Codes);
        Same(await rig.Whole(source), made);
        // Nothing of the old parts is left
        Assert.DoesNotContain(Directory.EnumerateFiles(rig.Last!.Folder), f => f.EndsWith(".nut", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_files_encoded_at_once_go_on_each_from_its_own()
    {
        if (!HasFfmpeg) return;
        var both = new[] { (Rig: new Rig(), Source: Make("no sound")), (Rig: new Rig(), Source: Make("late picture")) };
        await Task.WhenAll(both.Select(b => b.Rig.Encode(b.Source, stopAt: 0.5, speed: 8)));
        var made = await Task.WhenAll(both.Select(b => b.Rig.Encode(b.Source)));
        for (var i = 0; i < 2; i++)
        {
            Assert.Contains("encode_continued", both[i].Rig.Codes);
            Assert.Equal("", both[i].Rig.Again);
            NeverBack(both[i].Rig.Shown);
            Same(await both[i].Rig.Whole(both[i].Source), made[i]);
            Assert.Equal(0, WrongPictures(both[i].Source, made[i][^1]));
        }
    }

    /// <summary>
    /// Where a time is not one place in the file, no place in it is searched for. (Of an MKV or MP4 whose clock goes back ffmpeg leaves out
    /// what comes at a time it has had, in one go as well.)
    /// </summary>
    [Theory]
    [InlineData("clock back, mpegts", 0.72, 1200, false)]
    [InlineData("clock back, matroska", 0.944, 851, true)]
    [InlineData("clock back, mp4", 0.94, 601, true)]
    // Stopped before it goes back, which nothing says yet: what is joined is right all the same
    [InlineData("clock back, mp4", 0.75, 601, null)]
    public async Task A_file_whose_clock_goes_back_is_read_from_its_start(string kind, double stopAt, int frames, bool? seen)
    {
        if (!HasFfmpeg) return;
        var source = Make(kind);
        // The recording goes on at 22 or 24 s, where ffmpeg finds the later of two places. In the others no part ends where the clock
        // goes back: ffmpeg moves one picture there, and the encode would begin again
        var rig = new Rig { Parts = kind == "clock back, mpegts" ? 2 : 10 };
        var whole = rig.Whole(source, verify: false);
        await rig.Encode(source, stopAt, speed: 4);
        var joined = await rig.Encode(source);
        Assert.Contains("encode_continued", rig.Codes);
        Assert.True(rig.Again.Length == 0, rig.Again);
        if (seen is { } back)
        {
            Assert.DoesNotContain(rig.Runs, r => r.Contains("-ss"));
            Assert.Equal(back, rig.Last!.Now.NoSearch);
        }
        // Every picture that one go has, to its end
        Assert.InRange(Packets(joined[^1], "v:0").Count, frames - 1, frames + 1);
        // Before 7.1 one go shows up to three pictures again where the clock goes back; in parts, never stopped, it does not
        Same(Steady && frames == 601 ? await InParts(source) : await whole, joined);
    }

    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", true)]
    [InlineData("matroska,webm", true)]
    [InlineData("mpegts", false)]
    [InlineData("mpeg", false)]
    [InlineData("avi", false)]
    [InlineData("", false)]
    public void A_place_is_searched_for_only_in_formats_with_one_clock(string format, bool one) =>
        Assert.Equal(one, FfmpegMediaTools.HasOneClock(new SourceInfo(640, 360, 0, 25, true, 48) { Format = format }));

    [Fact]
    public async Task What_the_file_is_goes_by_its_bytes()
    {
        if (!HasFfmpeg) return;
        var info = await new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))).ProbeAsync(Make("clock back, mpegts"), default);
        Assert.Equal("mpegts", info.Format);
    }

    [Fact]
    public async Task A_still_picture_is_no_place_to_go_on_from()
    {
        if (!HasFfmpeg) return;
        var source = Make("held");
        var rig = new Rig();
        // All it had read beyond its last whole part is the one picture
        await rig.Encode(source, stopAt: 0.56, speed: 8);
        var joined = await rig.Encode(source);
        Assert.Contains("encode_continued", rig.Codes);
        Assert.Equal("", rig.Again);
        Assert.DoesNotContain(rig.Runs, r => r.Contains("-ss"));
        Assert.InRange(Packets(joined[^1], "v:0").Count, Length * 25, (Length * 25) + 1);
        Same(await rig.Whole(source), joined);
    }

    [Theory]
    [InlineData("abcdefghijklmn", 10)]
    [InlineData("aaaaaaaaaaaaab", 14)]
    [InlineData("aaaaaaaaaaaaabcd", 14)]
    [InlineData("abbbbbbbbbbbbb", 10)]
    [InlineData("abc", 3)]
    [InlineData("aaaaaaaaaaaaaa", 14)]
    public void Frames_are_compared_until_the_picture_has_changed(string pictures, int frames) =>
        Assert.Equal(frames, FfmpegMediaTools.ToCompare(pictures.Select((p, i) => ((long)i, p.ToString())).ToList()));

    /// <summary>What an editor trimmed away is still in the file, and no loss: an encode of it goes on as any other.</summary>
    [Theory]
    [InlineData("edit, end", 17)]
    [InlineData("edit, both ends", 14)]
    [InlineData("edit, middle", 18)]
    // And pictures nobody can decode are as missing in one go
    [InlineData("damaged", 24)]
    public async Task Pictures_that_one_go_does_not_show_either_are_no_loss(string kind, int seconds)
    {
        if (!HasFfmpeg) return;
        var source = Make(kind);
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.45, speed: 8);
        var joined = await rig.Encode(source);
        Assert.Contains("encode_continued", rig.Codes);
        Assert.True(rig.Again.Length == 0, rig.Again);
        NeverBack(rig.Shown);
        // The file's own marks tell of a trimmed one; only for a damaged one is it all decoded to know
        Assert.Equal(kind == "damaged", rig.Runs.Any(r => r.Any(a => a.EndsWith("-shown.txt", StringComparison.Ordinal))));
        var frames = Packets(joined[^1], "v:0").Count;
        Assert.InRange(frames, (seconds * 30) - (kind == "damaged" && !Steady ? 130 : 3), (seconds * 30) + 3);
        Same(await rig.Whole(source, verify: false), joined);
    }

    /// <summary>
    /// The app's own list of frames is right in all it says, and still not all of the file is in it: only the file itself tells.
    /// </summary>
    [Theory]
    // It ends early, and ends well
    [InlineData("late picture", """exec ffmpeg -t 5 "$@";;""")]
    [InlineData("no sound", """exec ffmpeg -t 5 "$@";;""")]
    [InlineData("edit, end", """exec ffmpeg -t 5 "$@";;""")]
    [InlineData("damaged", """exec ffmpeg -t 5 "$@";;""")]
    // Two seconds are left out
    [InlineData("no sound", """for a; do shift; a=$(printf %s "$a" | sed "s/\(trim=start=[0-9.]*\),/\1,select='not(between(t,16,18))',/"); set -- "$@" "$a"; done;;""")]
    public async Task Pictures_that_were_lost_are_never_passed_over(string kind, string how)
    {
        if (!CanScript) return;
        var source = Make(kind);
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        rig.Ffmpeg = Rig.Script("*\"-ss \"*framehash*) " + how);
        // Begun again, and stopped once more: it goes on, and does not begin again a second time
        rig.StopWhen = () => rig.Again.Length > 0;
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        Assert.Contains("the file has pictures that were not encoded", rig.Again, StringComparison.Ordinal);
        Assert.Equal("unusable", rig.Context.Restarted);
        rig.Context.Restarted = null;
        var made = await rig.Encode(source);
        Assert.Single(rig.Context.Entries, e => e.Code == "encode_restarted");
        Assert.Null(rig.Context.Restarted);
        Assert.Equal(2, rig.Codes.Count(c => c == "encode_continued"));
        Assert.False(rig.Last!.Now.Whole);
        Same(await rig.Whole(source, verify: false), made);
    }

    /// <summary>
    /// Pictures were lost, and ffmpeg ends well but early where it is asked what one go would show: that answer is not believed.
    /// </summary>
    [Theory]
    // Two seconds are left out, and that reading ends before them: the file is cut short ("partial file"), it lists nothing, or only the start
    [InlineData("between(t,16,18)", """for a; do shift; [ "$a" = "SOURCE" ] && a="CUT"; set -- "$@" "$a"; done;;""")]
    [InlineData("between(t,16,18)", """exit 0;;""")]
    [InlineData("between(t,16,18)", """exec ffmpeg -t 5 "$@";;""")]
    // All of it is read, and only the start listed
    [InlineData("between(t,16,18)", """for a; do shift; [ "$a" = wrapped_avframe ] && set -- "$@" wrapped_avframe -t && a=5; set -- "$@" "$a"; done;;""")]
    // The end is left out, and that reading ends at the same place: the pictures begin at 0.7 s
    [InlineData("gt(t,19)", """exec ffmpeg -t 18.3 "$@";;""")]
    public async Task An_answer_that_ended_early_does_not_pass_over_what_was_lost(string lost, string how)
    {
        if (!CanScript) return;
        var source = Make("late picture");
        var cut = Path.Combine(Temp.Folder(), "cut.mp4");
        Run("ffmpeg", "-v", "error", "-i", source, "-c", "copy", "-movflags", "+faststart", cut);
        using (var half = File.OpenWrite(cut)) half.SetLength(half.Length / 2);
        Assert.Contains("partial file", Run("ffmpeg", "-i", cut, "-map", "0:v", "-c", "copy", "-f", "null", "-"), StringComparison.Ordinal);
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        rig.Ffmpeg = Rig.Script($"""
            *-shown.txt*) {how.Replace("SOURCE", source, StringComparison.Ordinal).Replace("CUT", cut, StringComparison.Ordinal)}
            *"-ss "*framehash*) for a; do shift; a=$(printf %s "$a" | sed "s/\(trim=start=[0-9.]*\),/\1,select='not({lost})',/"); set -- "$@" "$a"; done;;
            """);
        var made = await rig.Encode(source);
        Assert.Contains(rig.Runs, r => r.Any(a => a.EndsWith("-shown.txt", StringComparison.Ordinal)));
        Assert.Contains("the file has pictures that were not encoded", rig.Again, StringComparison.Ordinal);
        Same(await rig.Whole(source, verify: false), made);
    }

    /// <summary>ffprobe reads all of a big file on a slow disk: where that takes too long the file is decoded, and a pause is a pause.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_whose_marks_take_too_long_to_read_is_decoded(bool paused)
    {
        if (!CanScript) return;
        var source = Make("edit, end");
        using var pause = new CancellationTokenSource();
        var asked = Path.Combine(Temp.Folder(), "asked");
        var rig = new Rig { Ffprobe = Rig.Script($"*packet=pts_time,flags*) : > '{asked}'; exec sleep 120;;", "ffprobe") };
        await rig.Encode(source, stopAt: 0.45, speed: 8);
        if (paused)
        {
            rig.Pause = pause.Token;
            var encode = rig.Encode(source);
            while (!File.Exists(asked) && !encode.IsCompleted) await Task.Delay(20);
            await pause.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encode);
            rig.Pause = default;
            rig.Ffprobe = "ffprobe";
        }
        else rig.StallLimit = TimeSpan.FromSeconds(6);
        var made = await rig.Encode(source);
        Assert.True(File.Exists(asked));
        Assert.Equal(!paused, rig.Runs.Any(r => r.Any(a => a.EndsWith("-shown.txt", StringComparison.Ordinal))));
        Assert.True(rig.Again.Length == 0, rig.Again);
        NeverBack(rig.Shown);
        Same(await rig.Whole(source, verify: false), made);
    }

    /// <summary>The clock goes back where the middle was cut out, so it was read from the start already: what is lost then is made in one go.</summary>
    [Fact]
    public async Task Pictures_that_were_lost_after_a_cut_in_the_middle_are_made_in_one_go()
    {
        if (!CanScript) return;
        var source = Make("edit, middle");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        // Two seconds are left out
        rig.Ffmpeg = Rig.Script("""*"trim=start="*framehash*) for a; do shift; a=$(printf %s "$a" | sed "s/\(trim=start=[0-9.]*\),/\1,select='not(between(t,13,15))',/"); set -- "$@" "$a"; done;;""");
        var made = await rig.Encode(source);
        Assert.Contains("the file has pictures that were not encoded", rig.Again, StringComparison.Ordinal);
        Assert.Single(rig.Context.Entries, e => e.Code == "encode_restarted");
        Assert.True(rig.Last!.Now.Whole);
        Same(await rig.Whole(source, verify: false), made);
    }

    [Fact]
    public void A_gap_in_what_was_made_is_seen_and_a_picture_that_cannot_be_decoded_is_none()
    {
        var file = Enumerable.Range(0, 250).Select(i => i / 25.0).ToList();
        List<double> Without(int from, int count) => file.Where((_, i) => i < from || i >= from + count).ToList();
        Assert.Null(FfmpegMediaTools.Missing(file, file, 0.002));
        // In the order they are sent, and a little beside
        Assert.Null(FfmpegMediaTools.Missing(file.OrderBy(t => t * 7 % 1).ToList(), file.Select(t => t + 0.001).ToList(), 0.002));
        Assert.Null(FfmpegMediaTools.Missing(file, Without(100, 5), 0.002));
        Assert.Equal(4, FfmpegMediaTools.Missing(file, Without(100, 15), 0.002));
        Assert.Equal(9, FfmpegMediaTools.Missing(file, Without(225, 25), 0.002));
        // What an edit leaves out before the first
        Assert.Null(FfmpegMediaTools.Missing(file, Without(0, 60), 0.002));
        // Slides: each counts
        var slides = Enumerable.Range(0, 20).Select(i => (double)i).ToList();
        Assert.Equal(7, FfmpegMediaTools.Missing(slides, slides.Where(t => t != 7).ToList(), 0.002));
        Assert.Equal(19, FfmpegMediaTools.Missing(slides, slides.Where(t => t != 19).ToList(), 0.002));
        // Nothing new for a while is no gap
        var still = file.Where(t => t is < 2 or > 8).ToList();
        Assert.Null(FfmpegMediaTools.Missing(still, still, 0.002));
        Assert.Equal(0, FfmpegMediaTools.Missing(file, [], 0.002));
    }

    [Fact]
    public async Task A_state_that_cannot_be_written_does_not_end_the_encode()
    {
        if (!HasFfmpeg) return;
        var source = Make("late picture");
        var rig = new Rig();
        // From the first run on, in every save
        rig.AtRun = _ => Directory.CreateDirectory(rig.Last!.PathOf("kept.json.new"));
        var made = await rig.Encode(source);
        Assert.Equal("", rig.Again);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task A_state_that_cannot_be_written_for_a_moment_is_written_after_it()
    {
        var kept = new KeptEncode(Temp.Folder(), "aa", new RecordingContext());
        kept.Begin(new EncodeKey("aa", "s", "libx264", "8", SourceDecoding.Default), 100, whole: false);
        var inTheWay = Directory.CreateDirectory(kept.PathOf("kept.json.new"));
        Assert.False(kept.Save());
        kept.Reach(0.4);
        var gone = Task.Run(async () =>
        {
            await Task.Delay(60);
            inTheWay.Delete();
        });
        Assert.True(kept.Save());
        await gone;
        Assert.Equal(0.4, new KeptEncode(Path.GetDirectoryName(kept.Folder)!, "aa", new RecordingContext()).Now.Reached);
    }

    [Fact]
    public async Task The_sound_is_made_beside_the_pictures_and_the_row_moves_while_it_is_made_afterwards()
    {
        if (!HasFfmpeg) return;
        var source = Make("late picture");
        var never = new Rig();
        await never.Encode(source);
        // One reading of the file, and a join that makes nothing
        Assert.Equal(2, never.Runs.Count);
        Assert.Contains("aac", never.Runs[0]);
        Assert.DoesNotContain("aac", never.Runs[1]);
        Assert.DoesNotContain(source, never.Runs[1]);

        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        rig.Runs.Clear();
        rig.Shown.Clear();
        // Stopped while the sound is made, which has to be done from the start
        await rig.Encode(source, stopAt: 0.97, speed: 8);
        Assert.Equal(2, rig.Runs.Count);
        Assert.DoesNotContain("aac", rig.Runs[0]);
        Assert.Contains("aac", rig.Runs[1]);
        Assert.True(rig.Shown.Count(p => p is > KeptEncode.PicturesShare + 0.001 and < KeptEncode.EncodeShare) >= 5, string.Join(", ", rig.Shown));
        // Then only that is made again
        rig.Runs.Clear();
        var joined = await rig.Encode(source);
        Assert.Equal(2, rig.Runs.Count);
        Assert.DoesNotContain("segment", rig.Runs[0]);
        NeverBack(rig.Shown);
        Assert.Equal("", rig.Again);
        Same(await rig.Whole(source), joined);
    }

    [Fact]
    public async Task Another_table_for_HDR_begins_again()
    {
        if (!HasFfmpeg) return;
        var source = Make("hdr");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        // An app with a new table, whose settings say nothing else
        rig.Cube = (plan, settings) => [.. "# another\n"u8, .. HdrCubes.For(plan, settings)];
        var made = await rig.Encode(source);
        Assert.Equal("settings", rig.Context.Restarted);
        Assert.DoesNotContain("encode_continued", rig.Codes);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task Frames_at_other_times_than_the_list_says_are_never_joined()
    {
        if (!CanScript) return;
        var source = Make("no sound");
        // Every frame is there, and from the 200th on the encoder has them one place later than the list
        var rig = new Rig { Ffmpeg = Rig.Script("""*framehash*) for a; do shift; a=$(printf %s "$a" | sed "s/\[v0e\]null/[v0e]setpts='PTS+if(gte(N,200),1\/24\/TB,0)'/"); set -- "$@" "$a"; done;;""") };
        rig.Ladder = OneRung().Ladder;
        var made = await rig.Encode(source);
        Assert.Contains("frames that were encoded", rig.Again, StringComparison.Ordinal);
        Assert.Contains("The parts hold", rig.Again, StringComparison.Ordinal);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task A_part_with_one_frame_at_another_time_than_the_list_says_is_encoded_again()
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = OneRung();
        await rig.Encode(source, stopAt: 0.7, speed: 8);
        // In the middle of the second part, so that neither its number of frames nor its ends tell
        var list = rig.Last!.FramesPath(1);
        var lines = File.ReadAllLines(list);
        var at = Array.FindIndex(lines, l => !l.StartsWith('#')) + 150;
        var next = lines[at + 1].Split(',');
        var moved = lines[at].Split(',');
        (moved[1], moved[2]) = (next[1], next[2]);
        lines[at] = string.Join(',', moved);
        File.WriteAllLines(list, lines);
        var joined = await rig.Encode(source);
        Assert.Equal("", rig.Again);
        Assert.Single(rig.Last!.Now.Runs[0].Parts);
        Same(await rig.Whole(source), joined);
    }

    [Theory]
    // One frame is lost, or from one place on all are late
    [InlineData("noise=drop='eq(n,100)'", "were joined of")]
    [InlineData("setts=pts='PTS+if(gte(N,100),0.02/TB,0)'", "of the joined video is at another time")]
    public async Task What_was_joined_is_held_against_the_list(string change, string said)
    {
        if (!CanScript) return;
        var source = Make("no sound");
        var rig = new Rig { Ffmpeg = Rig.Script($$"""*joined.mp4*) for a; do shift; [ "$a" = -movflags ] && set -- "$@" -bsf:v "{{change}}"; set -- "$@" "$a"; done;;""") };
        rig.Ladder = OneRung().Ladder;
        var made = await rig.Encode(source);
        Assert.True(rig.Again.Contains(said, StringComparison.Ordinal), rig.Again);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task A_part_damaged_while_the_others_are_made_is_never_joined()
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = OneRung();
        await rig.Encode(source, stopAt: 0.6, speed: 8);
        // After the parts were looked at, and with every frame still in its place
        rig.AtRun = args =>
        {
            if (!args.Contains("segment") || rig.Runs.Count != 2) return;
            var part = rig.PartsOf(1)[1];
            var bytes = File.ReadAllBytes(part);
            Array.Clear(bytes, bytes.Length / 2 / 4096 * 4096, 4096);
            File.WriteAllBytes(part, bytes);
        };
        var made = await rig.Encode(source);
        Assert.Contains("damaged while the others were made", rig.Again, StringComparison.Ordinal);
        var whole = await rig.Whole(source);
        Same(whole, made);
        Assert.True(Likeness(made[0], whole[0]).Worst > 30);
    }

    [Fact]
    public async Task A_run_that_reads_the_first_frame_right_and_others_wrong_is_not_trusted()
    {
        if (!CanScript) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        // Wherever it goes on, its fourth and fifth frame change places
        rig.Ffmpeg = Rig.Script("""*framehash*) for a; do shift; a=$(printf %s "$a" | sed "s/\(trim=start=[0-9.]*\),/\1,shuffleframes=0 1 2 4 3,/"); set -- "$@" "$a"; done;;""");
        var made = await rig.Encode(source);
        Assert.Contains("does not read as it did before", rig.Again, StringComparison.Ordinal);
        Same(await rig.Whole(source), made);
    }

    /// <summary>One rung, so that no other tells how many frames a part should have</summary>
    private static Rig OneRung() => new() { Ladder = Tests.Ladder.Settings.Ladder with { Rungs = Tests.Ladder.Settings.Ladder.Rungs.Take(1).ToList() } };

    [Theory]
    [InlineData("cut short")]
    [InlineData("cut short and not noticed by its hash")]
    [InlineData("a page of zeros")]
    public async Task A_part_that_was_damaged_is_encoded_again_and_what_was_before_it_is_kept(string how)
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = OneRung();
        await rig.Encode(source, stopAt: 0.75, speed: 8);
        var parts = rig.PartsOf(1);
        Assert.True(parts.Count >= 4, $"{parts.Count} parts");
        var bytes = File.ReadAllBytes(parts[1]);
        if (how == "a page of zeros") Array.Clear(bytes, bytes.Length / 2 / 4096 * 4096, 4096);
        else bytes = bytes[..(bytes.Length * 8 / 10)];
        File.WriteAllBytes(parts[1], bytes);
        if (how.EndsWith("hash", StringComparison.Ordinal))
        {
            // As if it had been so from the first: its frames' times tell
            rig.Last!.Now.Hashes[Path.GetFileName(parts[1])] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            rig.Last.Save();
        }
        Assert.True(rig.Shown[^1] > 0.6);
        var row = new List<double>();
        rig.Context.OnProgress = row.Add;
        var joined = await rig.Encode(source);
        Assert.Equal([1, 2], rig.Last!.Now.Runs.Select(r => r.Number));
        Assert.Single(rig.Last.Now.Runs[0].Parts);
        Assert.Equal("", rig.Again);
        // The row goes back to what is left, as the log says, and only on from there
        var percent = double.Parse(rig.Context.Entries.Single(e => e.Code == "encode_continued").Args[0], CultureInfo.InvariantCulture);
        Assert.InRange(percent, 5, 30);
        var least = row.IndexOf(row.Min());
        Assert.InRange(row[least], percent / 100, (percent + 1) / 100);
        NeverBack(row[least..]);
        var whole = await rig.Whole(source);
        Same(whole, joined);
        Assert.True(Likeness(joined[0], whole[0]).Worst > 30);
    }

    [Fact]
    public async Task A_part_damaged_after_all_were_made_is_encoded_again()
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = OneRung();
        // Every part is made, and the join is stopped
        await rig.StopAtJoin(source);
        Assert.True(rig.Last!.Now.Ended);
        var part = rig.PartsOf(1)[2];
        File.WriteAllBytes(part, File.ReadAllBytes(part)[..^3000]);
        var joined = await rig.Encode(source);
        Assert.Equal(2, rig.Last!.Now.Runs[0].Parts.Count);
        Assert.Equal("", rig.Again);
        Same(await rig.Whole(source), joined);
    }

    [Fact]
    public async Task Parts_of_another_encoder_by_the_same_name_are_never_joined()
    {
        if (!CanScript) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        // The driver, or the encoder's library, is another now: ffmpeg says the same of itself, and the streams' headers differ
        rig.Ffmpeg = Rig.Script("""
            *framehash*) for a; do shift; [ "$a" = -sc_threshold:v:0 ] && set -- "$@" -coder:v:0 vlc; set -- "$@" "$a"; done;;
            """);
        rig.Runs.Clear();
        var made = await rig.Encode(source);
        Assert.Equal("encoder", rig.Context.Restarted);
        // It was seen by the first part, and the encode that began again is in parts too
        Assert.Contains(rig.Context.Entries, e => e.Code == "encode_restarted" && e.Text.Contains("stream header", StringComparison.Ordinal));
        Assert.False(rig.Last!.Now.Whole);
        await rig.Verify(source, made);
        Assert.True(Likeness(made[^1], (await rig.Whole(source))[^1]).Worst > 30);
    }

    [Theory]
    [InlineData("slides")]
    [InlineData("one frame")]
    [InlineData("481 frames")]
    [InlineData("482 frames")]
    [InlineData("still")]
    public async Task Parts_of_a_few_frames_are_joined_as_well(string kind)
    {
        if (!HasFfmpeg) return;
        var source = Make(kind);
        var rig = new Rig();
        if (kind != "one frame") await rig.Encode(source, stopAt: 0.4, speed: 8);
        var joined = await rig.Encode(source);
        Assert.Equal("", rig.Again);
        Assert.True(rig.Last!.Now.Joined);
        // Since 7.1 a stretch this still has no keyframes, in one go or in parts
        var whole = await rig.Whole(source, verify: kind != "still");
        Same(whole, joined);
        if (kind != "one frame") Assert.Equal(0, WrongPictures(source, joined[^1]));
        Assert.True(Likeness(joined[^1], (await InParts(source))[^1]).Worst > 30);
        // As in the test above: a still stretch has no pictures of its own for a while
        if (kind != "still" || !Steady) Assert.True(Likeness(joined[^1], whole[^1]).Worst > 30);
    }

    [Fact]
    public async Task Above_30_fps_it_goes_on_in_a_still_stretch()
    {
        if (!HasFfmpeg) return;
        var source = Make("still at 60 fps");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.45, speed: 8);
        // The run ended in or after the stretch, and its last whole part ends in it
        Assert.Equal(2, rig.PartsOf(1).Count(f => rig.Last!.Now.Hashes.ContainsKey(Path.GetFileName(f))));
        var joined = await rig.Encode(source);
        Assert.Contains("encode_continued", rig.Codes);
        Assert.Equal("", rig.Again);
        Assert.Equal(2, rig.Last!.Now.Runs.Count);
        Assert.Equal(Length * 30, Packets(joined[^1], "v:0").Count);
        await rig.Verify(source, joined);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Where_ffmpeg_keeps_a_steady_rate_a_still_stretch_keeps_its_keyframes(bool stopped)
    {
        if (!CanScript) return;
        var source = Make("still");
        // ffmpeg 7.0 and earlier, by what it says of itself
        var rig = new Rig { Ffmpeg = Rig.Script("-version) echo 'ffmpeg version 7.0.2'; echo 'libavformat    61.  1.100 / 61.  1.100'; exit 0;;") };
        if (stopped)
        {
            var slow = Path.Combine(Temp.Folder(), "ffmpeg");
            Temp.Script(slow, File.ReadAllText(rig.Ffmpeg).Replace("exec ffmpeg", "exec ffmpeg -stats_period 0.05 -readrate 8", StringComparison.Ordinal));
            (var normal, rig.Ffmpeg) = (rig.Ffmpeg, slow);
            await rig.Encode(source, stopAt: 0.5);
            rig.Ffmpeg = normal;
        }
        var joined = await rig.Encode(source);
        Assert.Equal("", rig.Again);
        if (stopped) Assert.Contains("encode_continued", rig.Codes);
        var keys = Packets(joined[^1], "v:0").Where(p => p.Key).Select(p => p.Time).ToList();
        Assert.True(keys.Zip(keys.Skip(1), (a, b) => b - a).Max() <= 4.05);
        await rig.Verify(source, joined);
    }

    [Theory]
    [InlineData("libavformat    59. 16.100 / 59. 16.100", true)]
    [InlineData("libavformat    61.  1.100 / 61.  1.100", true)]
    [InlineData("libavformat    61.  7.100 / 61.  7.100", false)]
    [InlineData("libavformat    62.  3.100 / 62.  3.100", false)]
    [InlineData("", true)]
    public void The_steady_rate_goes_by_the_library_that_writes_the_file(string version, bool steady) =>
        Assert.Equal(steady, FfmpegMediaTools.IsSteady(version));

    [Theory]
    [InlineData("*-version*) exit 1;;")]
    [InlineData("*-muxers*) sleep 4; exit 1;;")]
    public async Task An_ffmpeg_too_busy_to_say_what_it_is_costs_nothing(string silent)
    {
        if (!CanScript) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.5, speed: 8);
        rig.Ffmpeg = Rig.Script(silent);
        rig.AskLimit = TimeSpan.FromSeconds(2);
        var joined = await rig.Encode(source);
        Assert.Contains("encode_continued", rig.Codes);
        Assert.Equal("", rig.Again);
        Same(await rig.Whole(source), joined);
    }

    [Fact]
    public async Task A_joined_file_that_was_cut_short_is_not_used()
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = new Rig();
        var made = await rig.Encode(source);
        File.WriteAllBytes(made[0], File.ReadAllBytes(made[0])[..^1000]);
        made = await rig.Encode(source);
        Assert.Equal("unusable", rig.Context.Restarted);
        Same(await rig.Whole(source), made);
    }

    [Fact]
    public async Task A_file_the_site_turns_out_to_have_leaves_nothing_behind()
    {
        if (!HasFfmpeg) return;
        var rig = new StepRig(Make("late picture"));
        await rig.Pause(0.5);
        Assert.True(rig.OnDisk > 0);
        rig.Item.AlreadyImported = true;
        Assert.Equal(StepResult.AlreadyUploaded, await rig.Run());
        Assert.False(Directory.Exists(rig.Folder));
    }

    [Fact]
    public async Task A_share_that_stops_half_way_costs_only_what_was_not_finished()
    {
        if (!CanScript) return;
        var source = Make("late picture");
        var rig = new Rig();
        // The share gives the first half of the file, and ffmpeg ends well with it
        var half = Path.Combine(Temp.Folder(), "ffmpeg");
        Temp.Script(half, """
            #!/bin/sh
            case "$*" in
              *framehash*) ffmpeg -t 13 "$@"; echo '[in#0 @ 0x1] [error] Error during demuxing: Operation timed out' >&2;;
              *) exec ffmpeg "$@";;
            esac
            """);
        rig.Ffmpeg = half;
        var error = await Assert.ThrowsAsync<LocalEncodeException>(() => rig.Encode(source));
        Assert.Equal("source_read", error.Code);

        // Its copy on this computer: the same file, elsewhere
        rig.Ffmpeg = "ffmpeg";
        var copy = Path.Combine(Temp.Folder(), "source.mp4");
        File.Copy(source, copy);
        rig.Runs.Clear();
        var joined = await rig.Encode(copy);
        Assert.Contains("-ss", rig.Runs[0]);
        Same(await rig.Whole(source), joined);
    }

    [Fact]
    public async Task While_the_share_is_gone_what_was_made_stays()
    {
        if (!CanScript) return;
        var source = Make("late picture");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.6, speed: 8);
        var gone = Path.Combine(Temp.Folder(), "ffmpeg");
        Temp.Script(gone, """
            #!/bin/sh
            case "$*" in
              *framehash*) echo '[in#0 @ 0x1] [error] Error opening input: Input/output error' >&2; exit 251;;
              *) exec ffmpeg "$@";;
            esac
            """);
        rig.Ffmpeg = gone;
        Assert.Equal("source_read", (await Assert.ThrowsAsync<LocalEncodeException>(() => rig.Encode(source))).Code);
        Assert.Equal("", rig.Again);

        rig.Ffmpeg = "ffmpeg";
        Same(await rig.Whole(source), await rig.Encode(source));
        Assert.Equal("", rig.Again);
    }

    [Fact]
    public async Task A_run_that_was_cut_off_before_it_was_compared_is_compared_at_the_next_start()
    {
        if (!HasFfmpeg) return;
        var source = Make("no sound");
        var rig = new Rig();
        await rig.Encode(source, stopAt: 0.4, speed: 8);
        await rig.Encode(source, stopAt: 0.8, speed: 8);
        // The second run read other pictures, and the app was gone before it was seen
        var state = rig.Last!.Now;
        var list = rig.Last.FramesPath(state.Open!.Value);
        File.WriteAllLines(list, File.ReadAllLines(list).Select(l => l.StartsWith('#') ? l : l[..^4] + "0000"));
        var joined = await rig.Encode(source);
        Assert.Equal([1, 3], rig.Last!.Now.Runs.Select(r => r.Number));
        Same(await rig.Whole(source), joined);
        Assert.Equal("", rig.Again);
    }

    [Fact]
    public async Task A_long_file_goes_on_near_its_end()
    {
        if (!HasFfmpeg) return;
        var source = Make("long");
        var rig = new Rig { Parts = 20 };
        await rig.Encode(source, stopAt: 0.8, speed: 0);
        Assert.True(rig.Shown[^1] >= 0.8 * KeptEncode.EncodeShare);
        var joined = await rig.Encode(source);
        var from = double.Parse(rig.Runs[1][rig.Runs[1].ToList().IndexOf("-ss") + 1], CultureInfo.InvariantCulture);
        Assert.True(from > 1800 * 0.6, $"from {from} s");
        Same(await rig.Whole(source), joined);
        NeverBack(rig.Shown);
    }

    /// <summary>The system's own encoder, where this computer has one that works: a runner in the cloud may not.</summary>
    [Fact]
    public async Task The_systems_encoder_goes_on_too()
    {
        var encoder = OperatingSystem.IsMacOS() ? "h264_videotoolbox" : OperatingSystem.IsWindows() ? "h264_mf" : null;
        if (!HasFfmpeg || encoder is null) return;
        var source = Make("late picture");
        var rig = new Rig { Encoder = encoder };
        IReadOnlyList<string> whole;
        try { whole = await rig.Whole(source); }
        catch (LocalEncodeException ex)
        {
            Console.WriteLine($"{encoder} does not encode this in one go here either, so it is not tested: {ex.Message}");
            return;
        }
        await rig.Encode(source, stopAt: 0.5, speed: 4);
        var joined = await rig.Encode(source);
        Console.WriteLine($"{encoder}: {string.Join(", ", rig.Codes)}; {rig.Again}");
        Assert.Contains("encode_continued", rig.Codes);
        Assert.Equal("", rig.Again);
        Same(whole, joined);
        await rig.Verify(source, joined);
        Assert.Equal(0, WrongPictures(source, joined[^1]));
    }

    /// <summary>The whole step over a file that is encoded for real, with a server that asks for one rung</summary>
    private sealed class StepRig
    {
        public readonly string Root = Temp.Folder();
        public readonly RecordingContext Context = new();
        public readonly QueueItem Item;
        public long Free = long.MaxValue;
        /// <summary>Called when a rung has been packaged</summary>
        public Action? Packaged;
        private readonly RenditionServer _server = new();

        public StepRig(string source)
        {
            var dir = Temp.Folder();
            File.Copy(source, Path.Combine(dir, "lesson" + Path.GetExtension(source)));
            Item = QueueItem.For(FolderScanner.Scan(dir, false, null).Videos[0], "b1", "ch1", DateTimeOffset.UtcNow);
            Item.Sha256 = Temp.Sha(Item.Video.Path);
            Item.FingerprintHash = new string('c', 64);
            Item.VideoChecked = Item.VideoProbed = true;
        }

        public string Folder => Path.Combine(Root, Item.Id);
        public string Parts => Path.Combine(Folder, KeptEncode.FolderName);
        public long OnDisk => Directory.Exists(Folder) ? new DirectoryInfo(Folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;

        public async Task<StepResult> Run(double? stopAt = null)
        {
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))) { Before = stopAt is null ? [] : Rig.Slow(8), PartSeconds = 4 };
            var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), _server);
            var step = new EncodeStep(api, new Uri("https://videos.api.example"), tools, new Packager(() => Packaged?.Invoke()), Root, "Tools test", null, _ => Free);
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            Context.OnProgress = p => { if (p >= stopAt) stop.Cancel(); };
            return await step.RunAsync(Item, Context, stop.Token);
        }

        public Task Pause(double at) => Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(at));
    }

    private sealed class Packager(Action then) : IRenditionPackager
    {
        public async Task PackageAsync(string mp4, string outputDirectory, int segmentSeconds, CancellationToken ct)
        {
            await new FakePackager().PackageAsync(mp4, outputDirectory, segmentSeconds, ct);
            then();
        }
    }

    [Fact]
    public async Task A_leftover_that_cannot_be_deleted_does_not_cost_the_encode()
    {
        if (!HasFfmpeg) return;
        var rig = new StepRig(Make("late picture"));
        FileStream? held = null;
        // Something else has them open, or the folder can no longer be written to
        rig.Packaged = () =>
        {
            if (OperatingSystem.IsWindows()) held ??= new FileStream(Path.Combine(rig.Parts, "kept.json"), FileMode.Open, FileAccess.Read, FileShare.None);
            else File.SetUnixFileMode(rig.Parts, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        };
        try
        {
            Assert.Equal(StepResult.Done, await rig.Run());
            Assert.NotEmpty(Directory.EnumerateFiles(rig.Parts));
        }
        finally
        {
            held?.Dispose();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(rig.Parts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.NotEmpty(rig.Item.Renditions!.Files);
        Assert.DoesNotContain(rig.Context.Lines, l => l.Code == "encode_failed");
        // The step asked again is done, and does not look at what was left
        Assert.Equal(StepResult.Done, await rig.Run());
        Assert.DoesNotContain(rig.Context.Lines, l => l.Code is "encode_restarted" or "encode_continued");
    }

    [Fact]
    public async Task A_paused_file_goes_on_and_leaves_nothing_behind()
    {
        if (!HasFfmpeg) return;
        var rig = new StepRig(Make("late picture"));
        await rig.Pause(0.5);
        Assert.Equal([KeptEncode.FolderName], Directory.EnumerateFileSystemEntries(rig.Folder).Select(Path.GetFileName));
        Assert.Null(rig.Item.Renditions);

        var lowest = 1.0;
        var run = rig.Run();
        rig.Context.OnProgress = p => lowest = Math.Min(lowest, p);
        Assert.Equal(StepResult.Done, await run);
        Assert.True(lowest >= 0.5, $"It showed {lowest}");
        Assert.Contains(rig.Context.Lines, l => l.Code == "encode_continued");
        Assert.NotEmpty(rig.Item.Renditions!.Files);
        Assert.False(Directory.Exists(rig.Parts) && Directory.EnumerateFileSystemEntries(rig.Parts).Any());
    }

    /// <summary>The queue itself: paused from its page while two files encode, closed, and opened again</summary>
    [Fact]
    public async Task Paused_from_the_queue_and_opened_again_each_file_goes_on()
    {
        if (!HasFfmpeg) return;
        var (folder, home) = (Temp.Folder(), Temp.Folder());
        File.Copy(Make("late picture"), Path.Combine(folder, "one.mp4"));
        File.Copy(Make("changing rate"), Path.Combine(folder, "two.mp4"));
        var work = new WorkFolders(Path.Combine(home, "renditions"), Path.Combine(home, "transcripts"));
        ImportQueue Open(bool slow)
        {
            var tools = new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))) { Before = slow ? Rig.Slow(3) : [], PartSeconds = 4 };
            var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), new RenditionServer());
            var steps = ImportQueueTests.All(new ScriptedStep(ImportStepKind.Hash, (item, _, _) =>
            {
                (item.Sha256, item.FingerprintHash) = (Temp.Sha(item.Video.Path), new string('c', 64));
                return Task.FromResult(StepResult.Done);
            })).Select(s => s.Kind == ImportStepKind.Encode ? new EncodeStep(api, new Uri("https://videos.api.example"), tools, new FakePackager(), work.Renditions, "Tools test") : s);
            var queue = new ImportQueue(Path.Combine(home, "queue.json"), steps, work: work);
            queue.SetParallel(ImportStepKind.Encode, 2);
            return queue;
        }
        static StepState Encode(QueueItem item) => item.Steps.Single(s => s.Kind == ImportStepKind.Encode);
        static async Task Until(ImportQueue queue, Func<bool> done) => await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return done();
        });

        Dictionary<string, double> before;
        using (var queue = Open(slow: true))
        {
            queue.Add(FolderScanner.Scan(folder, false, null).Videos.Select(v => QueueItem.For(v, "b1", "ch1", DateTimeOffset.UtcNow)).ToList());
            await Until(queue, () => queue.Items.All(i => Encode(i).Status == StepStatus.Running && i.Progress > 0.45));
            queue.PauseAll(queue.Items.Select(i => i.Id).ToHashSet());
            await Until(queue, () => queue.Items.All(i => Encode(i).Status == StepStatus.Pending));
            before = queue.Items.ToDictionary(i => i.Id, i => i.Progress);
        }
        Assert.All(before, b => Assert.True(KeptEncode.IsIn(Path.Combine(work.Renditions, b.Key))));
        // The faster one may have had all its parts by the time the other was far enough: then nothing is left to encode
        var ended = before.Keys.Where(id => new KeptEncode(Path.Combine(work.Renditions, id), "", new RecordingContext()).Now.Ended).ToHashSet();

        using (var queue = Open(slow: false))
        {
            queue.Pump();
            Assert.All(queue.Items, i => Assert.Equal(ItemPhase.Paused, i.Phase));
            var least = new ConcurrentDictionary<string, double>();
            queue.Changed += id =>
            {
                // The start itself is told before the encode has looked at what is kept
                if (queue.Items.FirstOrDefault(i => i.Id == id) is { Progress: > 0 } item && Encode(item).Status == StepStatus.Running) least.AddOrUpdate(item.Id, item.Progress, (_, p) => Math.Min(p, item.Progress));
            };
            queue.ResumeAll(before.Keys.ToHashSet());
            await Until(queue, () => queue.Items.All(i => Encode(i).Status == StepStatus.Done));
            foreach (var item in queue.Items)
            {
                Assert.True(least[item.Id] >= before[item.Id] - 0.01, $"It showed {least[item.Id]} after {before[item.Id]}");
                Assert.True(ended.Contains(item.Id) || queue.LogLines(item).Any(l => l.Code == "encode_continued"), $"{before[item.Id]}: {string.Join(", ", queue.LogLines(item).Select(l => l.Text))}");
                Assert.DoesNotContain(queue.LogLines(item), l => l.Code is "encode_restarted" or "encode_failed");
                Assert.Null(item.EncodeRestarted);
            }
        }
    }

    [Fact]
    public async Task What_is_kept_counts_as_room_already_taken()
    {
        if (!HasFfmpeg) return;
        var rig = new StepRig(Make("late picture"));
        await rig.Pause(0.6);
        var kept = rig.OnDisk;
        Assert.True(kept > 0);
        var info = await new FfmpegMediaTools(_ => Task.FromResult<(string, string)?>(("ffmpeg", "ffprobe"))).ProbeAsync(rig.Item.Video.Path, default);
        var all = EncodeStep.Estimate(info, Planned(info, Tests.Ladder.Settings.Ladder));

        // Not enough for all of it, but for what is missing
        rig.Free = EncodeStep.SpaceMargin + all - (kept / 2);
        Assert.Equal(StepResult.Done, await rig.Run());
        Assert.Contains(rig.Context.Lines, l => l.Code == "encode_continued");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_a_full_disk_or_left_to_the_server_nothing_is_kept(bool server)
    {
        if (!HasFfmpeg) return;
        var rig = new StepRig(Make("late picture"));
        await rig.Pause(0.5);
        Assert.True(rig.OnDisk > 0);
        if (server) rig.Item.ServerEncodes = true;
        else rig.Free = EncodeStep.SpaceMargin + 1000;
        Assert.Equal(StepResult.Skipped, await rig.Run());
        if (!server) Assert.Contains(rig.Context.Entries, e => e.Code == "encode_failed" && e.Args[0] == "disk_space");
        Assert.False(Directory.Exists(rig.Folder));
    }

    [Fact]
    public void The_start_keeps_the_parts_of_files_that_go_on_and_of_no_others()
    {
        var root = Path.Combine(Temp.Folder(), "app", "renditions");
        string Folder(bool parts)
        {
            var id = Guid.NewGuid().ToString("N");
            var dir = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
            File.WriteAllText(Path.Combine(dir, "source.mp4"), "x");
            Directory.CreateDirectory(Path.Combine(dir, "360p"));
            if (parts) new KeptEncode(dir, "aa", new RecordingContext()).Begin(new EncodeKey("aa", "s", "libx264", "8", SourceDecoding.Default), 100, whole: false);
            else Directory.CreateDirectory(Path.Combine(dir, KeptEncode.FolderName));
            return id;
        }
        var (goesOn, toServer, never) = (Folder(true), Folder(true), Folder(false));
        WorkFiles.Sweep(root, new HashSet<string> { goesOn, toServer, never }, new HashSet<string> { goesOn, never });

        Assert.Equal([KeptEncode.FolderName], Directory.EnumerateFileSystemEntries(Path.Combine(root, goesOn)).Select(Path.GetFileName));
        Assert.True(KeptEncode.IsIn(Path.Combine(root, goesOn)));
        Assert.False(Directory.Exists(Path.Combine(root, toServer)));
        Assert.False(Directory.Exists(Path.Combine(root, never)));
    }

    /// <summary>As the app starts: its loop runs, and clears up before anything else</summary>
    [Fact]
    public async Task The_app_started_again_keeps_the_parts_of_a_paused_file()
    {
        var (folder, home) = (Temp.Folder(), Temp.Folder());
        foreach (var name in new[] { "paused.mp4", "server.mp4" }) File.WriteAllText(Path.Combine(folder, name), name);
        var work = new WorkFolders(Path.Combine(home, "app", "renditions"), Path.Combine(home, "app", "transcripts"));
        ImportQueue Open() => new(Path.Combine(home, "queue.json"), ImportQueueTests.All(), work: work);
        string Of(QueueItem item) => Path.Combine(work.Renditions, item.Id);
        using (var queue = Open())
        {
            var items = FolderScanner.Scan(folder, false, null).Videos.Select(v => QueueItem.For(v, "b1", "ch1", DateTimeOffset.UtcNow)).ToList();
            foreach (var item in items) item.ServerEncodes = item.Video.Path.EndsWith("server.mp4", StringComparison.Ordinal);
            queue.Add(items);
            queue.PauseAll(queue.Items.Select(i => i.Id).ToHashSet());
            foreach (var item in queue.Items)
            {
                Directory.CreateDirectory(Of(item));
                File.WriteAllText(Path.Combine(Of(item), "source.mp4"), "x");
                new KeptEncode(Of(item), "aa", new RecordingContext()).Begin(new EncodeKey("aa", "s", "libx264", "8", SourceDecoding.Default), 100, whole: false);
            }
        }
        using (var queue = Open())
        {
            var paused = queue.Items.Single(i => !i.ServerEncodes);
            var server = queue.Items.Single(i => i.ServerEncodes);
            Assert.True(KeptEncode.IsIn(Of(server)));
            queue.Start();
            await Temp.WaitUntil(() => !Directory.Exists(Of(server)) && !File.Exists(Path.Combine(Of(paused), "source.mp4")));
            Assert.True(KeptEncode.IsIn(Of(paused)));
            Assert.Equal(ItemPhase.Paused, paused.Phase);
        }
    }

    [Fact]
    public async Task An_encoder_that_failed_for_the_file_is_not_tried_again_after_a_stop()
    {
        var dir = Temp.Folder();
        var context = new RecordingContext();
        var key = new EncodeKey("aa", "s", "h264_nvenc", "8", SourceDecoding.Default);
        static Task<string?> Pick(IReadOnlySet<string> not) => Task.FromResult<string?>(not.Contains("h264_nvenc") ? "libx264" : "h264_nvenc");

        var kept = new KeptEncode(dir, "aa", context);
        var tried = new HashSet<string>();
        Assert.Equal("h264_nvenc", await kept.PickAsync(tried, Pick));
        kept.Begin(key, 100, whole: false);
        kept.Reach(0.3);
        kept.EncoderFailed(["h264_nvenc"]);
        Assert.Equal("encoder_failed", context.Restarted);
        Assert.Equal(0, context.LastProgress);
        kept.Begin(key with { Encoder = "libx264" }, 100, whole: false);
        kept.Reach(0.5);
        kept.Save();

        // The app is opened again: it goes on with the encoder that worked, at the percentage that was shown
        kept = new KeptEncode(dir, "aa", context);
        Assert.Equal("libx264", await kept.PickAsync(tried, Pick));
        Assert.Contains("h264_nvenc", tried);
        context.Restarted = null;
        kept.Begin(key with { Encoder = "libx264" }, 100, whole: false);
        Assert.Null(context.Restarted);
        Assert.Equal(0.5, context.LastProgress);
    }

    [Fact]
    public void A_damaged_file_goes_on_as_it_was_being_read()
    {
        var dir = Temp.Folder();
        var kept = new KeptEncode(dir, "aa", new RecordingContext());
        kept.Begin(new EncodeKey("aa", "s", "libx264", "7.1", SourceDecoding.SplitFrames), 100, whole: false);
        Assert.Equal(SourceDecoding.SplitFrames, new KeptEncode(dir, "aa", new RecordingContext()).Decoding);
        Assert.Null(new KeptEncode(dir, "bb", new RecordingContext()).Decoding);
    }
}
