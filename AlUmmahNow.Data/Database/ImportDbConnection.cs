using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AlUmmahNow.Data.Database
{
    /// <summary>
    /// Where the folder scanner and Tools keep their shared import database.
    /// </summary>
    /// <remarks>
    /// A desktop has no SQL Server, so by default the database is a SQLite file in the Tools data folder, which
    /// works on Windows, macOS and Linux with nothing to install. It used to default to a SQL Server on
    /// localhost: on a computer without one the scanner's setup threw, it exited with code 4 on every start,
    /// and recovery could never succeed. A SQL Server is still used when a connection string is set on purpose
    /// (<c>ConnectionStrings:DefaultConnection</c>, or the <c>ConnectionStrings__DefaultConnection</c> variable).
    /// </remarks>
    public static class ImportDbConnection
    {
        /// <summary>Setting (or environment variable) naming the folder that holds the database file.</summary>
        public const string DataDirectoryKey = "TOOLS_SCANNER_DATA_DIR";

        public const string FileName = "filescan.db";

        /// <summary>The Tools data folder, the one that holds preferences.json.</summary>
        public static string DefaultDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlUmmahNow", "Tools");

        /// <param name="sqlServer">A configured SQL Server connection string; blank means the local file</param>
        /// <param name="dataDirectory">Folder for the local file; blank means <see cref="DefaultDirectory"/></param>
        public static void Configure(DbContextOptionsBuilder options, string? sqlServer, string? dataDirectory)
        {
            if (!string.IsNullOrWhiteSpace(sqlServer))
            {
                options.UseSqlServer(sqlServer);
                return;
            }

            options.UseSqlite(SqliteConnectionString(dataDirectory));
        }

        public static string SqliteConnectionString(string? dataDirectory)
        {
            var directory = string.IsNullOrWhiteSpace(dataDirectory) ? DefaultDirectory : dataDirectory;
            Directory.CreateDirectory(directory);
            return new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, FileName),
                // Tools and the scanner write from two processes: a writer waits for the other instead of failing.
                DefaultTimeout = 60,
                // Every context opens the file itself. Until Microsoft.Data.Sqlite 10.0.13 the pool can lend one open
                // connection to two callers that open at the same moment (dotnet/efcore#39008): the second then fails with
                // "cannot start a transaction within a transaction", or writes inside the first one's transaction.
                Pooling = false,
            }.ToString();
        }
    }
}
