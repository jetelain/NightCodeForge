using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Handoff;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Classifies the target SQLite database deterministically into <see cref="TargetDatabaseState.NoDatabase"/>,
/// <see cref="TargetDatabaseState.FreshEmptyDatabase"/>, or <see cref="TargetDatabaseState.NonEmptyDatabase"/>.
/// </summary>
public sealed class TargetDatabaseClassifier : ITargetDatabaseClassifier
{
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<TargetDatabaseClassifier> _logger;

    public TargetDatabaseClassifier(
        IInstanceOwnershipStore ownershipStore,
        ILogger<TargetDatabaseClassifier> logger)
    {
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TargetDatabaseClassification> ClassifyAsync(
        string sqliteConnectionString,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sqliteConnectionString))
        {
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(sqliteConnectionString));
        }

        var builder = new SqliteConnectionStringBuilder(sqliteConnectionString)
        {
            Pooling = false
        };

        var dataSource = builder.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            throw new InvalidOperationException("SQLite connection string does not specify a DataSource.");
        }

        var fullPath = Path.GetFullPath(dataSource);
        var ownershipState = _ownershipStore.GetCurrent().State;

        if (!File.Exists(fullPath))
        {
            return new TargetDatabaseClassification(
                State: TargetDatabaseState.NoDatabase,
                DatabasePath: fullPath,
                WorkspaceCount: 0,
                TaskCount: 0,
                OwnershipState: ownershipState,
                RequiresOverwriteConfirmation: false);
        }

        int workspaceCount = 0;
        int taskCount = 0;

        try
        {
            var readOnlyBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };

            await using var connection = new SqliteConnection(readOnlyBuilder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (await TableExistsAsync(connection, "Workspaces", cancellationToken).ConfigureAwait(false))
            {
                workspaceCount = await CountRowsAsync(connection, "Workspaces", cancellationToken).ConfigureAwait(false);
            }

            if (await TableExistsAsync(connection, "Tasks", cancellationToken).ConfigureAwait(false))
            {
                taskCount = await CountRowsAsync(connection, "Tasks", cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }

        if (workspaceCount == 0 && taskCount == 0)
        {
            return new TargetDatabaseClassification(
                State: TargetDatabaseState.FreshEmptyDatabase,
                DatabasePath: fullPath,
                WorkspaceCount: 0,
                TaskCount: 0,
                OwnershipState: ownershipState,
                RequiresOverwriteConfirmation: false);
        }

        var requiresConfirmation = ownershipState != InstanceOwnershipState.Standby;
        _logger.LogDebug(
            "Classified target DB '{DbPath}' as NonEmptyDatabase (Workspaces={Ws}, Tasks={Tasks}, Ownership={Ownership}, RequiresConfirm={Confirm}).",
            fullPath, workspaceCount, taskCount, ownershipState, requiresConfirmation);

        return new TargetDatabaseClassification(
            State: TargetDatabaseState.NonEmptyDatabase,
            DatabasePath: fullPath,
            WorkspaceCount: workspaceCount,
            TaskCount: taskCount,
            OwnershipState: ownershipState,
            RequiresOverwriteConfirmation: requiresConfirmation);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;";
        var param = cmd.CreateParameter();
        param.ParameterName = "@name";
        param.Value = tableName;
        cmd.Parameters.Add(param);

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
    }

    private static async Task<int> CountRowsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{tableName}\";";
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result == null || result is DBNull ? 0 : Convert.ToInt32(result);
    }
}
