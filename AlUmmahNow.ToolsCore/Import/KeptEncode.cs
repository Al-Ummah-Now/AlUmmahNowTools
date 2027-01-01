using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>What an encode is made of. Parts of one are never joined with parts of another.</summary>
/// <param name="Source">The file, by its bytes</param>
/// <param name="Settings">Everything ffmpeg is told: the rungs, their rates, the keyframes, the colours</param>
/// <param name="Encoder">The encoder</param>
/// <param name="Ffmpeg">The program's version</param>
/// <param name="Decoding">How the file is read</param>
public sealed record EncodeKey(string Source, string Settings, string Encoder, string Ffmpeg, SourceDecoding Decoding);

/// <summary>
/// What an encode has made so far, so that it goes on from there after a pause, or after the app was closed, updated or
/// crashed. The video is written in parts that each begin with a keyframe, and beside them one line for each frame: its time
/// and a hash of its picture. An encode that goes on begins at the first frame that is in no finished part, and shows
/// by those lines that it reads the same pictures there. It lives in <c>root/id/parts</c>, and goes with the file's work folder.
/// </summary>
public sealed class KeptEncode
{
    /// <summary>The folder in the file's work folder</summary>
    internal const string FolderName = "parts";

    /// <summary>The encode's share of the step; packaging is the rest</summary>
    internal const double EncodeShare = 0.9;

    /// <summary>The pictures' share of the step; the sound, where it is still to be made, and the join are the rest of the encode's</summary>
    internal const double PicturesShare = 0.85;

    private const string StateName = "kept.json";

    private readonly IStepContext _context;
    private readonly string _source;
    private State _state;
    private double _floor;
    /// <summary>There was a state, and nothing can be read of it (a power cut, a disk with a fault)</summary>
    private bool _unreadable;

    /// <summary>One run of ffmpeg, and how much of it is used: its first parts, and how many frames each has.</summary>
    internal sealed class Run
    {
        public int Number { get; set; }
        public List<int> Parts { get; set; } = new();
        public int Frames() => Parts.Sum();
    }

    internal sealed class State
    {
        public EncodeKey? Key { get; set; }
        /// <summary>The encoder this computer would have begun with, and those that had failed for this file</summary>
        public string? First { get; set; }
        public List<string> Tried { get; set; } = new();
        public List<Run> Runs { get; set; } = new();
        /// <summary>The run whose parts have not been counted yet: it was running when the state was written</summary>
        public int? Open { get; set; }
        public int LastRun { get; set; }
        /// <summary>The parts reach the end of the file</summary>
        public bool Ended { get; set; }
        /// <summary>Every rung is whole, and the parts are gone</summary>
        public bool Joined { get; set; }
        /// <summary>This ffmpeg cannot encode in parts: a stopped encode starts again</summary>
        public bool Whole { get; set; }
        public double Reached { get; set; }
        /// <summary>Frames are shown again to keep a steady rate, as this ffmpeg does by itself</summary>
        public bool Steady { get; set; }
        /// <summary>Each part's bytes, and each counted list's, as they were when they were finished</summary>
        public Dictionary<string, string> Hashes { get; set; } = new();
        /// <summary>Each rung's stream header, which the MP4 has once for all its parts</summary>
        public Dictionary<string, string> Headers { get; set; } = new();
        /// <summary>The joined files' sizes</summary>
        public Dictionary<string, long> Made { get; set; } = new();
        /// <summary>The run that read the file from its start to its end: it made the sound, and a list of every picture the file holds</summary>
        public int? Reading { get; set; }
        /// <summary>
        /// A place in this file cannot be found by its time: its clock was seen going back, or pictures were missing after one was
        /// searched for. It is always read from the start
        /// </summary>
        public bool NoSearch { get; set; }
    }

    /// <param name="directory">The file's work folder</param>
    /// <param name="source">The file, by its bytes</param>
    public KeptEncode(string directory, string source, IStepContext context)
    {
        Folder = Path.Combine(directory, FolderName);
        _source = source;
        _context = context;
        var state = Read(Folder);
        _unreadable = state is null && IsIn(directory);
        _state = state ?? new State();
        if (_state.Open is { } open && Seconds > 0 && FrameList.Read(FramesPath(open)) is { Frames.Count: > 0 } list)
        {
            Reach(PicturesShare * Math.Clamp(list.Time(list.Frames.Count - 1) / Seconds, 0, 1));
        }
        _floor = _state.Key?.Source == source && !_state.Whole ? _state.Reached : 0;
    }

    public string Folder { get; }

    internal string Source => _source;

    internal void Log(LogLevel level, string code, string text, params string[] args) => _context.Log(level, code, text, args);

    /// <summary>How long the encode is, for how far it is; read from the state's own key when it is opened again</summary>
    internal double Seconds { get => _seconds ??= ReadSeconds(); set => _seconds = value; }
    private double? _seconds;

    internal State Now => _state;

    /// <summary>There are parts of this file to go on from.</summary>
    internal bool GoesOn => _state.Key is { } key && key.Source == _source && !_state.Whole;

    /// <summary>What was made so far is of this file, and this is how it was to be read.</summary>
    internal SourceDecoding? Decoding => _state.Key is { } key && key.Source == _source && !_state.Whole ? key.Decoding : null;

    internal string PathOf(string name) => Path.Combine(Folder, name);
    internal static string PartName(int run, string rung, int index) => string.Create(CultureInfo.InvariantCulture, $"r{run}-{rung}-{index:00000}.nut");
    internal static string PartPattern(int run, string rung) => string.Create(CultureInfo.InvariantCulture, $"r{run}-{rung}-%05d.nut");
    internal static string ListName(int run, string rung) => string.Create(CultureInfo.InvariantCulture, $"r{run}-{rung}.csv");
    internal static string FramesName(int run) => string.Create(CultureInfo.InvariantCulture, $"r{run}-frames.txt");
    /// <summary>The time of every picture that run read, where the frames were chosen from them by time</summary>
    internal static string TimesName(int run) => string.Create(CultureInfo.InvariantCulture, $"r{run}-times.txt");
    /// <summary>The time of every picture in the file, as it is stored: ffmpeg decodes nothing for it</summary>
    internal static string PacketsName(int run) => string.Create(CultureInfo.InvariantCulture, $"r{run}-packets.txt");
    /// <summary>The time of every picture ffmpeg shows of the file when it is read from the start, as in one go</summary>
    internal static string ShownName(int run) => string.Create(CultureInfo.InvariantCulture, $"r{run}-shown.txt");
    internal static string SoundName(int run, int rate) => string.Create(CultureInfo.InvariantCulture, $"r{run}-sound-{rate}.m4a");
    internal string FramesPath(int run) => PathOf(FramesName(run));

    /// <summary>Shows how far the step is: never less than was shown before it was stopped, unless it starts again (which is said).</summary>
    public void Show(double fraction) => _context.Progress(Math.Max(_floor, fraction));

    /// <summary>
    /// The encoder to begin with: the one the parts were made with, when this computer would choose as it did then
    /// (those that failed for this file are not tried again).
    /// </summary>
    /// <param name="pick">The best encoder without these</param>
    internal async Task<string?> PickAsync(ISet<string> tried, Func<IReadOnlySet<string>, Task<string?>> pick)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        var first = await pick(none).ConfigureAwait(false);
        if (_state.Key is { } key && key.Source == _source && first == _state.First && first != key.Encoder && _state.Tried.Count > 0)
        {
            var failed = new HashSet<string>(_state.Tried, StringComparer.Ordinal);
            if (await pick(failed).ConfigureAwait(false) == key.Encoder)
            {
                tried.UnionWith(failed);
                return key.Encoder;
            }
        }
        if (_state.Key?.Encoder != first)
        {
            _state.First = first;
            _state.Tried = new();
        }
        return first;
    }

    /// <summary>This encoder failed for the file: what it made is no use to the next.</summary>
    internal void EncoderFailed(IEnumerable<string> tried)
    {
        var first = _state.First;
        // The step says what happened
        StartAgain("encoder_failed", said: true);
        (_state.First, _state.Tried) = (first, tried.ToList());
    }

    /// <summary>Begins or goes on: what is kept of anything else is dropped, and the row says why it starts again.</summary>
    /// <param name="whole">It is not encoded in parts, so it cannot go on once it is stopped</param>
    /// <param name="cannot">Why not</param>
    internal void Begin(EncodeKey key, double seconds, bool whole, string cannot = "not_kept")
    {
        if (_state.Key is { } old)
        {
            var why = old.Source != key.Source ? "source"
                : old.Encoder != key.Encoder || (old.Ffmpeg != key.Ffmpeg && old.Ffmpeg.Length > 0) ? "encoder"
                : old.Decoding != key.Decoding ? "damaged"
                : old.Settings != key.Settings ? "settings"
                : whole || _state.Whole ? cannot
                : null;
            // Reading it another way has its own line
            if (why is not null) StartAgain(why, said: why == "damaged");
        }
        else if (_unreadable) StartAgain("unusable", detail: "what was kept of it cannot be read");
        Seconds = seconds;
        _state.Key = key;
        _state.Whole = whole;
        Directory.CreateDirectory(Folder);
        Save();
        Show(0);
    }

    /// <summary>This encode was already being made in one go.</summary>
    internal bool IsWhole(EncodeKey key) => _state.Whole && _state.Key == key;

    /// <summary>Drops what was made. The row says why the percentage goes back.</summary>
    /// <param name="detail">What was found, for the log</param>
    internal void StartAgain(string why, bool said = false, string? detail = null)
    {
        var shown = _floor > 0 || _state.Reached > 0 || _state.Runs.Count > 0 || _state.Open is not null || _state.Whole || _unreadable;
        var (first, tried, last) = (_state.First, _state.Tried, _state.LastRun);
        Delete();
        _state = new State { First = first, Tried = tried, LastRun = last };
        _floor = 0;
        _unreadable = false;
        if (!shown) return;
        _context.Restarted(why);
        if (!said) _context.Log(LogLevel.Warning, "encode_restarted", "Encoding starts again: " + Reason(why) + (detail is null ? "" : $" ({detail})"), why);
        _context.Progress(0);
    }

    private static string Reason(string why) => why switch
    {
        "source" => "the file has changed",
        "encoder" => "another encoder or ffmpeg version is used",
        "settings" => "the encoding settings have changed",
        "not_kept" => "this ffmpeg cannot go on with a stopped encode",
        _ => "what was encoded before cannot be used",
    };

    internal void Reach(double fraction)
    {
        if (fraction > _state.Reached) _state.Reached = fraction;
    }

    /// <summary>Much of what was made is damaged: the row shows how far it really is.</summary>
    internal void GoBack(double fraction)
    {
        _floor = Math.Min(_floor, fraction);
        _state.Reached = Math.Min(_state.Reached, fraction);
        Show(0);
    }

    /// <summary>Remembers the parts that were just finished, as they are on the disk now.</summary>
    /// <returns>What is wrong when a part's stream header is not that of the parts before it; null when all is well</returns>
    internal string? Note(int run, IEnumerable<(string Rung, int Parts)> finished)
    {
        var noted = false;
        try
        {
            foreach (var (rung, parts) in finished)
            {
                for (var i = 0; i < parts; i++)
                {
                    if (_state.Hashes.ContainsKey(PartName(run, rung, i))) continue;
                    var bytes = File.ReadAllBytes(PathOf(PartName(run, rung, i)));
                    if (Header(bytes) is not { } header) continue;
                    if (!_state.Headers.TryAdd(rung, header) && _state.Headers[rung] != header) return $"{rung}: the encoder writes another stream header than before";
                    _state.Hashes[PartName(run, rung, i)] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    noted = true;
                }
            }
            if (noted) Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What is not remembered is encoded again
        }
        return null;
    }

    /// <summary>Remembers a file as it is now. One that cannot be read is not remembered, and not used.</summary>
    internal void NoteFile(string name)
    {
        if (Hash(name) is { } hash) _state.Hashes[name] = hash;
    }

    /// <summary>It was finished, and remembered.</summary>
    internal bool IsNoted(string name) => _state.Hashes.ContainsKey(name);

    /// <summary>The file has the bytes it had when it was finished.</summary>
    internal bool IsAsFinished(string name) => _state.Hashes.TryGetValue(name, out var hash) && hash == Hash(name);

    private string? Hash(string name)
    {
        try
        {
            using var file = new FileStream(PathOf(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexStringLower(SHA256.HashData(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Drops the first part that is not as it was finished, and all after it. True: there was one.</summary>
    internal bool DropDamaged(IEnumerable<string> rungs)
    {
        var names = rungs.ToList();
        for (var r = 0; r < _state.Runs.Count; r++)
        {
            var run = _state.Runs[r];
            var good = IsAsFinished(FramesName(run.Number)) ? run.Parts.TakeWhile((_, i) => names.All(n => IsAsFinished(PartName(run.Number, n, i)))).Count() : 0;
            if (good == run.Parts.Count) continue;
            run.Parts.RemoveRange(good, run.Parts.Count - good);
            _state.Runs.RemoveRange(good == 0 ? r : r + 1, _state.Runs.Count - (good == 0 ? r : r + 1));
            _state.Ended = false;
            Save();
            return true;
        }
        return false;
    }

    /// <summary>
    /// What a part says of its stream before its first frame: the encoder's own header (its settings, and x264's version), the
    /// size and the unit of the times. Null when there is none.
    /// </summary>
    private static string? Header(byte[] part)
    {
        var end = part.AsSpan().IndexOf(FirstFrame);
        return end > 0 ? Convert.ToHexStringLower(SHA256.HashData(part.AsSpan(0, end))) : null;
    }

    /// <summary>NUT's mark of a sync point, which every file has before its first frame</summary>
    private static ReadOnlySpan<byte> FirstFrame => [0x4E, 0x4B, 0xE4, 0xAD, 0xEE, 0xCA, 0x45, 0x69];

    /// <summary>
    /// Written whole or not at all. An encode never ends over it: without it, the next start goes on from what was written before.
    /// </summary>
    /// <returns>False: it could not be written</returns>
    internal bool Save() => Try(() =>
    {
        Directory.CreateDirectory(Folder);
        var path = PathOf(StateName);
        using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(file, new Saved(_state, Seconds));
            file.Flush(flushToDisk: true);
        }
        File.Move(path + ".new", path, overwrite: true);
    });

    /// <summary>
    /// Does something with a file, again a few times when it cannot: a virus scanner or an indexer may be reading a file that was
    /// just written, for a moment.
    /// </summary>
    /// <returns>False: it still could not</returns>
    internal static bool Try(Action act)
    {
        for (var wait = 25; ; wait *= 2)
        {
            try
            {
                act();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (wait > 400) return false;
                Thread.Sleep(wait);
            }
        }
    }

    /// <summary>Deletes what no state names: the parts of a run that was cut short, or that another copy of ffmpeg still wrote.</summary>
    internal void Tidy(IReadOnlySet<string> used)
    {
        List<string> files = [];
        Try(() => files = Directory.EnumerateFiles(Folder).ToList());
        foreach (var path in files)
        {
            var name = Path.GetFileName(path);
            if (name == StateName || used.Contains(name)) continue;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* It is in no list, and goes with the folder */ }
        }
    }

    /// <summary>As much of it as can be: what cannot be deleted now goes with the file's work folder.</summary>
    internal void Delete()
    {
        // The files the encode made, by name; a folder or a link in there is not ours
        if (!Directory.Exists(Folder)) return;
        Tidy(new HashSet<string>());
        Try(() => File.Delete(PathOf(StateName)));
    }

    /// <summary>There is something to go on from in this work folder.</summary>
    internal static bool IsIn(string directory) => File.Exists(Path.Combine(directory, FolderName, StateName));

    private sealed record Saved(State State, double Seconds);

    private double ReadSeconds() => ReadSaved(Folder)?.Seconds ?? 0;

    private static State? Read(string folder) => ReadSaved(folder)?.State;

    private static Saved? ReadSaved(string folder)
    {
        try
        {
            return JsonSerializer.Deserialize<Saved>(File.ReadAllText(Path.Combine(folder, StateName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>ffmpeg's own list of the frames it gave the encoders: the time and the picture's hash of each.</summary>
internal sealed class FrameList
{
    /// <summary>One unit of the times, in seconds</summary>
    public double Tick { get; private set; }

    public List<(long Pts, string Hash)> Frames { get; } = new();

    public double Time(int index) => Frames[index].Pts * Tick;

    /// <summary>
    /// The times at which its pictures are sent do not always go on: in a list of the file's own packets, its clock went back.
    /// (ffmpeg then gives them all the last time there was.)
    /// </summary>
    public bool GoesBack { get; private set; }
    private long _sent = long.MinValue;

    /// <summary>Null when nothing can be read of it. A last line that was cut short is left out.</summary>
    public static FrameList? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            var list = Parse(reader.ReadToEnd());
            return list.Tick > 0 ? list : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static FrameList Parse(string text)
    {
        var list = new FrameList();
        var at = 0;
        while (text.IndexOf('\n', at) is var end and >= 0)
        {
            list.Add(text.AsSpan(at, end - at).Trim());
            at = end + 1;
        }
        return list;
    }

    private void Add(ReadOnlySpan<char> line)
    {
        if (line.StartsWith("#tb 0:", StringComparison.Ordinal))
        {
            var parts = line[6..].ToString().Split('/');
            if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) Tick = n / d;
        }
        if (line.Length == 0 || line[0] == '#') return;
        // stream, dts, pts, duration, size, hash
        var cells = line.ToString().Split(',', StringSplitOptions.TrimEntries);
        if (cells.Length >= 6 && long.TryParse(cells[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts))
        {
            Frames.Add((pts, cells[5]));
            if (!long.TryParse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sent)) return;
            GoesBack |= sent <= _sent;
            _sent = sent;
        }
    }
}
