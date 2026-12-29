using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>Something the scan noticed about a file, shown in the review table in the app's words.</summary>
public enum ScanNoteCode
{
    /// <summary>A caption file without a language in its name or the metadata, whose text did not tell its language either</summary>
    CaptionLanguageUnknown,
    /// <summary>Two caption files for one language have different content</summary>
    CaptionLanguageTwice,
    /// <summary>The video's <c>name.json</c> could not be read</summary>
    MetadataUnreadable,
    /// <summary>The folder's CSV could not be read</summary>
    CsvUnreadable,
    /// <summary>Its name is one a downloader gives a file it has not finished</summary>
    UnfinishedDownload = 5, // Keep the value stored by earlier app versions.
    CaptionUnreadable,
    DubWithoutVideo,
    DubLanguageTwice,
    DubMatchesOriginal,
    /// <summary>A publish date or visibility is given and cannot be understood; the detail is what is written there</summary>
    ValueUnclear,
}

public sealed record ScanNote(ScanNoteCode Code, string Detail)
{
    public string? UsedFile { get; init; }
}

public sealed record CaptionFile(string Language, string Path)
{
    /// <summary>The language was read from the file's text (<see cref="CaptionLanguageDetector"/>), not from its name or the metadata.</summary>
    public bool Detected { get; init; }
}

public sealed record DubFile(string Language, string Path);

/// <summary>A video found in the folder, with its sidecar files.</summary>
public sealed record ScannedVideo(
    string Path,
    long Size,
    long LastModifiedMs,
    string MimeType,
    IReadOnlyList<CaptionFile> Captions,
    string? ChaptersPath,
    string? ThumbnailPath,
    string? MetadataPath,
    ImportMetadata Metadata,
    IReadOnlyList<ScanNote> Notes)
{
    public IReadOnlyList<DubFile> Dubs { get; init; } = Array.Empty<DubFile>();

    public string FileName => System.IO.Path.GetFileName(Path);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPlaceholderTitle => CaptionTitles.IsPlaceholder(Metadata);

    /// <summary>Caption files whose language is still unknown (<see cref="ScanNoteCode.CaptionLanguageUnknown"/>): usable for title review, and the person can choose their language.</summary>
    public IReadOnlyList<string> UnlabelledCaptionPaths { get; init; } = Array.Empty<string>();

    /// <summary>Chapter lines from yt-dlp metadata, used when the video has no chapter sidecar.</summary>
    public string? InfoChapters { get; init; }

    /// <summary>
    /// Why what its info files say is not known, so it is not to be uploaded: info_unreadable, table_unreadable or value_unclear.
    /// Without them a video with a date to come, or a private one, would be public at once. Null: it is known.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Unread { get; init; }
}

public sealed record ScanResult(IReadOnlyList<ScannedVideo> Videos, IReadOnlyList<ScanNote> Notes)
{
    /// <summary>Left out: unfinished downloads (<see cref="UnfinishedDownloads"/>), which can be added all the same</summary>
    public IReadOnlyList<ScannedVideo> Unfinished { get; init; } = Array.Empty<ScannedVideo>();
}

/// <summary>
/// Finds the videos in a folder and their sidecars, named after the video (<c>lesson-01.mp4</c>):
/// <list type="bullet">
/// <item>captions <c>lesson-01.ar.srt</c>, <c>lesson-01.en.vtt</c>, <c>lesson-01.sbv</c> (a file without a language takes
/// the video's language from its metadata, else the one its text is in (<see cref="CaptionLanguageDetector"/>), else
/// the batch's when one is given);</item>
/// <item>chapters <c>lesson-01.chapters.txt</c> (lines such as <c>0:00 Introduction</c>) or <c>lesson-01.chapters.json</c>;</item>
/// <item>a thumbnail <c>lesson-01.jpg</c> (with optional <c>.thumbnail</c>, <c>.thumb</c>, or <c>.cover</c>
/// before the <c>.jpg</c>, <c>.jpeg</c>, <c>.png</c>, or <c>.webp</c> extension).
/// The same case-insensitive names work in <c>.thumbs</c> when there is no thumbnail beside the video.
/// That folder is only used to look for thumbnails.</item>
/// <item>metadata from the folder's CSV (<see cref="MetadataCsv"/>), then yt-dlp's <c>lesson-01.info.json</c>,
/// then <c>lesson-01.json</c>, with later sources overriding fields they provide. The scanner uses
/// yt-dlp's title, description, tags, upload date, and language, plus its chapters when there is no
/// chapter sidecar. A title or description without a language goes into the Arabic or English field by its letters.
/// yt-dlp's <c>lesson-01.description</c> is read only when none of them has a description.</item>
/// </list>
/// </summary>
public static class FolderScanner
{
    internal static readonly Regex LanguagePattern = new("^[a-z]{2,3}(-[a-z0-9]{2,8})*$", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> VideoTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/x-m4v",
        [".mov"] = "video/quicktime",
        [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
    };

    /// <summary>Hidden and system files, and links (a link could point outside the folder, or loop back into it)</summary>
    internal const System.IO.FileAttributes Skipped = System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System | System.IO.FileAttributes.ReparsePoint;

    internal static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m4a", ".mp3", ".aac", ".opus", ".wav", ".flac",
    };

    private static readonly Dictionary<string, string> DubCultures = CultureInfo.GetCultures(CultureTypes.AllCultures)
        .Where(culture => LanguagePattern.IsMatch(culture.Name.ToLowerInvariant()))
        .ToDictionary(culture => culture.Name, culture => culture.Name, StringComparer.OrdinalIgnoreCase);

    internal static readonly string[] CaptionTypes = { ".vtt", ".srt", ".sbv" };

    internal static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
    };

    private static readonly string[] ThumbnailWords = { "", "thumbnail", "thumb", "cover" };
    internal const string ThumbnailsFolder = ".thumbs";

    /// <summary>The language of a dub named after its video (<c>lesson.en.mp4</c>, <c>lesson.en.m4a</c>).</summary>
    internal static string? DubSuffix(string stem)
    {
        var dot = stem.LastIndexOf('.');
        return dot > 0 && DubCultures.TryGetValue(stem[(dot + 1)..].Replace('_', '-'), out var language)
            ? language
            : null;
    }

    public static bool IsVideo(string path) => VideoTypes.ContainsKey(Path.GetExtension(path));

    public static string MimeTypeOf(string path) => VideoTypes.TryGetValue(Path.GetExtension(path), out var t) ? t : "video/mp4";

    /// <param name="folder">The folder to scan.</param>
    /// <param name="includeSubfolders">Also every folder inside it (each may have its own CSV).</param>
    /// <param name="batchLanguage">
    /// The last resort for caption files named without a language, when neither the video's metadata nor the file's text
    /// tells it. The app passes none (it asks per file); the scale benchmark and its fixture folders pass one.
    /// </param>
    /// <remarks>A folder on a mapped drive is read through its network path; every path in the result is under <paramref name="folder"/>, as it was chosen.</remarks>
    public static ScanResult Scan(string folder, bool includeSubfolders, string? batchLanguage, CancellationToken ct = default, SourceAccess? source = null) =>
        Scan(source ?? SourceAccess.Default, folder, includeSubfolders, batchLanguage, ct);

    private static ScanResult Scan(SourceAccess source, string folder, bool includeSubfolders, string? batchLanguage, CancellationToken ct) =>
        source.Scan(folder, root => ScanRoot(source, root, folder, includeSubfolders, batchLanguage, ct), ct);

    /// <summary>These videos of one folder alone, by name: the side files of the others are not read.</summary>
    internal static ScanResult ScanFiles(SourceAccess source, string folder, IReadOnlySet<string> names, CancellationToken ct) =>
        source.Scan(folder, root => ScanRoot(source, root, folder, false, null, ct, names), ct);

    private static ScanResult ScanRoot(SourceAccess source, string root, string folder, bool includeSubfolders, string? batchLanguage, CancellationToken ct, IReadOnlySet<string>? only = null)
    {
        string Show(string path) => root == folder ? path : Path.Combine(folder, Path.GetRelativePath(root, path));
        var videos = new List<ScannedVideo>();
        var notes = new List<ScanNote>();
        var unfinished = new List<ScannedVideo>();
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).Equals(ThumbnailsFolder, StringComparison.OrdinalIgnoreCase))
            return new ScanResult(videos, notes);

        var folders = includeSubfolders
            ? new[] { root }.Concat(VisibleSubfolders(root))
            : new[] { root };
        foreach (var dir in folders)
        {
            ct.ThrowIfCancellationRequested();
            var downloads = UnfinishedDownloads.IsIn(dir, root);
            ScanOne(source, dir, Show, batchLanguage, downloads, videos, unfinished, notes, ct, only);
        }
        return new ScanResult(videos, notes) { Unfinished = unfinished };
    }

    private static IEnumerable<string> VisibleSubfolders(string root) =>
        new FileSystemEnumerable<string>(root, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = Skipped })
        {
            ShouldIncludePredicate = VisibleDirectory,
            ShouldRecursePredicate = VisibleDirectory,
        };

    private static bool VisibleDirectory(ref FileSystemEntry entry) => entry.IsDirectory && !entry.FileName.StartsWith(".");

    private static IEnumerable<string> VisibleFiles(string dir) =>
        Directory.EnumerateFiles(dir, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = Skipped })
            .Where(f => !Path.GetFileName(f).StartsWith('.'));

    private static IReadOnlyList<string> ThumbnailFiles(string dir)
    {
        try
        {
            // Only the .thumbs directory itself is allowed to be hidden.
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = Skipped & ~FileAttributes.Hidden,
                MatchCasing = MatchCasing.CaseInsensitive,
            };
            return Directory.EnumerateDirectories(dir, ThumbnailsFolder, options)
                .SelectMany(VisibleFiles)
                .Where(f => ImageTypes.ContainsKey(Path.GetExtension(f)))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>That file alone: a share that drops is the scan's to try again.</summary>
    private static bool Unreadable(SourceAccess source, Exception ex, string path) => ex is FormatException
        || (ex is IOException or UnauthorizedAccessException && ReadFailure.Of(ex, source.IsNetwork(path)).Kind != ReadKind.Network);

    private static string Why(Exception ex) => ex is FormatException ? ex.Message : ImportQueue.Describe(ex);

    private static void ScanOne(SourceAccess source, string dir, Func<string, string> show, string? batchLanguage,
        bool downloadFolder, List<ScannedVideo> videos, List<ScannedVideo> unfinished, List<ScanNote> notes, CancellationToken ct, IReadOnlySet<string>? only = null)
    {
        var candidates = new List<(string Path, string Base)>();
        var audioFiles = new List<(string Path, string Base)>();
        var downloadMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? metadataCsv = null, firstCsv = null;
        var csvCount = 0;
        foreach (var file in VisibleFiles(dir))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            UnfinishedDownloads.IndexSibling(name, downloadMarkers);
            if (UnfinishedDownloads.VideoName(name) is { } videoName && (IsVideo(videoName) || !Path.HasExtension(videoName)))
                candidates.Add((file, Path.GetFileNameWithoutExtension(name)));
            else if (AudioTypes.Contains(Path.GetExtension(name)))
                audioFiles.Add((file, Path.GetFileNameWithoutExtension(name)));
            else if (Path.GetExtension(name).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                csvCount++;
                firstCsv ??= file;
                if (name.Equals("metadata.csv", StringComparison.OrdinalIgnoreCase)) metadataCsv ??= file;
            }
        }

        MetadataCsv? csv = null;
        var csvPath = metadataCsv ?? (csvCount == 1 ? firstCsv : null);
        if (csvPath is not null)
        {
            try
            {
                csv = MetadataCsv.Parse(File.ReadAllText(csvPath, Encoding.UTF8));
            }
            catch (Exception ex) when (Unreadable(source, ex, csvPath))
            {
                notes.Add(new ScanNote(ScanNoteCode.CsvUnreadable, $"{Path.GetFileName(csvPath)}: {Why(ex)}"));
            }
        }

        var videoFiles = candidates.OrderBy(v => v.Path, StringComparer.OrdinalIgnoreCase)
            .Select(v => (v.Path, v.Base, Download: UnfinishedDownloads.IsIndexed(Path.GetFileName(v.Path), downloadMarkers)))
            .Where(v => v.Download || IsVideo(v.Path)).ToArray();
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dubPaths = new HashSet<string>(StringComparer.Ordinal);
        var dubs = new Dictionary<string, List<DubFile>>();
        var orphanPaths = new HashSet<string>(StringComparer.Ordinal);
        var videoPaths = videoFiles.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);

        foreach (var video in videoFiles.OrderBy(file => file.Base.Length))
        {
            if (!video.Download && !downloadFolder && FindDubOwner(video.Base) is { } match)
            {
                AddDub(match.Owner, match.Language, video.Path);
                dubPaths.Add(video.Path);
                continue;
            }

            if (!video.Download && !downloadFolder && DubSuffix(video.Base) is not null)
                orphanPaths.Add(video.Path);
            owners.TryAdd(video.Base, video.Path);
        }

        foreach (var audio in audioFiles)
        {
            if (!downloadFolder && FindDubOwner(audio.Base) is { } match)
                AddDub(match.Owner, match.Language, audio.Path);
            else if (DubSuffix(audio.Base) is not null)
                notes.Add(new ScanNote(ScanNoteCode.DubWithoutVideo, Path.GetFileName(audio.Path)));
        }

        (string Owner, string Language)? FindDubOwner(string stem)
        {
            if (DubSuffix(stem) is { } language &&
                owners.TryGetValue(stem[..stem.LastIndexOf('.')], out var owner) &&
                IsVideo(owner) && !UnfinishedDownloads.IsIndexed(Path.GetFileName(owner), downloadMarkers))
                return (owner, language);
            return null;
        }

        void AddDub(string owner, string language, string path)
        {
            if (!dubs.TryGetValue(owner, out var files)) dubs[owner] = files = new();
            files.Add(new DubFile(language, path));
        }

        var sidecars = new Dictionary<string, List<(string Path, string Remainder, bool ThumbnailOnly)>>();
        if (videoFiles.Length > 0)
        {
            foreach (var file in VisibleFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (!videoPaths.Contains(file)) AddSidecar(file, thumbnailOnly: false);
            }
            foreach (var file in ThumbnailFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                AddSidecar(file, thumbnailOnly: true);
            }
        }

        void AddSidecar(string file, bool thumbnailOnly)
        {
            var name = Path.GetFileName(file);
            var extension = Path.GetExtension(name);
            if (!ImageTypes.ContainsKey(extension) && !extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".description", StringComparison.OrdinalIgnoreCase)
                && !CaptionTypes.Contains(extension, StringComparer.OrdinalIgnoreCase))
                return;
            // Try the longest stem first: talk.part2.ar.srt belongs to talk.part2.mp4 ahead of talk.mp4.
            var dot = name.LastIndexOf('.', name.Length - 2);
            while (dot >= 0)
            {
                if (owners.TryGetValue(name[..dot], out var owner))
                {
                    if (!sidecars.TryGetValue(owner, out var entries)) sidecars[owner] = entries = new();
                    entries.Add((file, name[(dot + 1)..], thumbnailOnly));
                    return;
                }
                dot = dot == 0 ? -1 : name.LastIndexOf('.', dot - 1);
            }
        }

        foreach (var (video, videoBase, download) in videoFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (dubPaths.Contains(video) || only?.Contains(Path.GetFileName(video)) == false) continue;
            var info = new FileInfo(video);
            var own = new List<ScanNote>();
            if (orphanPaths.Contains(video)) own.Add(new ScanNote(ScanNoteCode.DubWithoutVideo, info.Name));
            string? metadataPath = null, infoPath = null, descriptionPath = null, chaptersPath = null, thumbnailPath = null;
            ImportMetadata? fromJson = null;
            YtDlpInfo? fromInfo = null;
            var captionFiles = new List<(string Path, string? Named)>();
            foreach (var (path, rest, thumbnailOnly) in sidecars.Remove(video, out var entries)
                ? entries.OrderBy(entry => entry.ThumbnailOnly).ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                : Enumerable.Empty<(string, string, bool)>())
            {
                // "ar.srt" → ".srt" and "ar"; "jpg" → ".jpg" and ""
                var dot = rest.LastIndexOf('.');
                var ext = "." + rest[(dot + 1)..].ToLowerInvariant();
                var middle = dot < 0 ? "" : rest[..dot];
                if (ImageTypes.ContainsKey(ext) && ThumbnailWords.Contains(middle, StringComparer.OrdinalIgnoreCase))
                {
                    thumbnailPath ??= path;
                }
                else if (thumbnailOnly)
                {
                    continue;
                }
                else if (rest.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    metadataPath = path;
                    try
                    {
                        fromJson = MetadataJson.Parse(File.ReadAllText(path, Encoding.UTF8));
                    }
                    catch (Exception ex) when (Unreadable(source, ex, path))
                    {
                        own.Add(new ScanNote(ScanNoteCode.MetadataUnreadable, $"{Path.GetFileName(path)}: {Why(ex)}"));
                    }
                }
                else if (rest.Equals("info.json", StringComparison.OrdinalIgnoreCase))
                {
                    infoPath = path;
                    try
                    {
                        fromInfo = YtDlpInfo.Read(path);
                    }
                    catch (Exception ex) when (Unreadable(source, ex, path))
                    {
                        own.Add(new ScanNote(ScanNoteCode.MetadataUnreadable, $"{Path.GetFileName(path)}: {Why(ex)}"));
                    }
                }
                else if (rest.Equals("description", StringComparison.OrdinalIgnoreCase))
                {
                    descriptionPath = path;
                }
                else if (middle.Equals("chapters", StringComparison.OrdinalIgnoreCase) && ext is ".txt" or ".json")
                {
                    chaptersPath ??= path;
                }
                else if (CaptionTypes.Contains(ext))
                {
                    var suffix = middle.EndsWith(".forced", StringComparison.OrdinalIgnoreCase) ? middle[..^7] : middle;
                    var language = ImportMetadata.LanguageCode(suffix);
                    if (suffix.Length > 0 && language is null) continue;
                    captionFiles.Add((path, language));
                }
            }

            var metadata = new ImportMetadata { FallbackTitle = videoBase }
                .Merge(csv?.For(info.Name))
                .Merge(fromInfo?.Metadata)
                .Merge(fromJson);
            if (descriptionPath is not null && metadata.Description is null)
            {
                try
                {
                    var (en, ar) = ImportMetadata.ByLanguage(YtDlpDescription.Read(descriptionPath), metadata.Language);
                    metadata = metadata with { DescriptionEn = en, DescriptionAr = ar };
                }
                catch (Exception ex) when (Unreadable(source, ex, descriptionPath))
                {
                    own.Add(new ScanNote(ScanNoteCode.MetadataUnreadable, $"{Path.GetFileName(descriptionPath)}: {Why(ex)}"));
                    descriptionPath = null;
                }
            }
            else
            {
                descriptionPath = null;
            }
            var batch = ImportMetadata.LanguageCode(batchLanguage);
            // The name, then the metadata, then the text, then the batch; null: unknown, the person chooses.
            var resolved = captionFiles.Select(file => file.Named is { } named
                    ? new CaptionCandidate(file.Path, named, Named: true, Detected: false)
                    : metadata.Language is { } language
                        ? new CaptionCandidate(file.Path, language, Named: false, Detected: false)
                        : DetectLanguage(source, file.Path) is { } detected
                            ? new CaptionCandidate(file.Path, detected, Named: false, Detected: true)
                            : new CaptionCandidate(file.Path, batch, Named: false, Detected: false))
                .ToList();
            var captions = SelectCaptions(source, resolved, show, own, ct);

            var isDownload = download || downloadFolder;
            if (isDownload) own.Add(new ScanNote(ScanNoteCode.UnfinishedDownload, info.Name));

            var selectedDubs = new List<DubFile>();
            if (dubs.TryGetValue(video, out var related))
            {
                foreach (var language in related.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(file => file.Path, StringComparer.Ordinal).GroupBy(file => file.Language))
                {
                    var first = language.First();
                    foreach (var duplicate in language.Skip(1))
                        own.Add(new ScanNote(ScanNoteCode.DubLanguageTwice, Path.GetFileName(duplicate.Path))
                        {
                            UsedFile = Path.GetFileName(first.Path),
                        });
                    if (string.Equals(metadata.Language, first.Language, StringComparison.OrdinalIgnoreCase))
                        own.Add(new ScanNote(ScanNoteCode.DubMatchesOriginal, Path.GetFileName(first.Path)));
                    else
                        selectedDubs.Add(first with { Path = show(first.Path) });
                }
            }

            foreach (var unclear in new[] { metadata.UnclearDate, metadata.UnclearVisibility }.OfType<string>())
                own.Add(new ScanNote(ScanNoteCode.ValueUnclear, unclear));
            var unread = own.Any(n => n.Code == ScanNoteCode.MetadataUnreadable) ? "info_unreadable"
                : csvPath is not null && csv is null ? "table_unreadable"
                : own.Any(n => n.Code == ScanNoteCode.ValueUnclear) ? "value_unclear" : null;

            metadataPath ??= infoPath ?? descriptionPath;
            (isDownload ? unfinished : videos).Add(new ScannedVideo(
                show(video),
                info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                MimeTypeOf(isDownload ? UnfinishedDownloads.VideoName(info.Name) ?? video : video),
                captions,
                chaptersPath is null ? null : show(chaptersPath),
                thumbnailPath is null ? null : show(thumbnailPath),
                metadataPath is null ? null : show(metadataPath),
                metadata,
                own)
            {
                Dubs = selectedDubs,
                UnlabelledCaptionPaths = resolved.Where(caption => caption.Language is null).Select(caption => show(caption.Path)).ToArray(),
                Unread = unread,
                InfoChapters = chaptersPath is null ? fromInfo?.Chapters : null,
            });
        }
    }
    private sealed record CaptionCandidate(string Path, string? Language, bool Named, bool Detected);

    /// <summary>The language of a caption file's text, or null when unsure or unreadable (a share that drops is the scan's to try again).</summary>
    private static string? DetectLanguage(SourceAccess source, string path)
    {
        try
        {
            return CaptionLanguageDetector.Detect(path);
        }
        catch (Exception ex) when (Unreadable(source, ex, path))
        {
            return null;
        }
    }

    private static List<CaptionFile> SelectCaptions(SourceAccess source, List<CaptionCandidate> files,
        Func<string, string> show, List<ScanNote> notes, CancellationToken ct)
    {
        var captions = new List<CaptionFile>();
        foreach (var group in files.GroupBy(f => f.Language))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Key is null)
            {
                foreach (var file in group)
                    notes.Add(new ScanNote(ScanNoteCode.CaptionLanguageUnknown, Path.GetFileName(file.Path)));
                continue;
            }

            // A file named with its language comes first.
            var ordered = group.OrderBy(f => !f.Named)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Path, StringComparer.Ordinal).ToArray();
            var used = ordered[0];
            if (ordered.Length > 1)
            {
                var compared = ordered.Select(file => (File: file, Text: ReadCaptionForComparison(source, file.Path, notes))).ToList();
                var winner = compared.Where(c => c.Text is not null).OrderByDescending(c => c.Text!.Value.Timed).FirstOrDefault();
                if (winner.File is null) continue;
                used = winner.File;
                foreach (var other in compared.Where(c => c.Text is not null && c.Text != winner.Text))
                    notes.Add(new ScanNote(ScanNoteCode.CaptionLanguageTwice, Path.GetFileName(other.File.Path)) { UsedFile = Path.GetFileName(used.Path) });
            }
            captions.Add(new CaptionFile(group.Key, show(used.Path)) { Detected = used.Detected });
        }
        return captions;
    }

    private static (bool Timed, string Cues)? ReadCaptionForComparison(SourceAccess source, string path, List<ScanNote> notes)
    {
        try
        {
            // Only inspect competing sidecars and bound the read even if a file grows during the scan.
            var text = CaptionText.Read(path);
            return (CaptionComparison.HasTimedCue(text), CaptionComparison.Normalize(path, text));
        }
        catch (Exception ex) when (Unreadable(source, ex, path))
        {
            notes.Add(new ScanNote(ScanNoteCode.CaptionUnreadable, Path.GetFileName(path)));
            return null;
        }
    }

}

/// <summary>Chapters for the attach step: the text file as it is, or a JSON list turned into the same lines.</summary>
public static class ChapterFile
{
    /// <summary>
    /// The chapter lines (<c>0:00 Introduction</c>). A JSON file is a list, or <c>{ "chapters": [...] }</c>, of
    /// <c>{ "start": "1:05" | 65, "title": "…" }</c> (also <c>time</c>, <c>startTime</c>, <c>name</c>).
    /// </summary>
    /// <exception cref="FormatException">The JSON is not a chapter list.</exception>
    public static string Read(string path) => Parse(path, File.ReadAllText(path, Encoding.UTF8));

    /// <param name="path">For its extension: JSON or text.</param>
    public static string Parse(string path, string text)
    {
        return Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ? FromJson(text) : text.Trim();
    }

    public static string FromJson(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
        using var parsed = document;
        var root = parsed.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("chapters", out var inner)) root = inner;
        if (root.ValueKind != JsonValueKind.Array) throw new FormatException("The chapters file is not a list");
        var lines = new List<string>();
        foreach (var c in root.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) throw new FormatException("Each chapter needs a start and a title");
            var start = Seconds(Get(c, "start", "time", "startTime"));
            var title = Get(c, "title", "name") is { ValueKind: JsonValueKind.String } t ? t.GetString()?.Trim() : null;
            if (start is null || string.IsNullOrEmpty(title)) throw new FormatException("Each chapter needs a start and a title");
            lines.Add($"{Stamp(start.Value)} {title}");
        }
        if (lines.Count == 0) throw new FormatException("The chapters file is empty");
        return string.Join("\n", lines);
    }

    private static JsonElement? Get(JsonElement o, params string[] names)
    {
        foreach (var p in o.EnumerateObject())
        {
            if (names.Any(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase))) return p.Value;
        }
        return null;
    }

    private static double? Seconds(JsonElement? v)
    {
        if (v is null) return null;
        if (v.Value.ValueKind == JsonValueKind.Number) return v.Value.GetDouble() >= 0 ? v.Value.GetDouble() : null;
        if (v.Value.ValueKind != JsonValueKind.String) return null;
        var parts = v.Value.GetString()!.Trim().Split(':');
        if (parts.Length is < 1 or > 3) return null;
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0) return null;
            total = total * 60 + n;
        }
        return total;
    }

    internal static string Stamp(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Floor(seconds));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}:{t.Seconds:00}");
    }
}
