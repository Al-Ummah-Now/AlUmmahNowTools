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
    private readonly ConcurrentDictionary<string, string> _asked = new(StringComparer.Ordinal);

    /// <summary>The server was asked, for what an older app saved with the channel's id alone.</summary>
    public void Learn(string id, string name) => _asked[id] = name;

    /// <summary>In the app's language.</summary>
    public Dictionary<string, string> Read(IEnumerable<QueueItem> files, IEnumerable<FolderPair> folders, IEnumerable<PausedUploads> pauses)
    {
        var names = new Dictionary<string, string>(_asked, StringComparer.Ordinal);
        foreach (var pause in pauses) Take(pause.ChannelId, pause.Channel);
        foreach (var folder in folders) Take(folder.ChannelId, folder.Channel);
        var newest = new Dictionary<string, QueueItem>(StringComparer.Ordinal);
        foreach (var file in files)
            if (file.Channel is { } channel && channel.Id == file.ChannelId && (!newest.TryGetValue(file.ChannelId, out var other) || file.CreatedAt >= other.CreatedAt)) newest[file.ChannelId] = file;
        foreach (var file in newest.Values) Take(file.ChannelId, file.Channel);
        return names;

        void Take(string? id, ImportChannel? channel)
        {
            if (id is not null && channel?.Id == id && channel.LocalizedName is { Length: > 0 } name) names[id] = name;
        }
    }
}
