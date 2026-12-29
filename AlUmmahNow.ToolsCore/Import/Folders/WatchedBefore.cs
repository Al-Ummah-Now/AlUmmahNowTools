using Microsoft.Data.Sqlite;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>A folder set up in the app's earlier folder watching. It knew the channel only by a name somebody typed.</summary>
public sealed record WatchedBefore(string Folder, string ChannelName, bool Subfolders)
{
    /// <summary>
    /// The folders in the earlier database, which is only read. What it says about its files is not: its "Uploaded" was never an
    /// upload, so a pair made from one of these is compared with the channel like any other.
    /// </summary>
    public static IReadOnlyList<WatchedBefore> Read(string database)
    {
        if (!File.Exists(database)) return [];
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT WatchPath, ChannelName, IncludeSubdirectories FROM ChannelWatches ORDER BY CreatedAt";
            using var reader = command.ExecuteReader();
            var found = new List<WatchedBefore>();
            while (reader.Read())
            {
                var folder = reader.GetString(0);
                if (folder.Length > 0 && !found.Any(f => f.Folder == folder)) found.Add(new WatchedBefore(folder, reader.GetString(1), reader.GetBoolean(2)));
            }
            return found;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidCastException or InvalidOperationException)
        {
            return [];
        }
    }
}

public sealed partial class FolderPairs
{
    /// <summary>The earlier folders that are neither a pair now nor dismissed.</summary>
    public IReadOnlyList<WatchedBefore> Offered(string database)
    {
        var watched = WatchedBefore.Read(database);
        if (watched.Count == 0) return watched;
        List<string> dismissed;
        lock (_gate) dismissed = _store.Dismissed();
        return watched.Where(w => !dismissed.Contains(w.Folder) && Overlapping(w.Folder) is null).ToList();
    }

    public void Dismiss(WatchedBefore watched)
    {
        lock (_gate) _store.Dismiss(watched.Folder);
    }
}
