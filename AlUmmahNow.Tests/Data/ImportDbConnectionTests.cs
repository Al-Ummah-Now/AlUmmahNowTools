using AlUmmahNow.Data.Database;
using AlUmmahNow.Data.Models.FileScanning;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AlUmmahNow.Tests.Data;

/// <summary>The scanner's local database file (<see cref="ImportDbConnection"/>), which replaced a SQL Server a desktop does not have.</summary>
public sealed class ImportDbConnectionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }

    private ImportDbContext NewContext(string? sqlServer = null)
    {
        var options = new DbContextOptionsBuilder<ImportDbContext>();
        ImportDbConnection.Configure(options, sqlServer, _directory.FullName);
        return new ImportDbContext(options.Options);
    }

    [Fact]
    public void Without_a_configured_server_it_is_a_file_in_the_data_folder()
    {
        using var db = NewContext();
        db.Database.IsSqlite().Should().BeTrue();
        new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource
            .Should().Be(Path.Combine(_directory.FullName, ImportDbConnection.FileName));
    }

    /// <summary>The pool can lend one open connection to two callers at once (dotnet/efcore#39008).</summary>
    [Fact]
    public void Each_context_has_a_connection_of_its_own()
    {
        using var db = NewContext();
        new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).Pooling.Should().BeFalse();
    }

    [Fact]
    public void A_configured_server_is_still_used()
    {
        using var db = NewContext("Server=example;Database=AlUmmahNowFileScan;Trusted_Connection=true");
        db.Database.IsSqlServer().Should().BeTrue();
    }

    /// <summary>
    /// Tools and its scanner both set the database up when they start. On a new file they can do it at the same
    /// moment: neither may fail because the other created the tables first, or the scanner exits with code 4.
    /// </summary>
    [Fact]
    public async Task Two_processes_setting_up_a_new_file_at_once_both_succeed()
    {
        for (var round = 0; round < 10; round++)
        {
            foreach (var file in _directory.GetFiles()) file.Delete();
            SqliteConnection.ClearAllPools();

            using var start = new Barrier(4);
            var setups = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await using var db = NewContext();
                start.SignalAndWait();
                await ImportDbSchema.EnsureUpToDateAsync(db);
            })).ToArray();
            await Task.WhenAll(setups);

            await using var check = NewContext();
            check.ScanSessions.Add(new ScanSession { RootPath = "root", Name = "after" });
            await check.SaveChangesAsync();
            (await check.Database.SqlQueryRaw<string>("PRAGMA journal_mode").ToListAsync()).Single().Should().Be("wal");
        }
    }
}
