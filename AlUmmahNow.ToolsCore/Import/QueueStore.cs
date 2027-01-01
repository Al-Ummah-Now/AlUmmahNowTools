using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>Changed entries, their archived logs, and the queue header commit together.</summary>
internal sealed class QueueStore(string path) : IDisposable
{
    internal sealed record Header(QueueSettings Settings, bool AllPaused, string? Account, int VideoProbeVersion, bool NewPaused = false, IReadOnlyList<PausedUploads>? Holds = null, IReadOnlyList<LaterFiles>? Later = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private SqliteConnection? _connection;

    private SqliteConnection Open()
    {
        if (_connection is { } opened) return opened;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // A reader can open the queue while checkpoints commit. WAL is bounded by SQLite's autocheckpoint.
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS header (id INTEGER PRIMARY KEY CHECK (id = 1), json BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS items (ordinal INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, json BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS archive (ordinal INTEGER PRIMARY KEY, item TEXT NOT NULL REFERENCES items(id) ON DELETE CASCADE, json BLOB NOT NULL);
                CREATE INDEX IF NOT EXISTS archive_item ON archive(item, ordinal);
                """;
            command.ExecuteNonQuery();
            return _connection = connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public Header? ReadHeader()
    {
        if (!File.Exists(path)) return null;
        using var command = Open().CreateCommand();
        command.CommandText = "SELECT json FROM header WHERE id = 1";
        return command.ExecuteScalar() is byte[] data ? JsonSerializer.Deserialize<Header>(data, Json) : null;
    }

    public IEnumerable<QueueItem> ReadItems()
    {
        using var command = Open().CreateCommand();
        command.CommandText = "SELECT json FROM items ORDER BY ordinal";
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return JsonSerializer.Deserialize<QueueItem>(reader.GetFieldValue<byte[]>(0), Json)!;
    }

    public List<LogLine> ReadArchive(string id)
    {
        var lines = new List<LogLine>();
        using var command = Open().CreateCommand();
        command.CommandText = "SELECT json FROM archive WHERE item = $id ORDER BY ordinal";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        while (reader.Read()) lines.Add(JsonSerializer.Deserialize<LogLine>(reader.GetFieldValue<byte[]>(0), Json)!);
        return lines;
    }

    public void Save(Header? header, IEnumerable<QueueItem> entries, IReadOnlyCollection<string> removed,
        IReadOnlyDictionary<string, List<LogLine>> archive)
    {
        var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        if (header is not null)
        {
            command.CommandText = "INSERT INTO header VALUES (1, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json";
            command.Parameters.AddWithValue("$json", JsonSerializer.SerializeToUtf8Bytes(header, Json));
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
        if (removed.Count > 0)
        {
            command.CommandText = "DELETE FROM items WHERE id = $id";
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var entry in removed)
            {
                id.Value = entry;
                command.ExecuteNonQuery();
            }
            command.Parameters.Clear();
        }

        command.CommandText = "INSERT INTO items (id, json) VALUES ($id, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json";
        var itemId = command.Parameters.Add("$id", SqliteType.Text);
        var json = command.Parameters.Add("$json", SqliteType.Blob);
        foreach (var entry in entries)
        {
            itemId.Value = entry.Id;
            json.Value = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
            command.ExecuteNonQuery();
        }
        command.CommandText = "INSERT INTO archive (item, json) VALUES ($id, $json)";
        foreach (var (id, lines) in archive)
        {
            itemId.Value = id;
            foreach (var line in lines)
            {
                json.Value = JsonSerializer.SerializeToUtf8Bytes(line, Json);
                command.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}
