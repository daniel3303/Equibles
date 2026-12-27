using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Web.DatabaseMigrations;

/// <summary>
/// Removes the indexes an interrupted migration left behind. A scaffolded concurrent build is a
/// plain CREATE INDEX CONCURRENTLY outside any transaction: cut short, it leaves its index in place,
/// invalid or not yet recorded, and every retry then fails because the name is taken.
/// </summary>
internal static class InterruptedIndexBuilds
{
    public static async Task Remove(
        DbContext context,
        IEnumerable<string> pendingMigrations,
        Microsoft.Extensions.Logging.ILogger logger
    )
    {
        foreach (var index in LeftoverCandidates(context, pendingMigrations))
        {
            await using var find = context.Database.GetDbConnection().CreateCommand();
            find.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM pg_index
                    WHERE indexrelid = to_regclass(@index) AND indrelid = to_regclass(@table)
                )
                """;
            AddParameter(find, "index", Quote(index.Name));
            AddParameter(find, "table", Quote(index.Table));
            if ((bool)await find.ExecuteScalarAsync())
            {
                logger.LogWarning(
                    "Dropping index {Index}, left by an interrupted migration that will now build it again.",
                    index.Name
                );
#pragma warning disable EF1002 // An index name cannot be a parameter; this one comes from a migration.
                await context.Database.ExecuteSqlRawAsync(
                    $"DROP INDEX CONCURRENTLY IF EXISTS {Quote(index.Name)}"
                );
#pragma warning restore EF1002
            }
        }
    }

    // An index that exists already makes its pending migration fail, unless a pending step before
    // the build names it: that step replaces an older index of the same name, which is no leftover.
    private static List<CreateIndexOperation> LeftoverCandidates(
        DbContext context,
        IEnumerable<string> pendingMigrations
    )
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.GetService<IDatabaseProvider>().Name;
        var operations = pendingMigrations
            .SelectMany(id =>
                assembly.CreateMigration(assembly.Migrations[id], provider).UpOperations
            )
            .ToList();
        return operations
            .Select((operation, position) => (Index: operation as CreateIndexOperation, position))
            .Where(candidate =>
                candidate.Index?["Npgsql:CreatedConcurrently"] is true
                && !operations
                    .Take(candidate.position)
                    .Any(earlier => Names(earlier, candidate.Index.Name))
            )
            .Select(candidate => candidate.Index)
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

    private static void AddParameter(
        System.Data.Common.DbCommand command,
        string name,
        string value
    )
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';
}
