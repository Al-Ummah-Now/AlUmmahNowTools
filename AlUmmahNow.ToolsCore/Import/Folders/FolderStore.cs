using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>The pairs and what is known about their files, next to the queue's own file.</summary>
internal sealed class FolderStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    private readonly SqliteConnection _connection;

    public FolderStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _connection.Open();
            Run("""
                PRAGMA journal_mode = WAL;
                CREATE TABLE IF NOT EXISTS pairs (id TEXT PRIMARY KEY, json BLOB NOT NULL);
                CREATE TABLE IF NOT EXISTS files (pair TEXT NOT NULL, path TEXT NOT NULL, json BLOB NOT NULL, PRIMARY KEY (pair, path)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS dismissed (folder TEXT PRIMARY KEY);
                """);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    private void Run(string sql, params (string Name, object Value)[] values)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object Value)[] values)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(row(reader));
        return rows;
    }

    public List<FolderPair> Pairs() =>
        Read("SELECT json FROM pairs", r => JsonSerializer.Deserialize<FolderPair>(r.GetFieldValue<byte[]>(0), Pair)!).OrderBy(p => p.CreatedAt).ToList();

    // A pair has choices that are on by default: "off" is written down
    private static readonly JsonSerializerOptions Pair = new(JsonSerializerDefaults.Web);

    public List<FolderFile> Files(string pair) =>
        Read("SELECT json FROM files WHERE pair = $pair", r => JsonSerializer.Deserialize<FolderFile>(r.GetFieldValue<byte[]>(0), Json)!, ("$pair", pair));

    public void SavePair(FolderPair pair) =>
        Run("INSERT INTO pairs VALUES ($id, $json) ON CONFLICT(id) DO UPDATE SET json = excluded.json", ("$id", pair.Id), ("$json", JsonSerializer.SerializeToUtf8Bytes(pair, Pair)));

    public void RemovePair(string id)
    {
        using var transaction = _connection.BeginTransaction();
        Run("DELETE FROM files WHERE pair = $id", ("$id", id));
        Run("DELETE FROM pairs WHERE id = $id", ("$id", id));
        transaction.Commit();
    }

    public void SaveFiles(string pair, IReadOnlyCollection<FolderFile> changed, IReadOnlyCollection<string> removed)
    {
        if (changed.Count == 0 && removed.Count == 0) return;
        using var transaction = _connection.BeginTransaction();
        using (var delete = _connection.CreateCommand())
        {
            delete.CommandText = "DELETE FROM files WHERE pair = $pair AND path = $path";
            delete.Parameters.AddWithValue("$pair", pair);
            var path = delete.Parameters.Add("$path", SqliteType.Text);
            foreach (var gone in removed)
            {
                path.Value = gone;
                delete.ExecuteNonQuery();
            }
        }
        using (var write = _connection.CreateCommand())
        {
            write.CommandText = "INSERT INTO files VALUES ($pair, $path, $json) ON CONFLICT(pair, path) DO UPDATE SET json = excluded.json";
            write.Parameters.AddWithValue("$pair", pair);
            var path = write.Parameters.Add("$path", SqliteType.Text);
            var json = write.Parameters.Add("$json", SqliteType.Blob);
            foreach (var file in changed)
            {
                path.Value = file.Path;
                json.Value = JsonSerializer.SerializeToUtf8Bytes(file, Json);
                write.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    public List<string> Dismissed() => Read("SELECT folder FROM dismissed", r => r.GetString(0));

    public void Dismiss(string folder) => Run("INSERT OR IGNORE INTO dismissed VALUES ($folder)", ("$folder", folder));

    public void Dispose() => _connection.Dispose();
}
