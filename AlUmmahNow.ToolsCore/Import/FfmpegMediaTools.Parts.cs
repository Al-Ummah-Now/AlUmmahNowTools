using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>
/// The encode that can be stopped and go on (<see cref="KeptEncode"/>): the same command as <see cref="Arguments"/>, but each
/// rung's video is written in parts that begin with a keyframe. At the end the parts are joined without encoding them again. The
/// sound is always made in one piece, by one reading of the whole file, so that it has no joins at all: beside the pictures when
/// these are read from the start to the end, and else before the parts are joined. Nothing is joined that is not known to be
/// right: every part is as it was when ffmpeg finished it, holds the frames the list says, and was encoded with the same stream
/// header; where frames are chosen by time, the list shows each picture when the file does; and where an encode went on, the
/// file is held against what was made of it, so that none of its pictures is missing. Whatever is not is encoded again.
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

    /// <summary>How many frames must be the same, at the least, before a run that goes on is trusted (<see cref="ToCompare"/>)</summary>
    private const int FramesToCompare = 10;

    /// <summary>For how long the file may have pictures that an encode that went on has not, in seconds: one that cannot be decoded, at most</summary>
    private const double LongestGap = 0.5;

    /// <summary>What this ffmpeg can do.</summary>
    /// <param name="Parts">Encode in parts: 5.1 or later, with the muxers this needs</param>
    /// <param name="Steady">
    /// An MP4 of a file with a changing rate gets a steady one, with frames shown again while nothing moves: the default before
    /// ffmpeg 7.1. A long still stretch keeps its keyframes by it, which the server asks for
    /// </param>
    private sealed record Abilities(bool Parts, bool Steady);

    private readonly ConcurrentDictionary<string, Task<Abilities?>> _abilities = new(StringComparer.Ordinal);

    /// <summary>How long ffmpeg may take to say what it can do</summary>
    internal TimeSpan AskLimit { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a part is, in seconds; the default goes by the video's length</summary>
    internal double? PartSeconds { get; init; }

    /// <summary>Said to ffmpeg before everything else when it encodes in parts, for the tests: to read no faster than so many times the file's speed</summary>
    internal IReadOnlyList<string> Before { get; init; } = [];

    /// <summary>The table HDR is shown through</summary>
    internal Func<SdrPlan, EncodeLadderSettings, byte[]> Cube { get; init; } = HdrCubes.For;

    /// <summary>ffmpeg's arguments for each run, for the tests</summary>
    internal Action<IReadOnlyList<string>>? OnRun { get; init; }

    public async Task EncodeAsync(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, KeptEncode kept, IProgress<double> progress, CancellationToken ct)
    {
        var (ffmpeg, ffprobe) = await Paths(ct).ConfigureAwait(false);
        string? device;
        lock (_stateLock) device = _vaapiDevice;
        source = Path.GetFullPath(source);
        // What ffmpeg did not say in time is as it was when these parts were made
        var can = await AskAsync(ffmpeg, ct).ConfigureAwait(false) ?? (kept.GoesOn ? new Abilities(true, kept.Now.Steady) : new Abilities(false, false));
        var version = await VersionAsync(ffmpeg).ConfigureAwait(false);
        if (version.Length == 0 && kept.GoesOn) version = kept.Now.Key!.Ffmpeg;
        // The whole command but for the names and the place it begins at: a new version of the app that asks for something else begins anew
        var told = string.Join('\n', PartArguments("", info, rungs, encoder, settings, device, 0, PartLength(info, settings), null, can.Parts ? can.Steady : kept.Now.Steady));
        // And what the command does not say: the table HDR is shown through
        if (SdrPlan.For(info.Colour) is { IsHdr: true } hdr) told += "\n" + HdrCubes.Sha256(Cube(hdr, settings));
        var parts = info.Seconds > 0 && can.Parts;
        var key = new EncodeKey(kept.Source, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(told))), encoder, version, info.Decoding);
        // Parts of this very encode could not be used before: not again
        var refused = parts && kept.IsWhole(key);
        kept.Begin(key, info.Seconds, whole: !parts || refused, refused ? "unusable" : "not_kept");
        if (!parts || refused)
        {
            await EncodeAsync(source, info, rungs, outputs, encoder, settings, progress, ct).ConfigureAwait(false);
            return;
        }
        for (var first = true; ; first = false)
        {
            try
            {
                kept.Now.Steady = can.Steady;
                await EncodePartsAsync(ffmpeg, ffprobe, source, info, rungs, outputs, encoder, settings, device, can.Steady, kept, progress, ct).ConfigureAwait(false);
                return;
            }
            catch (UnusablePartsException ex) when (first && ex.Again is not null)
            {
                // What was kept is no use, but nothing says that parts are not: from the start, in parts
                kept.StartAgain(ex.Again, detail: ex.Message);
                kept.Begin(key, info.Seconds, whole: false);
                if (ex.Searched)
                {
                    // It can still be stopped and go on, and no such thing happens twice
                    kept.Now.NoSearch = true;
                    kept.Save();
                }
            }
            catch (UnusablePartsException ex)
            {
                // Never a video with a fault at a join: it is made again in one go, as it always was
                kept.StartAgain("unusable", detail: ex.Message);
                kept.Begin(key, info.Seconds, whole: true);
                break;
            }
        }
        await EncodeAsync(source, info, rungs, outputs, encoder, settings, progress, ct).ConfigureAwait(false);
    }

    /// <param name="again">Why it begins again, when it can do so in parts; null: in one go</param>
    private sealed class UnusablePartsException(string message, string? again = null) : Exception(message)
    {
        public string? Again { get; } = again;

        /// <summary>It came of searching for a place in the file</summary>
        public bool Searched { get; init; }
    }

    /// <summary>Where a run goes on: the frame's place in the list, its time, and the times it is counted from.</summary>
    internal sealed record PartStart(double At, double First, double Tick, double Back);

    private double PartLength(SourceInfo info, EncodeLadderSettings settings)
    {
        // A stop costs at most about one part. A long file is not to be thousands of them
        var seconds = PartSeconds ?? Math.Clamp(info.Seconds / 100, 10, 30);
        return Math.Max(1, Math.Round(seconds / settings.GopSeconds)) * settings.GopSeconds;
    }

    /// <summary>What ffmpeg says it can do; null when it did not answer, which is asked again the next time.</summary>
    private async Task<Abilities?> AskAsync(string ffmpeg, CancellationToken ct)
    {
        long written = 0;
        try { written = File.GetLastWriteTimeUtc(ffmpeg).Ticks; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        async Task<Abilities?> Ask()
        {
            using var limit = new CancellationTokenSource(AskLimit);
            try
            {
                var muxers = await RunAsync(ffmpeg, ["-hide_banner", "-muxers"], null, limit.Token).ConfigureAwait(false);
                bool Has(string name) => muxers.Output.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var n, ..] && n == name);
                if (!Has("nut") || !Has("segment") || !Has("framehash")) return new Abilities(false, false);
                var help = await RunAsync(ffmpeg, ["-hide_banner", "-h", "long"], null, limit.Token).ConfigureAwait(false);
                if (!help.Output.Contains("-fps_mode", StringComparison.Ordinal)) return new Abilities(false, false);
                var version = await RunAsync(ffmpeg, ["-version"], null, limit.Token).ConfigureAwait(false);
                return version.Code == 0 && version.Output.Length > 0 ? new Abilities(true, IsSteady(version.Output)) : null;
            }
            catch (Exception ex) when (ex is OperationCanceledException or LocalEncodeException)
            {
                return null;
            }
        }
        var name = ffmpeg + "|" + written.ToString(CultureInfo.InvariantCulture);
        var asked = _abilities.GetOrAdd(name, _ => Ask());
        var said = await asked.WaitAsync(ct).ConfigureAwait(false);
        if (said is null) _abilities.TryRemove(new KeyValuePair<string, Task<Abilities?>>(name, asked));
        return said;
    }

    /// <summary>By the library that writes the MP4 (61.7 came with ffmpeg 7.1): a build's own version may be any text.</summary>
    internal static bool IsSteady(string version) =>
        Regex.Match(version, @"libavformat\s+(\d+)\.\s*(\d+)", RegexOptions.CultureInvariant) is not { Success: true } m
        || (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)).CompareTo((61, 7)) < 0;

    /// <summary>The frames are chosen by time, so some of the file's may be left out or shown again.</summary>
    private static bool IsTimed(SourceInfo info, EncodeLadderSettings settings, bool steady) => steady || EncodeLadder.CappedFps(info, settings) is not null;

    /// <summary>
    /// Whether a place in the file can be found by its time. Only in the formats that keep one clock for the whole file: a
    /// broadcast recording's may begin again in the middle, and then two places have the same time. By what ffmpeg found the file
    /// to be, whatever its name is.
    /// </summary>
    internal static bool HasOneClock(SourceInfo info) => info.Format.Split(',') is var names && (names.Contains("mp4") || names.Contains("matroska"));

    /// <summary>The bit rates the sound is made in, each once.</summary>
    private static List<int> SoundRates(SourceInfo info, IReadOnlyList<PlannedRung> rungs) => info.HasAudio ? rungs.Select(r => r.Audio).Where(a => a > 0).Distinct().ToList() : [];

    /// <summary>What a reading of the whole file makes beside the pictures: the sound, and the time of every picture the file holds, decoded or not.</summary>
    private static IEnumerable<string> ReadingArguments(SourceInfo info, IReadOnlyList<PlannedRung> rungs, int run)
    {
        foreach (var rate in SoundRates(info, rungs))
            foreach (var arg in (string[])["-map", "0:a:0", "-c:a:0", "aac", "-b:a:0", rate.ToString(CultureInfo.InvariantCulture), "-ac:a:0", "2", "-movie_timescale", "1000000", KeptEncode.SoundName(run, rate)]) yield return arg;
        foreach (var arg in (string[])["-map", "0:v:0", "-c:v", "copy", "-flush_packets", "1", "-f", "framehash", "-hash", "murmur3", KeptEncode.PacketsName(run)]) yield return arg;
    }

    private static string Seconds(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);

    /// <summary>One run: every rung's video in parts, and the list of the frames. It runs in the parts' folder, so its names have no path.</summary>
    /// <param name="from">Null: from the beginning</param>
    internal static IReadOnlyList<string> PartArguments(string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, string encoder, EncodeLadderSettings settings, string? vaapiDevice, int run, double partSeconds, PartStart? from, bool steady)
    {
        // The pictures' own command, with nothing of the sound and its files: one list of options for both ways to encode
        var video = Arguments(source, info with { HasAudio = false }, rungs, rungs.Select(r => r.Name).ToList(), encoder, settings, vaapiDevice).ToList();
        var input = video.IndexOf("-i");
        var graph = video.IndexOf("-filter_complex") + 1;
        var chain = video[graph];
        var before = "";
        var cut = "";
        double grid = 0;
        // A steady rate begins where the file does: pictures that begin after the sound have their first one shown until then
        var late = steady && (from is null || double.IsInfinity(from.Back)) ? ":start_time=0" : "";
        if (from is not null)
        {
            var seek = double.IsInfinity(from.Back) ? 0 : Math.Max(0, from.At - from.Back);
            // The file's own times again after a seek, and nothing before the frame it goes on with: a time is rounded to the
            // nearest tick, so that frame may be up to half of one earlier
            before = $"setpts=PTS+{Seconds(seek)}/TB,";
            // Once the frames are chosen by time, one is a whole tick, and half of one would be rounded to the frame before
            cut = $"trim=start={Seconds(from.At - (from.Tick * (IsTimed(info, settings, steady) ? 0.4 : 0.5)))},";
            if (seek > 0)
            {
                video.InsertRange(input, ["-ss", Seconds(seek)]);
                graph += 2;
            }
            // Keyframes stay where they would have been
            var since = from.At - from.First;
            grid = since - (settings.GopSeconds * Math.Floor((since / settings.GopSeconds) + 1e-6));
        }
        // Every picture's own time, before some are left out or shown again: what the list is held against
        if (IsTimed(info, settings, steady)) before += "split=2[seen][timed];[timed]";
        // By time, not by what came before: a run that goes on takes the same frames of a 60 fps file as one that never stopped
        if (EncodeLadder.CappedFps(info, settings) is { } fps) before += "fps=" + fps.ToString(CultureInfo.InvariantCulture) + late + ",";
        // The rate the MP4 would have: the file's own, where it says a likely one. Not the very same pictures: where the file has
        // none for a while, the MP4's way shows the next one a frame too early, and this the one that is still on
        else if (steady) before += string.Create(CultureInfo.InvariantCulture, $"fps='if(between(source_fps,1,{settings.Video.FpsCap.AboveFps}),source_fps,{settings.Video.FpsCap.Fps})'{late},");
        // Cut after that: the frame it goes on with may be the one before it, shown again
        before += cut;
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
        // Only the times are used: what is hashed is not the picture, so it takes no time
        if (IsTimed(info, settings, steady)) args.AddRange(["-map", "[seen]", "-c:v", "wrapped_avframe", "-fps_mode", "vfr", "-enc_time_base:v", "1/90000", "-flush_packets", "1", "-f", "framehash", "-hash", "murmur3", KeptEncode.TimesName(run)]);
        var at = graph + 1;
        for (var i = 0; i < rungs.Count; i++)
        {
            var end1 = video.IndexOf("-movflags", at);
            var options = video.GetRange(at, end1 - at);
            // -r would choose the frames by what came before; the filter has done it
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
        // Read from its start: the sound in the same reading, as in one go
        var all = from is null || double.IsInfinity(from.Back);
        if (all) args.AddRange(ReadingArguments(info, rungs, run));
        // The file's times count from the first of the tracks that are read: the sound is one of them, as in the whole encode
        if (info.HasAudio && !(all && SoundRates(info, rungs).Count > 0)) args.AddRange(["-map", "0:a:0", "-c:a", "copy", "-f", "null", "-"]);
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        return args;
    }

    private async Task EncodePartsAsync(string ffmpeg, string ffprobe, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, string? device, bool steady, KeptEncode kept, IProgress<double> progress, CancellationToken ct)
    {
        var state = kept.Now;
        if (state.Joined)
        {
            if (outputs.All(o => state.Made.TryGetValue(Path.GetFileName(o), out var size) && File.Exists(o) && new FileInfo(o).Length == size)) return;
            throw new UnusablePartsException("A joined file is gone or cut short", again: "unusable");
        }
        var hdr = SdrPlan.For(info.Colour) is { IsHdr: true } plan ? Cube(plan, settings) : null;
        // What the run that was cut short had finished
        var damaged = state.Open is not null && await CountAsync(ffprobe, info, rungs, kept, IsTimed(info, settings, steady), ended: false, ct).ConfigureAwait(false);
        // Damaged since: from the last good part
        damaged |= kept.DropDamaged(rungs.Select(r => r.Name));
        if (damaged && state.Runs.Count == 0) throw new UnusablePartsException("The first part is damaged", again: "unusable");
        if (!state.Ended)
        {
            var made = Frames(kept, state.Runs);
            var next = made.Frames.Count;
            // What the last run had read beyond its last whole part
            var beyond = next == 0 ? [] : FrameList.Read(kept.FramesPath(state.Runs[^1].Number))!.Frames.Skip(state.Runs[^1].Frames()).ToList();
            if (next > 0)
            {
                var at = KeptEncode.PicturesShare * Math.Clamp(beyond[0].Pts * made.Tick / info.Seconds, 0, 1);
                // More is encoded again than a stop costs, and the row shows it
                if (damaged) kept.GoBack(at);
                var percent = Math.Floor(100 * at).ToString(CultureInfo.InvariantCulture);
                kept.Log(LogLevel.Info, "encode_continued", $"Encoding goes on from {percent}%", percent);
            }
            // Where a time is not one place in the file, or what it goes on with is one still picture that may be anywhere in it: from the start
            for (var attempt = HasOneClock(info) && !state.NoSearch && Changes(beyond) ? 0 : SeekBack.Length - 1; ; attempt++)
            {
                if (next > 0 && attempt == SeekBack.Length) throw new UnusablePartsException("The file does not read as it did before");
                var from = next == 0 ? null : new PartStart(beyond[0].Pts * made.Tick, made.Time(0), made.Tick, SeekBack[attempt]);
                // Reading from the start is the same whatever the distance
                if (from is not null && !double.IsInfinity(from.Back) && from.Back >= from.At) continue;
                if (await RunPartsAsync(ffmpeg, source, info, rungs, encoder, settings, device, steady, hdr, kept, from, beyond, progress, ct).ConfigureAwait(false)) break;
            }
            await CountAsync(ffprobe, info, rungs, kept, IsTimed(info, settings, steady), ended: true, ct).ConfigureAwait(false);
        }
        await JoinAsync(ffmpeg, ffprobe, source, info, rungs, outputs, encoder, settings, IsTimed(info, settings, steady), kept, progress, ct).ConfigureAwait(false);
        progress.Report(1);
    }

    /// <returns>False: it did not read the same pictures where it went on, so nothing of it is used</returns>
    private async Task<bool> RunPartsAsync(string ffmpeg, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, string encoder, EncodeLadderSettings settings, string? device, bool steady, byte[]? hdr, KeptEncode kept, PartStart? from, List<(long Pts, string Hash)> beyond, IProgress<double> progress, CancellationToken ct)
    {
        var state = kept.Now;
        // A number of its own: a copy of ffmpeg that outlived the app may still write the last one's files
        var run = ++state.LastRun;
        state.Open = run;
        kept.Save();
        if (hdr is not null) await File.WriteAllBytesAsync(kept.PathOf(HdrCubes.FileName), hdr, ct).ConfigureAwait(false);
        var args = PartArguments(source, info, rungs, encoder, settings, device, run, PartLength(info, settings), from, steady);
        OnRun?.Invoke(args);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(StallLimit);
        // Only what the check below has not read yet
        var compared = from is null;
        var same = true;
        var needed = ToCompare(beyond);
        var tail = new FrameTail(kept.FramesPath(run), needed);
        // Another header: the encoder is not the one that made the others, whatever its name says
        string? other = null;
        var gate = new object();
        void Note()
        {
            lock (gate)
            {
                if (other is not null) return;
                other = kept.Note(run, rungs.Select(r => (r.Name, Listed(kept, run, r.Name).Count)));
                if (other is not null) stop.Cancel();
            }
        }
        long furthest = 0;
        void Look(bool ended)
        {
            tail.Read();
            if (!compared && (ended || tail.First.Count >= needed))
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
            Note();
            if (same && compared && tail.Tick > 0 && tail.Last is { } last)
            {
                var done = Math.Clamp(last * tail.Tick / info.Seconds, 0, 1) * KeptEncode.PicturesShare;
                kept.Reach(done);
                progress.Report(done / KeptEncode.EncodeShare);
            }
        }
        int code;
        string error;
        try
        {
            (code, _, error) = await RunAsync(ffmpeg, [.. Before, .. args], OnLine, stop.Token, kept.Folder).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Those it had just finished
            Note();
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!same) return false;
            if (other is not null) throw new UnusablePartsException(other, again: "encoder");
            throw await StalledAsync(source, "ffmpeg", StallLimit, "ffmpeg_failed", ct).ConfigureAwait(false);
        }
        if (from is not null) Look(ended: true);
        else tail.Read();
        Note();
        if (same && other is not null) throw new UnusablePartsException(other, again: "encoder");
        // It read nothing at all: a share that is gone says so, and what is kept waits for it
        var nothing = from is not null && tail.First.Count == 0;
        var gone = nothing && StoppedLine(source, error, await _source.IsNetworkAsync(source, ct).ConfigureAwait(false)) is not null;
        // Else a place it cannot read from says nothing of the file: from further back, and at last from the start
        if (!same && !gone && !(nothing && code != 0 && double.IsInfinity(from!.Back))) return false;
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () =>
        {
            // Whether it read the pictures to their end; the sound is measured where the parts are joined
            var seconds = tail.Last is { } last ? (last + 1) * tail.Tick : 0;
            return Task.FromResult(info.Missing(new SourceInfo(0, 0, 0, 0, false, seconds, seconds), sound: false) is null);
        }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The picture changes in these frames, so they can only be one place in the file.</summary>
    private static bool Changes(List<(long Pts, string Hash)> beyond) => beyond.Any(f => f.Hash != beyond[0].Hash);

    /// <summary>
    /// How many frames are compared: as many as it takes to see the picture change, since a still one is the same in many
    /// places. All there are when it does not: then the file is read from its start, where no place has to be found.
    /// </summary>
    internal static int ToCompare(List<(long Pts, string Hash)> beyond) =>
        Changes(beyond) ? Math.Min(beyond.Count, Math.Max(FramesToCompare, beyond.FindIndex(f => f.Hash != beyond[0].Hash) + 1)) : beyond.Count;

    /// <summary>The run read the same pictures at the same times as the one before it had, where it goes on.</summary>
    private static bool Meets(List<(long Pts, string Hash)> beyond, List<(long Pts, string Hash)> next)
    {
        var count = ToCompare(beyond);
        return count > 0 && next.Take(count).SequenceEqual(beyond.Take(count));
    }

    /// <summary>The frames of the finished parts, in order.</summary>
    private static FrameList Frames(KeptEncode kept, IEnumerable<KeptEncode.Run> runs)
    {
        FrameList? all = null;
        foreach (var run in runs)
        {
            var list = FrameList.Read(kept.FramesPath(run.Number)) ?? throw new UnusablePartsException("A list of frames is gone", again: "unusable");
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

    /// <summary>Counts the frames of the parts the open run finished in every rung, and keeps those that are proven. The rest of that run is deleted.</summary>
    /// <param name="timed">The frames were chosen by time</param>
    /// <param name="ended">The run reached the end of the file</param>
    /// <returns>True: a part it had finished is not as it was then</returns>
    private async Task<bool> CountAsync(string ffprobe, SourceInfo info, IReadOnlyList<PlannedRung> rungs, KeptEncode kept, bool timed, bool ended, CancellationToken ct)
    {
        var state = kept.Now;
        var number = state.Open!.Value;
        var list = FrameList.Read(kept.FramesPath(number)) ?? new FrameList();
        // The app may have ended before that run was compared with the one before it
        if (!ended && state.Runs is [.., var before] && !Meets((FrameList.Read(kept.FramesPath(before.Number))?.Frames ?? []).Skip(before.Frames()).ToList(), list.Frames)) list = new FrameList();
        var seen = timed ? FrameList.Read(kept.PathOf(KeptEncode.TimesName(number))) ?? new FrameList() : null;
        if (seen is not null && list.Frames.Count > 0) CheckPictures(list, seen, state.Runs.Count == 0, ended);
        // Every picture's packet is there, in the order it was read, when it was read from the start
        var packets = FrameList.Read(kept.PathOf(KeptEncode.PacketsName(number)));
        if (packets is { GoesBack: true }) state.NoSearch = true;
        var damaged = false;
        var counts = await Task.WhenAll(rungs.Select(rung => CountPartsAsync(ffprobe, kept, number, rung.Name, list, ct))).ConfigureAwait(false);
        foreach (var (rung, i) in rungs.Select((r, i) => (r, i)))
        {
            // Not one that is only ahead of the list, which was still being written
            damaged |= list.Frames.Count > 0 && Listed(kept, number, rung.Name) is var parts && counts[i].Count < parts.Count
                && parts[counts[i].Count].End < list.Time(list.Frames.Count - 1) && kept.IsNoted(KeptEncode.PartName(number, rung.Name, counts[i].Count));
        }
        var run = new KeptEncode.Run { Number = number };
        for (var i = 0; i < counts.Min(c => c.Count) && counts.All(c => c[i] == counts[0][i]); i++) run.Parts.Add(counts[0][i]);
        if (ended && (run.Parts.Count != counts.Max(c => c.Count) || run.Frames() != list.Frames.Count)) throw new UnusablePartsException($"The parts hold {run.Frames()} of the {list.Frames.Count} frames that were encoded");
        // A part is known to be whole by the frame after it. The last one may only have ended because reading the file did
        while (!ended && run.Parts.Count > 0 && run.Frames() >= list.Frames.Count) run.Parts.RemoveAt(run.Parts.Count - 1);
        if (run.Parts.Count > 0)
        {
            state.Runs.Add(run);
            kept.NoteFile(KeptEncode.FramesName(number));
            if (timed) kept.NoteFile(KeptEncode.TimesName(number));
        }
        state.Open = null;
        state.Ended = ended;
        if (ended && packets is not null) NoteReading(info, rungs, kept, number);
        // What the state on the disk names stays until there is another
        if (kept.Save()) kept.Tidy(Used(info, rungs, kept));
        return damaged;
    }

    /// <summary>This run read the whole file, and made the sound.</summary>
    private static void NoteReading(SourceInfo info, IReadOnlyList<PlannedRung> rungs, KeptEncode kept, int run)
    {
        foreach (var name in SoundRates(info, rungs).Select(rate => KeptEncode.SoundName(run, rate)).Append(KeptEncode.PacketsName(run))) kept.NoteFile(name);
        kept.Now.Reading = run;
    }

    /// <summary>The files that are still needed.</summary>
    private static HashSet<string> Used(SourceInfo info, IReadOnlyList<PlannedRung> rungs, KeptEncode kept)
    {
        var used = kept.Now.Runs.SelectMany(r => rungs.SelectMany(rung => r.Parts.Select((_, i) => KeptEncode.PartName(r.Number, rung.Name, i))).Append(KeptEncode.FramesName(r.Number)).Append(KeptEncode.TimesName(r.Number))).ToHashSet(StringComparer.Ordinal);
        if (kept.Now.Reading is { } reading) used.UnionWith(SoundRates(info, rungs).Select(rate => KeptEncode.SoundName(reading, rate)).Append(KeptEncode.PacketsName(reading)));
        return used;
    }

    /// <summary>
    /// The list shows the file's pictures when the file does. With a steady rate every frame is at its place whatever it shows, so
    /// the times of the joined video cannot tell: but a picture that follows another has to be one the file has just then.
    /// </summary>
    /// <param name="source">The time of every picture that was read</param>
    /// <param name="fromStart">The run began at the file's beginning, so its first frame is the file's first</param>
    /// <param name="ended">False: what was read after the last of those times may not be written yet, and is left out of the list</param>
    internal static void CheckPictures(FrameList list, FrameList source, bool fromStart, bool ended)
    {
        // Where in the list each picture may begin: the nearest frame, or either of two when it is half way between them
        const double near = 0.02;
        var begins = new HashSet<long>();
        for (var i = 0; i < source.Frames.Count; i++)
        {
            var place = (source.Time(i) / list.Tick) + 0.5;
            begins.Add((long)Math.Floor(place - near));
            begins.Add((long)Math.Floor(place + near));
        }
        // A steady rate shows the first picture from the file's beginning, also where it comes after the sound
        if (fromStart && source.Frames.Count > 0) begins.Add(0);
        if (!ended)
        {
            var read = source.Frames.Count == 0 ? double.NegativeInfinity : source.Time(source.Frames.Count - 1) + (list.Tick / 2);
            list.Frames.RemoveAll(f => f.Pts * list.Tick > read);
        }
        for (var i = 0; i < list.Frames.Count; i++)
        {
            if (i == 0 ? !fromStart : list.Frames[i].Hash == list.Frames[i - 1].Hash) continue;
            if (!begins.Contains(list.Frames[i].Pts)) throw new UnusablePartsException($"At {Seconds(list.Time(i))} s a picture was encoded that the file does not have then");
        }
    }

    /// <summary>The parts ffmpeg says it finished, in order: when each begins and ends.</summary>
    private static List<(double Start, double End)> Listed(KeptEncode kept, int run, string rung)
    {
        var parts = new List<(double, double)>();
        try
        {
            using var file = new FileStream(kept.PathOf(KeptEncode.ListName(run, rung)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            var text = reader.ReadToEnd();
            // A last line that is being written has no end yet
            foreach (var line in text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.Split(',') is not [var name, var start, var end] || name != KeptEncode.PartName(run, rung, parts.Count)
                    || !double.TryParse(start, NumberStyles.Float, CultureInfo.InvariantCulture, out var from) || !double.TryParse(end, NumberStyles.Float, CultureInfo.InvariantCulture, out var to)) break;
                parts.Add((from - Offset, to - Offset));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It has finished none
        }
        return parts;
    }

    /// <summary>
    /// A time in a part, for a list of files to join, in millionths of a second and just after the part's first frame. Said for
    /// each part, because ffmpeg's own guess of where a file begins is wrong for one of a few frames.
    /// </summary>
    private static long InPart(double time) => (long)Math.Ceiling((time + Offset) * 1_000_000) + 1;

    private static string Micros(long value) => string.Create(CultureInfo.InvariantCulture, $"{value / 1_000_000}.{value % 1_000_000:000000}");

    /// <summary>The frames in each part, up to the first part that is not as ffmpeg finished it or that has not every frame of its stretch of the list.</summary>
    private static async Task<List<int>> CountPartsAsync(string ffprobe, KeptEncode kept, int run, string rung, FrameList list, CancellationToken ct)
    {
        var counts = new List<int>();
        var parts = Listed(kept, run, rung);
        var good = 0;
        while (good < parts.Count && kept.IsAsFinished(KeptEncode.PartName(run, rung, good))) good++;
        if (good == 0 || list.Frames.Count == 0) return counts;
        // All in one go: each part's times are moved to a stretch of their own
        const int stretch = 10_000;
        // The first part's own start is not in ffmpeg's list
        var begins = Enumerable.Range(0, good).Select(i => InPart(i == 0 ? list.Time(0) : parts[i].Start)).ToList();
        var name = $"count-{run}-{rung}.txt";
        await File.WriteAllLinesAsync(kept.PathOf(name), begins.SelectMany((at, i) => new[] { "file " + KeptEncode.PartName(run, rung, i), "inpoint " + Micros(at), "duration " + stretch }).Prepend("ffconcat version 1.0"), ct).ConfigureAwait(false);
        var (_, output, _) = await RunAsync(ffprobe, ["-v", "error", "-f", "concat", "-i", name, "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0"], null, ct, kept.Folder).ConfigureAwait(false);
        var times = Times(output).ToLookup(t => (int)Math.Floor((t + 1) / stretch));
        var at = 0;
        for (var i = 0; i < good; i++)
        {
            var own = times[i].Select(t => t - ((double)i * stretch) + (begins[i] / 1_000_000.0) - Offset).Order().ToList();
            if (own.Count == 0 || at + own.Count > list.Frames.Count) break;
            var from = at;
            if (own.Where((t, f) => Math.Abs(t - list.Time(from + f)) > 0.001).Any()) break;
            at += own.Count;
            // The next frame is one that this part should have (its end is only as good as the last frame's length)
            var next = i + 1 < parts.Count ? parts[i + 1].Start : parts[i].End;
            if (at < list.Frames.Count && list.Time(at) < next - 0.001) break;
            counts.Add(own.Count);
        }
        return counts;
    }

    private static IEnumerable<double> Times(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var time)) yield return time;
    }

    /// <summary>Every rung's MP4 from its parts and the sound, without encoding either again.</summary>
    private async Task JoinAsync(string ffmpeg, string ffprobe, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, IReadOnlyList<string> outputs, string encoder, EncodeLadderSettings settings, bool timed, KeptEncode kept, IProgress<double> progress, CancellationToken ct)
    {
        var state = kept.Now;
        if (kept.DropDamaged(rungs.Select(r => r.Name))) throw new UnusablePartsException("A part was damaged while the others were made", again: "unusable");
        var frames = Frames(kept, state.Runs);
        if (frames.Frames.Count == 0) throw new LocalEncodeException("ffmpeg_failed", "ffmpeg encoded no pictures");
        // The sound takes most of this time, where it was not made beside the pictures
        var read = KeptEncode.PicturesShare;
        if (!IsRead(info, rungs, kept))
        {
            read += 0.8 * (KeptEncode.EncodeShare - KeptEncode.PicturesShare);
            await ReadAsync(ffmpeg, source, info, rungs, encoder, kept, Share(KeptEncode.PicturesShare, read), ct).ConfigureAwait(false);
        }
        var reading = state.Reading!.Value;
        if (state.Runs.Count > 1)
        {
            var until = (read + KeptEncode.EncodeShare) / 2;
            await CheckNoneIsMissingAsync(ffmpeg, ffprobe, source, info, rungs, settings, encoder, kept, frames, timed, Share(read, until), ct).ConfigureAwait(false);
            read = until;
        }
        // Where each part begins, to the microsecond; each length from those, so that rounding does not add up
        var starts = new List<long>();
        var at = 0;
        foreach (var part in state.Runs.SelectMany(r => r.Parts))
        {
            starts.Add(InPart(frames.Time(at)));
            at += part;
        }
        var args = new List<string> { "-hide_banner", "-loglevel", "level+warning", "-nostdin", "-y" };
        foreach (var rung in rungs)
        {
            var list = new StringBuilder("ffconcat version 1.0\n");
            var i = 0;
            foreach (var name in state.Runs.SelectMany(r => r.Parts.Select((_, p) => KeptEncode.PartName(r.Number, rung.Name, p))))
            {
                list.Append("file ").Append(name).Append("\ninpoint ").Append(Micros(starts[i])).Append('\n');
                if (++i < starts.Count) list.Append("duration ").Append(Micros(starts[i] - starts[i - 1])).Append('\n');
            }
            await File.WriteAllTextAsync(kept.PathOf(rung.Name + ".txt"), list.ToString(), ct).ConfigureAwait(false);
            args.AddRange(["-itsoffset", Seconds(frames.Time(0)), "-f", "concat", "-i", rung.Name + ".txt"]);
        }
        var rates = SoundRates(info, rungs);
        foreach (var rate in rates)
        {
            // ffmpeg begins every file it reads at 0: this one where the sound does (the file says so to the millionth, as asked for)
            var name = KeptEncode.SoundName(reading, rate);
            var (_, begins, _) = await RunAsync(ffprobe, ["-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", name], null, ct, kept.Folder).ConfigureAwait(false);
            args.AddRange(["-itsoffset", Seconds(Times(begins).FirstOrDefault()), "-i", name]);
        }
        var made = rungs.Select(r => kept.PathOf(r.Name + ".joined.mp4")).ToList();
        for (var i = 0; i < rungs.Count; i++)
        {
            args.AddRange(["-map", string.Create(CultureInfo.InvariantCulture, $"{i}:v:0")]);
            if (rates.IndexOf(rungs[i].Audio) is var sound and >= 0) args.AddRange(["-map", string.Create(CultureInfo.InvariantCulture, $"{rungs.Count + sound}:a:0")]);
            args.AddRange(["-c", "copy", "-movflags", "+faststart", Path.GetFileName(made[i])]);
        }
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        var (code, error) = await FollowAsync(ffmpeg, source, info, args, kept, Share(read, KeptEncode.EncodeShare), ct).ConfigureAwait(false);
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () => IsWholeAsync(info, rungs, made, ct), ct).ConfigureAwait(false);
        await Task.WhenAll(made.Select(path => CheckJoinedAsync(ffprobe, path, frames, ct))).ConfigureAwait(false);
        for (var i = 0; i < made.Count; i++)
        {
            // On the disk before the parts are gone
            using (var file = new FileStream(made[i], FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                file.Flush(flushToDisk: true);
                state.Made[Path.GetFileName(outputs[i])] = file.Length;
            }
            if (!KeptEncode.Try(() => File.Move(made[i], outputs[i], overwrite: true))) File.Copy(made[i], outputs[i], overwrite: true);
        }
        state.Joined = true;
        kept.Reach(KeptEncode.EncodeShare);
        if (kept.Save()) kept.Tidy(outputs.Select(o => Path.GetFileName(o)!).ToHashSet(StringComparer.Ordinal));

        // Of the step, from one place to another
        Action<double> Share(double from, double to) => done =>
        {
            var reached = from + (done * (to - from));
            kept.Reach(reached);
            progress.Report(reached / KeptEncode.EncodeShare);
        };
    }

    /// <summary>The sound and the list of the file's pictures were made by one reading of all of it, and are as they were then.</summary>
    private static bool IsRead(SourceInfo info, IReadOnlyList<PlannedRung> rungs, KeptEncode kept) =>
        kept.Now.Reading is { } run && SoundRates(info, rungs).Select(rate => KeptEncode.SoundName(run, rate)).Append(KeptEncode.PacketsName(run)).All(kept.IsAsFinished);

    /// <summary>Reads the whole file once, where no run that encoded its pictures did: one that went on near where it had stopped.</summary>
    private async Task ReadAsync(string ffmpeg, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, string encoder, KeptEncode kept, Action<double> done, CancellationToken ct)
    {
        var run = ++kept.Now.LastRun;
        var args = new List<string> { "-hide_banner", "-loglevel", "level+warning", "-nostdin", "-y", "-i", source };
        args.AddRange(ReadingArguments(info, rungs, run));
        // The file's times count from the first of the tracks that are read, as where the pictures were encoded
        if (info.HasAudio && SoundRates(info, rungs).Count == 0) args.AddRange(["-map", "0:a:0", "-c:a", "copy", "-f", "null", "-"]);
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        var (code, error) = await FollowAsync(ffmpeg, source, info, args, kept, done, ct).ConfigureAwait(false);
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () =>
        {
            var packets = FrameList.Read(kept.PathOf(KeptEncode.PacketsName(run)));
            var seconds = packets is { Frames.Count: > 0 } ? packets.Time(packets.Frames.Count - 1) : 0;
            return Task.FromResult(info.Missing(new SourceInfo(0, 0, 0, 0, false, seconds, seconds), sound: false) is null);
        }, ct).ConfigureAwait(false);
        NoteReading(info, rungs, kept, run);
        // A stop during the join has it to go on from
        kept.Save();
    }

    /// <summary>Runs ffmpeg in the parts' folder, and tells how far it is.</summary>
    private async Task<(int Code, string Error)> FollowAsync(string ffmpeg, string source, SourceInfo info, IReadOnlyList<string> args, KeptEncode kept, Action<double> done, CancellationToken ct)
    {
        OnRun?.Invoke(args);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallLimit);
        long furthest = 0;
        try
        {
            var (code, _, error) = await RunAsync(ffmpeg, [.. Before, .. args], line =>
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) || us <= furthest) return;
                furthest = us;
                stall.CancelAfter(StallLimit);
                done(Math.Clamp(us / 1_000_000.0 / info.Seconds, 0, 1));
            }, stall.Token, kept.Folder).ConfigureAwait(false);
            return (code, error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // How far it was: the row shows no less when it goes on
            kept.Save();
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw await StalledAsync(source, "ffmpeg", StallLimit, "ffmpeg_failed", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// None of the file's pictures is missing where the encode went on, by the file itself: a reading of all of it, in which
    /// nothing was decoded, nothing searched and nothing left out, says when each of its pictures is shown. Where some are missing by
    /// that, they may be ones the file itself hides (an MP4 that was trimmed keeps them), or that cannot be decoded: one go has
    /// neither, so what it would show is asked before anything is encoded again.
    /// </summary>
    private async Task CheckNoneIsMissingAsync(string ffmpeg, string ffprobe, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, EncodeLadderSettings settings, string encoder, KeptEncode kept, FrameList frames, bool timed, Action<double> done, CancellationToken ct)
    {
        var state = kept.Now;
        var packets = FrameList.Read(kept.PathOf(KeptEncode.PacketsName(state.Reading!.Value))) ?? throw new UnusablePartsException("The list of the file's pictures is gone");
        // The frames; and where these are chosen by time, and one may be shown again for long, the pictures that were decoded too
        var made = Enumerable.Range(0, frames.Frames.Count).Select(frames.Time).ToList();
        var decoded = new List<double>();
        foreach (var run in timed ? state.Runs : [])
        {
            var list = FrameList.Read(kept.FramesPath(run.Number)) ?? throw new UnusablePartsException("A list of frames is gone");
            var (first, last) = (list.Time(0) - (list.Tick / 2), list.Time(run.Frames() - 1) + (list.Tick / 2));
            if (kept.IsAsFinished(KeptEncode.TimesName(run.Number)) && FrameList.Read(kept.PathOf(KeptEncode.TimesName(run.Number))) is { } seen)
                decoded.AddRange(Enumerable.Range(0, seen.Frames.Count).Select(seen.Time).Where(t => (t >= first || run == state.Runs[0]) && t <= last));
            else throw new UnusablePartsException("A list of pictures is gone");
        }
        var file = Enumerable.Range(0, packets.Frames.Count).Select(packets.Time).ToList();
        var near = (frames.Tick / 2) + 0.002;
        double? Lost(List<double> due) => Missing(due, made, near) ?? (timed ? Missing(due, decoded, near) : null);
        if (Lost(file) is null || Lost(await WithoutHiddenAsync(ffprobe, source, file, ct).ConfigureAwait(false)) is not { } at) return;
        var (shown, read) = await ShownAsync(ffmpeg, source, info, rungs, settings, encoder, kept, done, ct).ConfigureAwait(false);
        // ffmpeg can end well before the end of a file. What it says counts only if it read all of it, and shows what was made as well
        if (shown.Count > 0 && read >= file.Count && Missing(timed ? decoded : made, shown, near) is null)
        {
            if (Lost(shown) is not { } seen) return;
            at = seen;
        }
        // In parts once more, and read from the start; if that was so already, in one go
        throw new UnusablePartsException($"At {Seconds(at)} s the file has pictures that were not encoded", again: state.NoSearch ? null : "unusable") { Searched = true };
    }

    /// <summary>The times of the file's pictures without those its edit list hides, which ffmpeg reads and marks to be thrown away.</summary>
    /// <param name="file">The times of all of them, in the order they are stored</param>
    private async Task<List<double>> WithoutHiddenAsync(string ffprobe, string source, List<double> file, CancellationToken ct)
    {
        int code;
        string output, error;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StallLimit);
        try
        {
            (code, output, error) = await RunAsync(ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", source], null, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A big file on a slow disk. Decoding it tells too, and that may take as long as it gets further
            return file;
        }
        if (await SourceStoppedAsync(source, error, code, ct).ConfigureAwait(false) is { } stopped) throw stopped;
        var packets = new List<(double Time, bool Hidden)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Split(',') is [var at, var flags, ..]) packets.Add((double.TryParse(at, NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ? time : double.NaN, flags.Contains('D', StringComparison.Ordinal)));
        // The same packets in the same order, but for some before the first keyframe. Their times count from another moment: the same for all
        var extra = packets.Count - file.Count;
        if (code != 0 || extra < 0 || file.Count == 0) return file;
        // ffprobe's times are the ones to go by: after a cut in the middle ffmpeg reads times that go back, and lists others for those.
        // Most are the same but for that moment, or these are not the same packets
        var visible = file.Select((time, i) => (packets[i + extra].Time, Apart: packets[i + extra].Time - time, packets[i + extra].Hidden)).Where(p => !p.Hidden).ToList();
        if (visible.Count == 0 || visible.Any(p => double.IsNaN(p.Time))) return file;
        var usual = visible.Select(p => p.Apart).Order().ElementAt(visible.Count / 2);
        if (visible.Count(p => Math.Abs(p.Apart - usual) < 0.002) <= visible.Count / 2) return file;
        return visible.Select(p => p.Time - usual).ToList();
    }

    /// <summary>When ffmpeg shows each picture of the file, read from its start and decoded as in one go, with nothing encoded.</summary>
    /// <returns>Their times, and how many of the file's packets were read for it</returns>
    private async Task<(List<double> Times, int Read)> ShownAsync(string ffmpeg, string source, SourceInfo info, IReadOnlyList<PlannedRung> rungs, EncodeLadderSettings settings, string encoder, KeptEncode kept, Action<double> done, CancellationToken ct)
    {
        var run = ++kept.Now.LastRun;
        // How the file is read is said before its name
        var args = Arguments(source, info, rungs, rungs.Select(r => r.Name).ToList(), "libx264", settings).TakeWhile(a => a != "-filter_complex").ToList();
        args.AddRange(["-map", "0:v:0", "-c:v", "wrapped_avframe", "-fps_mode", "vfr", "-enc_time_base:v", "1/90000", "-f", "framehash", "-hash", "murmur3", KeptEncode.ShownName(run)]);
        args.AddRange(["-map", "0:v:0", "-c:v", "copy", "-f", "framehash", "-hash", "murmur3", KeptEncode.PacketsName(run)]);
        // The file's times count from the first of the tracks that are read, as where the pictures were encoded
        if (info.HasAudio) args.AddRange(["-map", "0:a:0", "-c:a", "copy", "-f", "null", "-"]);
        args.AddRange(["-progress", "pipe:1", "-nostats"]);
        var (code, error) = await FollowAsync(ffmpeg, source, info, args, kept, done, ct).ConfigureAwait(false);
        var shown = FrameList.Read(kept.PathOf(KeptEncode.ShownName(run))) ?? new FrameList();
        await ThrowIfStoppedAsync(ffmpeg, source, info, encoder, code, error, () =>
        {
            var seconds = shown.Frames.Count > 0 ? shown.Time(shown.Frames.Count - 1) : 0;
            return Task.FromResult(info.Missing(new SourceInfo(0, 0, 0, 0, false, seconds, seconds), sound: false) is null);
        }, ct).ConfigureAwait(false);
        return (Enumerable.Range(0, shown.Frames.Count).Select(shown.Time).ToList(), FrameList.Read(kept.PathOf(KeptEncode.PacketsName(run)))?.Frames.Count ?? 0);
    }

    /// <summary>Where the file has pictures for a while and none of them was made; null: nowhere.</summary>
    /// <param name="file">When each of the file's pictures is shown, in any order</param>
    /// <param name="made">When each that was made is</param>
    /// <param name="near">How far the two may be apart</param>
    internal static double? Missing(IReadOnlyList<double> file, IReadOnlyList<double> made, double near)
    {
        if (made.Count == 0) return 0;
        var (due, there) = (file.Order().ToList(), made.Order().ToList());
        // What is before the first is not shown in one go either: the first run began where the file does
        due.RemoveAll(t => t < there[0] - near);
        if (due.Count < 2) return null;
        var usual = (due[^1] - due[0]) / (due.Count - 1);
        var (before, lost) = (there[0], (double?)null);
        var next = 0;
        foreach (var t in due)
        {
            while (next < there.Count && there[next] < t - near) next++;
            if (next < there.Count && there[next] <= t + near)
            {
                if (lost is not null && t - before > LongestGap) return lost;
                (before, lost) = (t, null);
            }
            else lost ??= t;
        }
        return lost is not null && due[^1] + usual - before > LongestGap ? lost : null;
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
    /// <param name="first">How many of the first frames are compared</param>
    private sealed class FrameTail(string path, int first)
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
                First.AddRange(list.Frames.Take(first - First.Count));
                Last = list.Frames[^1].Pts;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there yet
            }
        }
    }
}
