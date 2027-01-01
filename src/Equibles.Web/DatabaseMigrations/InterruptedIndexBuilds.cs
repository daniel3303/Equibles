using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Equibles.Web.DatabaseMigrations;

/// <summary>
/// Removes the invalid indexes an interrupted migration left behind. A scaffolded concurrent build
/// is a plain CREATE INDEX CONCURRENTLY outside any transaction: cut short, it leaves its index in
/// place, invalid, and every retry then fails because the name is taken.
/// </summary>
/// <remarks>
/// Only an invalid index that nobody is building is ever dropped. The migration lock does not prove
/// that by itself: a release from before the lock may be migrating, and its build ends in a valid
/// index and a recorded migration that will not build it again.
/// </remarks>
internal static class InterruptedIndexBuilds
{
    private const string HistoryTable = "\"__EFMigrationsHistory\"";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private sealed record Build(string Migration, string Index, string Table)
    {
        // Within PostgreSQL's 63 bytes, and the name the migrations that clean up for themselves use.
        public string Aside => Index[..Math.Min(Index.Length, 59)] + "_inv";
    }

    public static async Task Remove(
        DbContext context,
        IEnumerable<string> pendingMigrations,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        var connection = context.Database.GetDbConnection();
        // Entity Framework creates it before the first migration, so nothing was interrupted yet.
        if (!await Exists(connection, "SELECT to_regclass(@name) IS NOT NULL", HistoryTable))
            return;

        foreach (var build in PendingBuilds(context, pendingMigrations))
        {
            await DropAside(connection, build, logger);
            var waiting = false;
            while (!await TrySetLeftoverAside(connection, build))
            {
                if (!waiting)
                    logger.LogWarning(
                        "Waiting for another session to finish its maintenance of table {Table} before removing the unfinished index {Index}.",
                        build.Table,
                        build.Index
                    );
                waiting = true;
                await Task.Delay(PollInterval);
            }
            await DropAside(connection, build, logger);
        }
    }

    // Renames the leftover in one transaction with the checks that it is one. A build of any index
    // on the table holds a lock that conflicts with the one taken here, so once it is held no build
    // is running, not even one the progress view hides from this role, and none can begin. The
    // rename then frees the name without locking out readers, and what is dropped later under the
    // other name can only be this index. False when the table is busy.
    private static async Task<bool> TrySetLeftoverAside(DbConnection connection, Build build)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        if (!await IsLeftover(connection, build))
            return true;
        try
        {
            await Execute(
                connection,
                $"SET LOCAL lock_timeout = '3s'; LOCK TABLE {Quote(build.Table)} IN SHARE UPDATE EXCLUSIVE MODE;"
            );
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
        // What was true before the wait may not be any more.
        if (!await IsLeftover(connection, build))
            return true;
        await Execute(
            connection,
            $"ALTER INDEX {Quote(build.Index)} RENAME TO {Quote(build.Aside)};"
        );
        await transaction.CommitAsync();
        return true;
    }

    // Stops the run on an index that is not a leftover, because the migration can then neither
    // build it nor be skipped.
    private static async Task<bool> IsLeftover(DbConnection connection, Build build)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.indisvalid,
                   EXISTS (
                       SELECT 1 FROM pg_stat_progress_create_index AS p
                       WHERE p.datname = current_database() AND p.index_relid = i.indexrelid
                   ),
                   EXISTS (SELECT 1 FROM {HistoryTable} WHERE "MigrationId" = @migration)
            FROM pg_index AS i
            WHERE i.indexrelid = to_regclass(@index) AND i.indrelid = to_regclass(@table)
            """;
        AddParameter(command, "migration", build.Migration);
        AddParameter(command, "index", Quote(build.Index));
        AddParameter(command, "table", Quote(build.Table));
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow);
        if (!await reader.ReadAsync())
            return false;
        var (valid, building, recorded) = (
            reader.GetBoolean(0),
            reader.GetBoolean(1),
            reader.GetBoolean(2)
        );

        if (recorded)
            throw new InvalidOperationException(
                $"Migration {build.Migration} was applied by another process while this one was preparing "
                    + "it, so a release that does not wait for its turn is migrating this database. Let it "
                    + "finish, then run this again."
            );
        if (building)
            throw new InvalidOperationException(
                $"Another session is building index {build.Index}, which pending migration "
                    + $"{build.Migration} creates. An older release is probably still migrating this "
                    + "database. Let the build finish, then run this again."
            );
        if (valid)
            throw new InvalidOperationException(
                $"Index {build.Index} is complete, but migration {build.Migration}, which creates it, is not "
                    + "recorded as applied, so applying it would fail on the taken name. A valid index is "
                    + "never dropped here. If an older release is still migrating this database, let it "
                    + "finish. If not, the index was built by hand or by a migrator that stopped right after "
                    + $"it: run DROP INDEX CONCURRENTLY {Quote(build.Index)}; yourself. Then run this again."
            );
        return true;
    }

    // Also finds the index of a run that stopped between the rename and the drop.
    private static async Task DropAside(
        DbConnection connection,
        Build build,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        const string invalid = """
            SELECT EXISTS (
                SELECT 1 FROM pg_index WHERE indexrelid = to_regclass(@name) AND NOT indisvalid
            )
            """;
        if (!await Exists(connection, invalid, Quote(build.Aside)))
            return;
        logger.LogWarning(
            "Dropping index {Index}, left unfinished by an interrupted run of migration {Migration}, which will build it again.",
            build.Index,
            build.Migration
        );
        await Execute(connection, $"DROP INDEX CONCURRENTLY IF EXISTS {Quote(build.Aside)}");
    }

    // An index that exists already makes its pending migration fail, unless a pending step before
    // the build names it: that step replaces an older index of the same name, which is no leftover.
    private static List<Build> PendingBuilds(
        DbContext context,
        IEnumerable<string> pendingMigrations
    )
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.GetService<IDatabaseProvider>().Name;
        var steps = pendingMigrations
            .SelectMany(id =>
                assembly
                    .CreateMigration(assembly.Migrations[id], provider)
                    .UpOperations.Select(operation => (Migration: id, Operation: operation))
            )
            .ToList();
        return steps
            .Select(
                (step, position) =>
                    (step.Migration, Index: step.Operation as CreateIndexOperation, position)
            )
            .Where(candidate =>
                candidate.Index?["Npgsql:CreatedConcurrently"] is true
                && !steps
                    .Take(candidate.position)
                    .Any(earlier => Names(earlier.Operation, candidate.Index.Name))
            )
            .Select(candidate => new Build(
                candidate.Migration,
                candidate.Index.Name,
                candidate.Index.Table
            ))
            .ToList();
    }

    private static bool Names(MigrationOperation operation, string index) =>
        operation switch
        {
            CreateIndexOperation create => create.Name == index,
            DropIndexOperation drop => drop.Name == index,
            RenameIndexOperation rename => rename.Name == index || rename.NewName == index,
            SqlOperation sql => sql.Sql.Contains(Quote(index), StringComparison.Ordinal),
            _ => false,
        };

    private static async Task<bool> Exists(DbConnection connection, string sql, string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameter(command, "name", name);
        return (bool)await command.ExecuteScalarAsync();
    }

    // Without a time limit: a concurrent drop waits for every transaction using the table.
    private static async Task Execute(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync();
    }

    private static void AddParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';
}
