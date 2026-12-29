using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <param name="Path">Below the pair's folder, with <c>/</c></param>
/// <param name="Side">Name, size and date of its captions, thumbnail and dubs; empty: it has none</param>
/// <param name="Info">The same of its info files</param>
/// <param name="Near">All of these and the folder's table: once it stays the same, what goes with the video is there</param>
/// <param name="Unusable">type, empty or unfinished; null: it can be uploaded</param>
internal sealed record ListedVideo(string Path, long Size, long ModifiedMs, string Side, string Info, string Near, string? Unusable);

/// <param name="Csv">Each folder's metadata file, by folder</param>
internal sealed record FolderListing(IReadOnlyDictionary<string, ListedVideo> Videos, IReadOnlyDictionary<string, string> Csv);

/// <summary>
/// The videos in a folder by names, sizes and dates alone: no file is opened. Side files are told from their names, as
/// <see cref="FolderScanner"/> does when a video is added to the queue.
/// </summary>
internal static class FolderLister
{
    /// <summary>Videos the site does not take</summary>
    private static readonly HashSet<string> OtherVideos = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wmv", ".flv", ".mpg", ".mpeg", ".mts", ".m2ts", ".ts", ".3gp", ".ogv", ".vob", ".mxf", ".rmvb", ".asf",
    };

    private readonly record struct Entry(string Name, long Size, long ModifiedMs);

    /// <param name="only">These folders below it alone (<c>""</c> is the folder itself), without the ones inside them</param>
    /// <param name="seen">Called now and then with how many files were seen, so a share that went silent can be told from a slow one</param>
    public static FolderListing List(SourceAccess source, string folder, bool subfolders, IReadOnlyCollection<string>? only, Action<int> seen, CancellationToken ct) =>
        source.Scan(folder, root =>
        {
            var videos = new Dictionary<string, ListedVideo>(StringComparer.Ordinal);
            var csv = new Dictionary<string, string>(StringComparer.Ordinal);
            var count = 0;
            // The root itself must answer: one that is not there throws here, and is not an empty folder
            _ = Directory.EnumerateFileSystemEntries(root).Any();
            foreach (var start in only ?? [""])
            {
                var at = start.Length == 0 ? root : Path.Combine(root, start.Replace('/', Path.DirectorySeparatorChar));
                if (start.Length > 0 && !Directory.Exists(at)) continue;
                var folders = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
                foreach (var (inFolder, entry) in Files(at, only is null && subfolders))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count % 200 == 0) seen(count);
                    if (!folders.TryGetValue(inFolder, out var files)) folders[inFolder] = files = new();
                    files.Add(entry);
                }
                var pictures = folders.Where(f => Path.GetFileName(f.Key).Equals(FolderScanner.ThumbnailsFolder, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(f => Path.GetDirectoryName(f.Key)!).ToDictionary(f => f.Key, f => f.First().Value);
                foreach (var (inFolder, files) in folders)
                {
                    if (Path.GetFileName(inFolder).Equals(FolderScanner.ThumbnailsFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    var below = Path.GetRelativePath(root, inFolder).Replace(Path.DirectorySeparatorChar, '/');
                    if (below == ".") below = "";
                    One(below, files, pictures.GetValueOrDefault(inFolder) ?? [], UnfinishedDownloads.IsIn(inFolder, root), videos, csv);
                }
            }
            seen(count);
            return new FolderListing(videos, csv);
        }, ct);

    private static IEnumerable<(string Folder, Entry Entry)> Files(string root, bool subfolders)
    {
        static bool IsThumbnails(ReadOnlySpan<char> name) => name.Equals(FolderScanner.ThumbnailsFolder, StringComparison.OrdinalIgnoreCase);
        return new FileSystemEnumerable<(string, Entry)>(root,
            (ref FileSystemEntry e) => (e.Directory.ToString(), new Entry(e.FileName.ToString(), e.Length, e.LastWriteTimeUtc.ToUnixTimeMilliseconds())),
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && !e.FileName.StartsWith(".") && (e.Attributes & FolderScanner.Skipped) == 0,
            // .thumbs may be hidden, and is looked into also when subfolders are off
            ShouldRecursePredicate = (ref FileSystemEntry e) => IsThumbnails(e.FileName)
                ? (e.Attributes & FolderScanner.Skipped & ~FileAttributes.Hidden) == 0
                : subfolders && !e.FileName.StartsWith(".") && (e.Attributes & FolderScanner.Skipped) == 0,
        };
    }

    private static void One(string folder, List<Entry> files, List<Entry> thumbnails, bool downloads, Dictionary<string, ListedVideo> videos, Dictionary<string, string> csv)
    {
        string At(string name) => folder.Length == 0 ? name : folder + "/" + name;
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) UnfinishedDownloads.IndexSibling(file.Name, titles);

        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var side = new Dictionary<string, List<Entry>>();
        var info = new Dictionary<string, List<Entry>>();
        var found = new List<(Entry File, string? Unusable)>();
        var rest = new List<Entry>();
        foreach (var file in files.OrderBy(f => Path.GetFileNameWithoutExtension(f.Name).Length))
        {
            var stem = Path.GetFileNameWithoutExtension(file.Name);
            if (downloads || UnfinishedDownloads.IsIndexed(file.Name, titles))
            {
                if (UnfinishedDownloads.VideoName(file.Name) is not null) found.Add((file, "unfinished"));
            }
            else if (FolderScanner.IsVideo(file.Name))
            {
                if (FolderScanner.DubSuffix(stem) is not null && owners.TryGetValue(stem[..stem.LastIndexOf('.')], out var owner))
                {
                    Add(side, owner, file);
                    continue;
                }
                found.Add((file, file.Size == 0 ? "empty" : null));
                owners.TryAdd(stem, file.Name);
            }
            else if (OtherVideos.Contains(Path.GetExtension(file.Name))) found.Add((file, "type"));
            else rest.Add(file);
        }

        var csvs = rest.Where(f => f.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).ToList();
        var tables = csvs.Where(f => f.Name.Equals("metadata.csv", StringComparison.OrdinalIgnoreCase)).Concat(csvs.Count == 1 ? csvs : []).Take(1).ToList();
        foreach (var table in tables) csv[folder] = At(table.Name);
        var near = tables.Count > 0 ? $"{tables[0].Name}|{tables[0].Size}|{tables[0].ModifiedMs}" : "";

        foreach (var file in rest) Place(file, thumbnailOnly: false);
        foreach (var file in thumbnails) Place(file, thumbnailOnly: true);

        void Place(Entry file, bool thumbnailOnly)
        {
            var extension = Path.GetExtension(file.Name);
            var picture = FolderScanner.ImageTypes.ContainsKey(extension);
            if (thumbnailOnly && !picture) return;
            var into = picture || FolderScanner.CaptionTypes.Contains(extension, StringComparer.OrdinalIgnoreCase) || FolderScanner.AudioTypes.Contains(extension) ? side
                : extension.ToLowerInvariant() is ".json" or ".txt" or ".description" ? info : null;
            if (into is null) return;
            // The longest name first, as the scan does: talk.part2.ar.srt belongs to talk.part2.mp4 ahead of talk.mp4
            for (var dot = file.Name.LastIndexOf('.'); dot > 0; dot = file.Name.LastIndexOf('.', dot - 1))
            {
                if (!owners.TryGetValue(file.Name[..dot], out var owner)) continue;
                Add(into, owner, file);
                return;
            }
        }

        foreach (var (file, unusable) in found)
        {
            var (sides, infos) = (Signature(side, file.Name), Signature(info, file.Name));
            videos[At(file.Name)] = new ListedVideo(At(file.Name), file.Size, file.ModifiedMs, sides, infos, sides + infos + near is { Length: > 0 } all ? Hash(all) : "", unusable);
        }

        static void Add(Dictionary<string, List<Entry>> to, string owner, Entry file)
        {
            if (!to.TryGetValue(owner, out var list)) to[owner] = list = new();
            list.Add(file);
        }
    }

    /// <summary>Without the video's own name, so a file that was renamed with its side files has the same ones.</summary>
    private static string Signature(Dictionary<string, List<Entry>> of, string video)
    {
        if (!of.TryGetValue(video, out var files)) return "";
        var stem = Path.GetFileNameWithoutExtension(video).Length;
        return Hash(string.Join('\n', files.Select(f => $"{f.Name[stem..]}|{f.Size}|{f.ModifiedMs}").Order(StringComparer.Ordinal)));
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 12);
}
