using System.Data;
using Microsoft.Data.Sqlite;
using ExpenseTracker.Infrastructure.Configuration;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Persistence;

/// <summary>
/// Factory for retrieving connections to the db for executing queries.
/// All connections use SQLCipher encryption with a DPAPI-managed key.
/// </summary>
public sealed class SqliteConnectionFactory : ISqliteConnectionFactory
{
    private readonly IKeyManager _keyManager;

    public SqliteConnectionFactory(IKeyManager keyManager)
    {
        _keyManager = keyManager;
    }

    // <inheritdoc>
    public IDbConnection CreateOpenConnection()
    {
        var dir = AppPaths.GetAppDataDirectory();
        System.IO.Directory.CreateDirectory(dir);

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.GetDatabasePath(),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Password = _keyManager.GetDatabaseKey()
        }.ToString();

        var conn = new SqliteConnection(cs);
        conn.Open();

        // Use WAL mode for better concurrent read performance.
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL;";
        cmd.ExecuteNonQuery();

        return conn;
    }
}