using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>
/// The encode that can be stopped and go on (<see cref="KeptEncode"/>): the same command as <see cref="Arguments"/>, but each
/// rung's video is written in parts that begin with a keyframe. At the end the parts are joined without encoding them again, and
/// the sound is made there in one piece from the whole file, so that it has no joins at all.
/// </summary>
public sealed partial class FfmpegMediaTools
{
    /// <summary>
    /// Added to every time in the parts. Pictures that are shown later than they are sent have a time before the first one's:
    /// below zero ffmpeg would move all of a part's times to make room, and the parts would no longer meet.
    /// </summary>
    private const int Offset = 100;

    /// <summary>How far before the next frame reading begins; the last: from the start of the file, which needs no seeking at all.</summary>
    private static readonly double[] SeekBack = [2, 10, 60, double.PositiveInfinity];

    /// <summary>How many frames must be the same before a run that goes on is trusted (or all there are)</summary>
    private const int FramesToCompare = 10;

    private readonly ConcurrentDictionary<string, Task<bool>> _parts = new(StringComparer.Ordinal);

    /// <summary>How long a part is, in seconds; the default goes by the video's length</summary>
    internal double? PartSeconds { get; init; }

    /// <summary>ffmpeg's arguments for each run, for the tests</summary>
    internal Action<IReadOnlyList<string>>? OnRun { get; init; }

    public async Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, KeptEncode kept, IProgress<double> progress, CancellationToken ct)
    {
        var (ffmpeg, ffprobe) = await Paths(ct).ConfigureAwait(false);
        string? device;
        lock (_stateLock) device = _vaapiDevice;
        source = Path.GetFullPath(source);
        // The whole command but for the names and the place it begins at: a new version of the app that asks for something else begins anew
        var told = string.Join('\n', PartArguments("", info, rungs, encoder, settings, device, 0, PartLength(info, settings), null));
        var parts = info.Seconds > 0 && await CanEncodePartsAsync(ffmpeg, ct).ConfigureAwait(false);
        var key = new EncodeKey(kept.Source, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(told))), encoder, await VersionAsync(ffmpeg).ConfigureAwait(false), info.Decoding);
        // Parts of this very encode could not be used before: not again
        var refused = parts && kept.IsWhole(key);
        kept.Begin(key, info.Seconds, whole: !parts || refused, refused ? "unusable" : "not_kept");
        if (!parts || refused)
        {
            await EncodeAsync(source, info, rungs, outputs, encoder, settings, progress, ct).ConfigureAwait(false);
            return;
        }
        try
        {
            await EncodePartsAsync(ffmpeg, ffprobe, source, info, rungs, outputs, encoder, settings, device, kept, progress, ct).ConfigureAwait(false);
        }
        catch (UnusablePartsException)
        {
            // Never a video with a fault at a join: it is made again in one go, as it always was
            kept.StartAgain("unusable");
            kept.Begin(key, info.Seconds, whole: true);
            await EncodeAsync(source, info, rungs, outputs, encoder, settings, progress, ct).ConfigureAwait(false);
        }
    }

    private sealed class UnusablePartsException(string why) : Exception(why);

    /// <summary>Where a run goes on: the frame's place in the list, its time, and the times it is counted from.</summary>
    internal sealed record PartStart(double At, double First, double Tick, double Back);

    private double PartLength(SourceInfo info, EncodeLadderSettings settings)
    {
        // A stop costs at most about one part. A long file is not to be thousands of them
        var seconds = PartSeconds ?? Math.Clamp(info.Seconds / 100, 10, 30);
        return Math.Max(1, Math.Round(seconds / settings.GopSeconds)) * settings.GopSeconds;
    }

    /// <summary>ffmpeg 5.1 or later, with what this needs of it.</summary>
    private async Task<bool> CanEncodePartsAsync(string ffmpeg, CancellationToken ct)
    {
        long written = 0;
        try { written = File.GetLastWriteTimeUtc(ffmpeg).Ticks; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        async Task<bool> Ask()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var muxers = await RunAsync(ffmpeg, ["-hide_banner", "-muxers"], null, limit.Token).ConfigureAwait(false);
                bool Has(string name) => muxers.Output.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var n, ..] && n == name);
                if (!Has("nut") || !Has("segment") || !Has("framehash")) return false;
                var help = await RunAsync(ffmpeg, ["-hide_banner", "-h", "long"], null, limit.Token).ConfigureAwait(false);
                return help.Output.Contains("-fps_mode", StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is OperationCanceledException or LocalEncodeException)
            {
                return false;
            }
        }
        return await _parts.GetOrAdd(ffmpeg + "|" + written.ToString(CultureInfo.InvariantCulture), _ => Ask()).WaitAsync(ct).ConfigureAwait(false);
    }

    private static string Seconds(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);

    /// <summary>One run: every rung's video in parts, and the list of the frames. It runs in the parts' folder, so its names have no path.</summary>
    /// <param name="from">Null: from the beginning</param>
    internal static IReadOnlyList<string> PartArguments(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, string encoder, EncodeLadderSettings settings, string? vaapiDevice, int run, double partSeconds, PartStart? from)
    {
        // The pictures' own command, with nothing of the sound and its files: one list of options for both ways to encode
        var video = Arguments(source, info with { HasAudio = false }, rungs, rungs.Select(r => r.Name).ToList(), encoder, settings, vaapiDevice).ToList();
        var input = video.IndexOf("-i");
        var graph = video.IndexOf("-filter_complex") + 1;
        var chain = video[graph];
        var before = "";
        double grid = 0;
        if (from is not null)
        {
            var seek = double.IsInfinity(from.Back) ? 0 : Math.Max(0, from.At - from.Back);
            // The file's own times again after a seek, and nothing before the frame it goes on with: a time is rounded to the
            // nearest tick, so that frame may be up to half of one earlier
            before = $"setpts=PTS+{Seconds(seek)}/TB,trim=start={Seconds(from.At - (from.Tick / 2))},";
            if (seek > 0)
            {
                video.InsertRange(input, ["-ss", Seconds(seek)]);
                graph += 2;
            }
            // Keyframes stay where they would have been
            var since = from.At - from.First;
            grid = since - (settings.GopSeconds * Math.Floor((since / settings.GopSeconds) + 1e-6));
        }
        // By time, not by what came before: a run that goes on takes the same frames of a 60 fps file as one that never stopped
        if (EncodeLadder.CappedFps(info, settings) is { } fps) before += "fps=" + fps.ToString(CultureInfo.InvariantCulture) + ",";
        chain = chain.Replace("[0:v]", "[0:v]" + before, StringComparison.Ordinal);
        // The first rung's pictures as its encoder gets them, for the list
        var end = chain.IndexOf("[v0o]", StringComparison.Ordinal);
        var upload = chain[..end].EndsWith(",hwupload", StringComparison.Ordinal) ? "hwupload" : "null";
        if (upload == "hwupload") chain = chain.Remove(end - ",hwupload".Length, ",hwupload".Length);
        chain = chain.Replace("[v0o]", $",split=2[list][v0e];[v0e]{upload}[v0o]", StringComparison.Ordinal);
        video[graph] = chain;

        var args = new List<string>();
        args.AddRange(video.Take(graph + 1));
        args.AddRange(["-map", "[list]", "-c:v", "rawvideo", "-fps_mode", "vfr", "-flush_packets", "1", "-f", "framehash", "-hash", "murmur3", KeptEncode.FramesName(run)]);
        var at = graph + 1;
        for (var i = 0; i < rungs.Count; i++)
        {
            var end1 = video.IndexOf("-movflags", at);
            var options = video.GetRange(at, end1 - at);
            // -r would choose the frames by what came before; the filter has done it
            // Below, vfr: each frame at the file's own time, as an MP4 has it by default since ffmpeg 7.1 (before, frames were
            // shown twice to fill a steady rate)
            if (options.IndexOf("-r:v:0") is var r and >= 0) options.RemoveRange(r, 2);
            if (grid > 0) options = options.Select(o => o.Replace("expr:gte(t,", $"expr:gte(t+{Seconds(grid)},", StringComparison.Ordinal)).ToList();
            args.AddRange(options);
            args.AddRange([
                "-fps_mode", "vfr", "-output_ts_offset", Offset.ToString(CultureInfo.InvariantCulture),
                "-f", "segment", "-segment_format", "nut", "-segment_time", Seconds(partSeconds),
                "-segment_list", KeptEncode.ListName(run, rungs[i].Name), "-segment_list_type", "csv", "-segment_list_flags", "+live", "-segment_list_size", "0",
                KeptEncode.PartPattern(run, rungs[i].Name),
            ]);
            at = end1 + 3;
        }
        // The file's times count from the first of the tracks that are read: the sound is one of them, as in the whole encode
        if (info.HasAudio) args.AddRange(["-map", "0:a:0", "-c:a", "copy", "-f", "null", "-"]);
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        return args;
    }

    private async Task EncodePartsAsync(string ffmpeg, string ffprobe, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, string? device, KeptEncode kept, IProgress<double> progress, CancellationToken ct)
    {
        var state = kept.Now;
        if (state.Joined)
        {
            if (outputs.All(File.Exists)) return;
            throw new UnusablePartsException("A joined file is gone");
        }
        var hdr = SdrPlan.For(info.Colour) is { IsHdr: true } plan ? HdrCubes.For(plan, settings) : null;
        // What the run that was cut short had finished
        if (state.Open is not null) await CountAsync(ffprobe, rungs, kept, ended: false, ct).ConfigureAwait(false);
        if (!state.Ended)
        {
            var made = Frames(kept, state.Runs);
            var next = made.Frames.Count;
            // What the last run had read beyond its last whole part
            var beyond = next == 0 ? [] : FrameList.Read(kept.FramesPath(state.Runs[^1].Number))!.Frames.Skip(state.Runs[^1].Frames()).ToList();
            if (next > 0)
            {
                var percent = Math.Floor(100 * KeptEncode.EncodeShare * Math.Clamp(beyond[0].Pts * made.Tick / info.Seconds, 0, 1)).ToString(CultureInfo.InvariantCulture);
                kept.Log(LogLevel.Info, "encode_continued", $"Encoding goes on from {percent}%", percent);
            }
            for (var attempt = 0; ; attempt++)
            {
                if (next > 0 && attempt == SeekBack.Length) throw new UnusablePartsException("The file does not read as it did before");
                var from = next == 0 ? null : new PartStart(beyond[0].Pts * made.Tick, made.Time(0), made.Tick, SeekBack[attempt]);
                // Reading from the start is the same whatever the distance
                if (from is not null && !double.IsInfinity(from.Back) && from.Back >= from.At) continue;
                if (await RunPartsAsync(ffmpeg, source, info, rungs, encoder, settings, device, hdr, kept, from, beyond, progress, ct).ConfigureAwait(false)) break;
            }
            await CountAsync(ffprobe, rungs, kept, ended: true, ct).ConfigureAwait(false);
        }
        await JoinAsync(ffmpeg, ffprobe, source, info, rungs, outputs, encoder, kept, ct).ConfigureAwait(false);
        progress.Report(1);
    }

    /// <returns>False: it did not read the same pictures where it went on, so nothing of it is used</returns>
    private async Task<bool> RunPartsAsync(string ffmpeg, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, string encoder, EncodeLadderSettings settings, string? device, byte[]? hdr, KeptEncode kept, PartStart? from, List<(long Pts, string Hash)> beyond, IProgress<double> progress, CancellationToken ct)
    {
        var state = kept.Now;
        // A number of its own: a copy of ffmpeg that outlived the app may still write the last one's files
        var run = ++state.LastRun;
        state.Open = run;
        kept.Save();
        if (hdr is not null) await File.WriteAllBytesAsync(kept.PathOf(HdrCubes.FileName), hdr, ct).ConfigureAwait(false);
        var args = PartArguments(source, info, rungs, encoder, settings, device, run, PartLength(info, settings), from);
        OnRun?.Invoke(args);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(StallLimit);
        // Only what the check below has not read yet
        var compared = from is null;
        var same = true;
        var tail = new FrameTail(kept.FramesPath(run));
        long furthest = 0;
        void Look(bool ended)
        {
            tail.Read();
            if (!compared && (ended || tail.First.Count >= Math.Min(beyond.Count, FramesToCompare)))
            {
                compared = true;
                same = Meets(beyond, tail.First);
                if (!same) stop.Cancel();
            }
        }
        void OnLine(string line)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > furthest)
            {
                furthest = us;
                if (same) stop.CancelAfter(StallLimit);
            }
            if (!line.StartsWith("progress=", StringComparison.Ordinal)) return;
            Look(ended: false);
            if (same && compared && tail.Tick > 0 && tail.Last is { } last)
            {
                var done = Math.Clamp(last * tail.Tick / info.Seconds, 0, 1);
                kept.Reach(done * KeptEncode.EncodeShare);
                progress.Report(done);
            }
        }
        int code;
        string error;
        try
        {
            (code, _, error) = await RunAsync(ffmpeg, args, OnLine, stop.Token, kept.Folder).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!same) return false;
            throw await StalledAsync(source, "ffmpeg", StallLimit, "ffmpeg_failed", ct).ConfigureAwait(false);
        }
        if (from is not null) Look(ended: true);
        else tail.Read();
        // It read nothing at all: a share that is gone says so, and what is kept waits for it
        var nothing = from is not null && tail.First.Count == 0;
        var gone = nothing && StoppedLine(source, error, await _source.IsNetworkAsync(source, ct).ConfigureAwait(false)) is not null;
        // Else a place it cannot read from says nothing of the file: from further back, and at last from the start
        if (!same && !gone && !(nothing && code != 0 && double.IsInfinity(from!.Back))) return false;
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () =>
        {
            // Whether it read the pictures to their end; the sound is made, and measured, where the parts are joined
            var seconds = tail.Last is { } last ? (last + 1) * tail.Tick : 0;
            return Task.FromResult(info.Missing(new SourceInfo(0, 0, 0, 0, false, seconds, seconds), sound: false) is null);
        }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The run read the same pictures at the same times as the one before it had, where it goes on.</summary>
    private static bool Meets(List<(long Pts, string Hash)> beyond, List<(long Pts, string Hash)> next)
    {
        var count = Math.Min(beyond.Count, next.Count);
        return count > 0 && next.Take(count).SequenceEqual(beyond.Take(count));
    }

    /// <summary>The frames of the finished parts, in order.</summary>
    private static FrameList Frames(KeptEncode kept, IEnumerable<KeptEncode.Run> runs)
    {
        FrameList? all = null;
        foreach (var run in runs)
        {
            var list = FrameList.Read(kept.FramesPath(run.Number)) ?? throw new UnusablePartsException("A list of frames is gone");
            var count = run.Frames();
            if (list.Frames.Count < count || (all is not null && (all.Tick != list.Tick || all.Frames[^1].Pts >= list.Frames[0].Pts))) throw new UnusablePartsException("The lists of frames do not meet");
            if (all is null)
            {
                list.Frames.RemoveRange(count, list.Frames.Count - count);
                all = list;
            }
            else all.Frames.AddRange(list.Frames.Take(count));
        }
        return all ?? new FrameList();
    }

    /// <summary>Counts the frames of the parts the open run finished in every rung, and keeps those parts. The rest of that run is deleted.</summary>
    /// <param name="ended">The run reached the end of the file</param>
    private async Task CountAsync(string ffprobe, IReadOnlyList<PlannedRung> rungs, KeptEncode kept, bool ended, CancellationToken ct)
    {
        var state = kept.Now;
        var number = state.Open!.Value;
        var list = FrameList.Read(kept.FramesPath(number))?.Frames ?? [];
        var lines = list.Count;
        // The app may have ended before that run was compared with the one before it
        if (!ended && state.Runs is [.., var before] && !Meets((FrameList.Read(kept.FramesPath(before.Number))?.Frames ?? []).Skip(before.Frames()).Take(1000).ToList(), list)) lines = 0;
        var counts = await Task.WhenAll(rungs.Select(async rung =>
        {
            var parts = Finished(kept, number, rung.Name);
            return parts == 0 ? [] : await CountPartsAsync(ffprobe, kept, number, rung.Name, parts, ct).ConfigureAwait(false);
        })).ConfigureAwait(false);
        var run = new KeptEncode.Run { Number = number };
        for (var i = 0; i < counts.Min(c => c.Count) && counts[0][i] > 0 && counts.All(c => c[i] == counts[0][i]); i++) run.Parts.Add(counts[0][i]);
        if (ended && (run.Parts.Count != counts.Max(c => c.Count) || run.Frames() != lines)) throw new UnusablePartsException("The parts do not hold the frames that were encoded");
        // A part is known to be whole by the frame after it. The last one may only have ended because reading the file did
        while (!ended && run.Parts.Count > 0 && run.Frames() >= lines) run.Parts.RemoveAt(run.Parts.Count - 1);
        if (run.Parts.Count > 0) state.Runs.Add(run);
        state.Open = null;
        state.Ended = ended;
        kept.Save();
        kept.Tidy(state.Runs.SelectMany(r => rungs.SelectMany(rung => r.Parts.Select((_, i) => KeptEncode.PartName(r.Number, rung.Name, i))).Append(KeptEncode.FramesName(r.Number))).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>How many parts ffmpeg says it finished, and that are there.</summary>
    private static int Finished(KeptEncode kept, int run, string rung)
    {
        try
        {
            using var file = new FileStream(kept.PathOf(KeptEncode.ListName(run, rung)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            var said = reader.ReadToEnd().Count(c => c == '\n');
            var there = 0;
            while (there < said && File.Exists(kept.PathOf(KeptEncode.PartName(run, rung, there)))) there++;
            return there;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The frames in each part, read once in one go: each part's times are moved to a stretch of their own.</summary>
    private static async Task<List<int>> CountPartsAsync(string ffprobe, KeptEncode kept, int run, string rung, int parts, CancellationToken ct)
    {
        const int stretch = 10_000;
        var name = $"count-{run}-{rung}.txt";
        await File.WriteAllLinesAsync(kept.PathOf(name), Enumerable.Range(0, parts).SelectMany(i => new[] { "file " + KeptEncode.PartName(run, rung, i), "duration " + stretch }).Prepend("ffconcat version 1.0"), ct).ConfigureAwait(false);
        var (_, output, _) = await RunAsync(ffprobe, ["-v", "error", "-f", "concat", "-i", name, "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0"], null, ct, kept.Folder).ConfigureAwait(false);
        var counts = new int[parts];
        foreach (var time in Times(output))
        {
            var part = (int)Math.Floor((time + 1) / stretch);
            if (part >= 0 && part < parts) counts[part]++;
        }
        return [.. counts];
    }

    private static IEnumerable<double> Times(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var time)) yield return time;
    }

    /// <summary>Every rung's MP4 from its parts, without encoding the video again, and with the sound made in one piece from the file.</summary>
    private async Task JoinAsync(string ffmpeg, string ffprobe, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, KeptEncode kept, CancellationToken ct)
    {
        var state = kept.Now;
        var frames = Frames(kept, state.Runs);
        if (frames.Frames.Count == 0) throw new LocalEncodeException("ffmpeg_failed", "ffmpeg encoded no pictures");
        // Where each part begins, to the microsecond; each length from those, so that rounding does not add up
        var starts = new List<double>();
        var at = 0;
        foreach (var part in state.Runs.SelectMany(r => r.Parts))
        {
            starts.Add(Math.Round(frames.Time(at), 6));
            at += part;
        }
        var sound = info.HasAudio && rungs.Any(r => r.Audio > 0);
        var args = new List<string> { "-hide_banner", "-loglevel", "level+warning", "-nostdin", "-y" };
        if (sound) args.AddRange(["-i", source]);
        foreach (var rung in rungs)
        {
            var list = new StringBuilder("ffconcat version 1.0\n");
            var i = 0;
            foreach (var name in state.Runs.SelectMany(r => r.Parts.Select((_, p) => KeptEncode.PartName(r.Number, rung.Name, p))))
            {
                list.Append("file ").Append(name).Append('\n');
                if (++i < starts.Count) list.Append("duration ").Append(Seconds(starts[i] - starts[i - 1])).Append('\n');
            }
            await File.WriteAllTextAsync(kept.PathOf(rung.Name + ".txt"), list.ToString(), ct).ConfigureAwait(false);
            args.AddRange(["-itsoffset", Seconds(starts[0]), "-f", "concat", "-i", rung.Name + ".txt"]);
        }
        var made = rungs.Select(r => kept.PathOf(r.Name + ".joined.mp4")).ToList();
        for (var i = 0; i < rungs.Count; i++)
        {
            args.AddRange(["-map", string.Create(CultureInfo.InvariantCulture, $"{i + (sound ? 1 : 0)}:v:0")]);
            if (sound && rungs[i].Audio > 0) args.AddRange(["-map", "0:a:0", "-c:a:0", "aac", "-b:a:0", rungs[i].Audio.ToString(CultureInfo.InvariantCulture), "-ac:a:0", "2"]);
            args.AddRange(["-c:v", "copy", "-movflags", "+faststart", Path.GetFileName(made[i])]);
        }
        // Its pictures are not used here, but the file's times count from the first of the tracks that are read
        if (sound) args.AddRange(["-map", "0:v:0", "-c:v", "copy", "-t", "0.1", "-f", "null", "-"]);
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        OnRun?.Invoke(args);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallLimit);
        long furthest = 0;
        int code;
        string error;
        try
        {
            (code, _, error) = await RunAsync(ffmpeg, args, line =>
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) || us <= furthest) return;
                furthest = us;
                stall.CancelAfter(StallLimit);
            }, stall.Token, kept.Folder).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw await StalledAsync(source, "ffmpeg", StallLimit, "ffmpeg_failed", ct).ConfigureAwait(false);
        }
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () => IsWholeAsync(info, rungs, made, ct), ct).ConfigureAwait(false);
        await Task.WhenAll(made.Select(path => CheckJoinedAsync(ffprobe, path, frames, ct))).ConfigureAwait(false);
        for (var i = 0; i < made.Count; i++) File.Move(made[i], outputs[i], overwrite: true);
        state.Joined = true;
        kept.Reach(KeptEncode.EncodeShare);
        kept.Save();
        kept.Tidy(outputs.Select(o => Path.GetFileName(o)!).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The joined video has every frame that was encoded, each at its own time, and no other.</summary>
    private static async Task CheckJoinedAsync(string ffprobe, string path, FrameList frames, CancellationToken ct)
    {
        var (code, output, _) = await RunAsync(ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], null, ct).ConfigureAwait(false);
        var times = Times(output).Order().ToList();
        if (code != 0 || times.Count != frames.Frames.Count) throw new UnusablePartsException($"{times.Count} frames were joined of {frames.Frames.Count}");
        // An MP4 says where its first picture is to the millisecond
        if (Math.Abs(times[0] - frames.Time(0)) > 0.002) throw new UnusablePartsException("The joined video begins at another time");
        for (var i = 1; i < times.Count; i++)
            if (Math.Abs(times[i] - times[0] - (frames.Time(i) - frames.Time(0))) > 0.001) throw new UnusablePartsException($"Frame {i} of the joined video is at another time");
    }

    /// <summary>Follows a list of frames while ffmpeg writes it, without keeping it.</summary>
    private sealed class FrameTail(string path)
    {
        private long _at;
        private string _rest = "";
        public double Tick { get; private set; }
        /// <summary>The first frames, as many as are compared</summary>
        public List<(long Pts, string Hash)> First { get; } = new();
        public long? Last { get; private set; }

        public void Read()
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                file.Seek(_at, SeekOrigin.Begin);
                using var reader = new StreamReader(file, Encoding.ASCII);
                var text = reader.ReadToEnd();
                _at += text.Length;
                text = _rest + text;
                var end = text.LastIndexOf('\n') + 1;
                _rest = text[end..];
                var list = FrameList.Parse(text[..end]);
                if (list.Tick > 0) Tick = list.Tick;
                if (list.Frames.Count == 0) return;
                First.AddRange(list.Frames.Take(1000 - First.Count));
                Last = list.Frames[^1].Pts;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there yet
            }
        }
    }
}
