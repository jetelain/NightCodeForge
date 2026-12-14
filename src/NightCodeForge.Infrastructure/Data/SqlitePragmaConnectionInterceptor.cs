using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace NightCodeForge.Infrastructure.Data;

/// <summary>
/// Stateless singleton EF Core connection interceptor that configures per-connection SQLite PRAGMAs
/// (<c>synchronous = NORMAL</c>, <c>busy_timeout</c>, and <c>foreign_keys = ON</c>) whenever a connection opens.
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    public static SqlitePragmaConnectionInterceptor Instance { get; } = new();

    private static readonly string PragmaSql =
        $"PRAGMA synchronous = NORMAL;\nPRAGMA busy_timeout = {AppDbContext.SqliteBusyTimeoutSeconds * 1000};\nPRAGMA foreign_keys = ON;";

    private SqlitePragmaConnectionInterceptor()
    {
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is SqliteConnection sqliteConnection)
        {
            using var command = sqliteConnection.CreateCommand();
            command.CommandText = PragmaSql;
            command.ExecuteNonQuery();
        }

        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection is SqliteConnection sqliteConnection)
        {
            await using var command = sqliteConnection.CreateCommand();
            command.CommandText = PragmaSql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }
}
