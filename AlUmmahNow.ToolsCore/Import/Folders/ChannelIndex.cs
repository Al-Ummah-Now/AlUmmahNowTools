using System.Text;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>A video of the channel, or a file that was imported into it, with what the site knows of the file.</summary>
internal sealed class ChannelEntry
{
    public string? VideoId { get; init; }
    public string? ItemId { get; init; }
    /// <summary>there, deleted, needs_file, unfinished or unknown</summary>
    public string Is { get; init; } = "";
    /// <summary>0: not known</summary>
    public long Size { get; init; }
    public string? Name { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>The hash of its first and last MiB; the site may find it out later</summary>
    public string? Edges { get; set; }
    public double? Seconds { get; init; }
    public string? Title { get; init; }
    /// <summary>The site can find out <see cref="Edges"/></summary>
    public bool HasOriginal { get; init; }

    public bool IsThere => Is == "there";
    /// <summary>One that never arrived whole says nothing about a file here: that is uploaded either way</summary>
    public bool Counts => Is is "there" or "deleted" or "unknown";
}

/// <summary>
/// What the channel has, to compare a folder with: every video of it, and the files that were imported into it (which also know the
/// deleted ones).
/// </summary>
internal sealed class ChannelIndex
{
    private readonly Dictionary<string, ChannelEntry> _bySha = new();
    private readonly Dictionary<string, ChannelEntry> _byVideo = new();
    private readonly ILookup<long, ChannelEntry> _bySize;
    private readonly List<ChannelEntry> _noSize;

    public ChannelIndex(IReadOnlyCollection<ChannelFile> files, IReadOnlyCollection<ChannelVideo> videos)
    {
        var entries = new List<ChannelEntry>();
        var imported = files.Where(f => f.VideoId is not null).GroupBy(f => f.VideoId!).ToDictionary(g => g.Key, g => g.OrderBy(f => f.Video == "there" ? 0 : 1).First());
        var joined = new HashSet<ChannelFile>();
        foreach (var video in videos)
        {
            var file = imported.GetValueOrDefault(video.VideoId);
            // The video got another file since: the import is about the earlier one
            if (file is not null && video.FileSize is { } size && size != file.FileSize) file = null;
            if (file is not null) joined.Add(file);
            entries.Add(new ChannelEntry
            {
                VideoId = video.VideoId, ItemId = file?.ItemId, Is = file is { Video: not "unknown" } ? file.Video : video.Video,
                Size = file?.FileSize ?? video.FileSize ?? 0, Name = NameOf(file?.FileName ?? video.FileName), Sha256 = file?.Sha256 ?? video.Sha256,
                Edges = video.EdgeHash ?? file?.EdgeHash, Seconds = video.DurationSeconds, Title = video.Title, HasOriginal = video.HasOriginal,
            });
        }
        foreach (var file in files.Where(f => !joined.Contains(f)))
            entries.Add(new ChannelEntry { VideoId = file.VideoId, ItemId = file.ItemId, Is = file.Video, Size = file.FileSize, Name = NameOf(file.FileName), Sha256 = file.Sha256, Edges = file.EdgeHash });
        Total = videos.Count(v => v.Video is "there" or "unknown");
        IsIncomplete = entries.Any(e => e is { Is: "unknown", Size: 0 });
        foreach (var entry in entries.OrderBy(e => e.IsThere ? 0 : 1))
        {
            if (entry.Sha256 is { } sha) _bySha.TryAdd(sha, entry);
            if (entry.VideoId is { } id) _byVideo.TryAdd(id, entry);
        }
        _bySize = entries.Where(e => e.Size > 0 && e.Counts).ToLookup(e => e.Size);
        _noSize = entries.Where(e => e.Size == 0 && e.IsThere).ToList();
    }

    /// <summary>How many videos the channel has</summary>
    public int Total { get; }

    /// <summary>The site could not read one of its videos: neither its size nor its name is known, so any file could be it</summary>
    public bool IsIncomplete { get; }

    public ChannelEntry? BySha(string? sha) => sha is null ? null : _bySha.GetValueOrDefault(sha);
    public ChannelEntry? ByVideo(string? id) => id is null ? null : _byVideo.GetValueOrDefault(id);
    public IEnumerable<ChannelEntry> OfSize(long size) => _bySize[size];

    /// <summary>Videos whose size nobody knows and that are called like this file.</summary>
    public List<ChannelEntry> Titled(string name)
    {
        var bare = Bare(name);
        return bare.Length == 0 ? [] : _noSize.Where(e => e.Name == NameOf(name) || Bare(e.Name) == bare || Same(e.Title) == bare).ToList();
    }

    /// <summary>A file's name as it is compared: other systems write the same letters in other ways.</summary>
    public static string? NameOf(string? name) => name?[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim().Normalize(NormalizationForm.FormC);

    private static string Bare(string? name) => Same(Path.GetFileNameWithoutExtension(name));
    private static string Same(string? text) => (text ?? "").Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
}
