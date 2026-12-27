using Npgsql;

namespace Equibles.Web.DatabaseMigrations;

/// <summary>
/// Makes one process at a time the migrator of a database, through a PostgreSQL advisory lock held
/// on a connection of its own for the whole run. Entity Framework's lock on its history table ends
/// with each transaction, so it leaves the statements that run outside one uncovered.
/// </summary>
internal sealed class MigrationLock : IAsyncDisposable
{
    // Any fixed number works, as long as every release uses the same one.
    private const long Key = 4_533_202_612_270_001;

    // Names the sessions that run migration statements. The lock's holder ends any it finds, so the
    // lock's own sessions, a waiting migrator's included, need another name.
    private const string MigratingSession = "equibles-migrator";
    private const string LockSession = "equibles-migrator-lock";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly NpgsqlConnection _connection;

    private MigrationLock(NpgsqlConnection connection) => _connection = connection;

    /// <summary>
    /// The connection string migrations must run with. Unpooled, so that closing the connection
    /// ends the server session instead of leaving it idle for the next migrator to find.
    /// </summary>
    public static string ForMigrating(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = MigratingSession,
            Pooling = false,
        }.ConnectionString;

    public static async Task<MigrationLock> Acquire(
        string connectionString,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString)
            {
                ApplicationName = LockSession,
                Pooling = false,
                // The session is idle while migrations run, for hours if they take hours.
                KeepAlive = 60,
            }.ConnectionString
        );
        try
        {
            await connection.OpenAsync();
            var waiting = false;
            // Asked again and again, never waited for inside pg_advisory_lock: that wait holds a
            // snapshot, and CREATE INDEX CONCURRENTLY in the migrator ahead waits for every
            // older snapshot to end, so the two would deadlock.
            while (!await TryLock(connection))
            {
                if (!waiting)
                    logger.LogWarning(
                        "Another migrator is working on this database; waiting for it to finish."
                    );
                waiting = true;
                await Task.Delay(PollInterval);
            }
            return new MigrationLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Ends the sessions of migrators that lost their client. PostgreSQL finishes a running
    /// statement after its client is gone, so without this a retry would run it a second time next
    /// to the first. Every session found is such a leftover, since a live migrator holds the lock.
    /// </summary>
    public async Task EndAbandonedSessions(Microsoft.Extensions.Logging.ILogger logger)
    {
        while (true)
        {
            var sessions = new List<int>();
            await using (var command = _connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT pid, pg_terminate_backend(pid, 5000)
                    FROM pg_stat_activity
                    WHERE datname = current_database() AND application_name = @name
                    """;
                command.CommandTimeout = 0;
                command.Parameters.AddWithValue("name", MigratingSession);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    sessions.Add(reader.GetInt32(0));
                }
            }
            if (sessions.Count == 0)
                return;
            logger.LogWarning(
                "Ended database session(s) {Sessions} that an interrupted migrator left running.",
                string.Join(", ", sessions)
            );
        }
    }

    // Closing the session releases the lock.
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private static async Task<bool> TryLock(NpgsqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_lock(@key)";
        command.Parameters.AddWithValue("key", Key);
        return (bool)await command.ExecuteScalarAsync();
    }
}
