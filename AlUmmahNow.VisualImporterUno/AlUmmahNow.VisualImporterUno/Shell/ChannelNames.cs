using System.Collections.Concurrent;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// One name for each channel, whoever shows it: the newest the app was told. A file, a folder and a pause each keep the channel as
/// it was when they were made, and it may have been renamed since.
/// </summary>
internal sealed class ChannelNames
{
    private readonly ConcurrentDictionary<string, (string Name, string? Handle)> _asked = new(StringComparer.Ordinal);

    /// <summary>The server was asked, for what an older app saved with the channel's id alone.</summary>
    public void Learn(string id, string name, string? handle = null) => _asked[id] = (name, handle);

    /// <summary>In the app's language. Channels that share a name each have their handle after it, or their id.</summary>
    public Dictionary<string, string> Read(IEnumerable<QueueItem> files, IEnumerable<FolderPair> folders, IEnumerable<PausedUploads> pauses)
    {
        var names = new Dictionary<string, (string Name, string? Handle)>(_asked, StringComparer.Ordinal);
        foreach (var pause in pauses) Take(pause.ChannelId, pause.Channel);
        foreach (var folder in folders) Take(folder.ChannelId, folder.Channel);
        var newest = new Dictionary<string, QueueItem>(StringComparer.Ordinal);
        foreach (var file in files)
            if (file.Channel is { } channel && channel.Id == file.ChannelId && (!newest.TryGetValue(file.ChannelId, out var other) || file.CreatedAt >= other.CreatedAt)) newest[file.ChannelId] = file;
        foreach (var file in newest.Values) Take(file.ChannelId, file.Channel);
        var shared = names.Values.GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(same => same.Count() > 1).Select(same => same.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.ToDictionary(c => c.Key, c => shared.Contains(c.Value.Name.Trim()) ? c.Value.Name + " " + Mark(c.Key, c.Value.Handle) : c.Value.Name, StringComparer.Ordinal);

        void Take(string? id, ImportChannel? channel)
        {
            if (id is not null && channel?.Id == id && channel.LocalizedName is { Length: > 0 } name) names[id] = (name, channel.Handle ?? names.GetValueOrDefault(id).Handle);
        }
    }

    /// <summary>In an Arabic line the sign stays in front of the handle: the marks around it make it one piece from left to right.</summary>
    private static string Mark(string id, string? handle)
    {
        var mark = handle is { Length: > 0 } ? "@" + handle : "#" + id;
        return Loc.IsArabic ? "\u200E" + mark + "\u200E" : mark;
    }
}
