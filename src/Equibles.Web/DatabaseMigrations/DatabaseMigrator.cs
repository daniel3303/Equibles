using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Equibles.Web.DatabaseMigrations;

/// <summary>
/// Brings the financial database up to this build's schema, one process at a time, or tells how far
/// behind it is.
/// </summary>
internal sealed class DatabaseMigrator(
    IServiceProvider services,
    Microsoft.Extensions.Logging.ILogger logger
)
{
    // ParadeDB's init script briefly accepts connections on the Unix socket while the TCP listener
    // is still down, which can release a host a few seconds before Postgres is reachable. Retry
    // transient connection failures; non-connection errors fail fast.
    private const int MaxAttempts = 30;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    public Task Migrate(int commandTimeoutSeconds) =>
        Program.RetryOnTransientConnectionFailure(
            () => MigrateOnce(commandTimeoutSeconds),
            logger,
            MaxAttempts,
            RetryDelay
        );

    public async Task<IReadOnlyList<string>> FindPending()
    {
        IReadOnlyList<string> pending = [];
        await Program.RetryOnTransientConnectionFailure(
            async () =>
            {
                using var scope = services.CreateScope();
                var context =
                    scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
                pending = (await context.Database.GetPendingMigrationsAsync()).ToList();
            },
            logger,
            MaxAttempts,
            RetryDelay
        );
        return pending;
    }

    // A retry starts here again, so it takes the lock and ends the failed attempt's server session
    // before it repeats a statement.
    private async Task MigrateOnce(int commandTimeoutSeconds)
    {
        using var scope = services.CreateScope();
        var progress = new MigrationProgress(logger);
        var configured = scope.ServiceProvider.GetRequiredService<
            DbContextOptions<EquiblesFinancialDbContext>
        >();
        // From the options, because an open or pooled connection gives its string back without the password.
        var connectionString = RelationalOptionsExtension.Extract(configured).ConnectionString;
        await using var context = CreateContext(scope.ServiceProvider, configured, progress);
        context.Database.SetConnectionString(MigrationLock.ForMigrating(connectionString));
        context.Database.SetCommandTimeout(commandTimeoutSeconds);

        await using var migrationLock = await TakeLock(context, connectionString);
        try
        {
            await migrationLock.EndAbandonedSessions(logger);
            await MigrateLocked(context, progress);
        }
        finally
        {
            // Before the lock goes, so the next migrator does not find this session.
            await context.Database.CloseConnectionAsync();
        }
    }

    private async Task MigrateLocked(EquiblesFinancialDbContext context, MigrationProgress progress)
    {
        await context.Database.OpenConnectionAsync();
        var problem = await Program.FindSearchExtensionAheadOfImage(
            context.Database.GetDbConnection()
        );
        if (problem != null)
            throw new InvalidOperationException(problem);

        var pending = (await context.Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count == 0)
            logger.LogInformation("The database has no pending migrations.");
        else
            logger.LogInformation(
                "{Count} pending migration(s): {Migrations}.",
                pending.Count,
                string.Join(", ", pending)
            );
        await InterruptedIndexBuilds.Remove(context, pending, logger);

        progress.Expect(pending.Count);
        try
        {
            await context.Database.MigrateAsync();
            progress.Finished();
        }
        finally
        {
            progress.Failed();
        }

        // A column the migrations just added has no planner statistics yet, and this runs before
        // the application serves a read that filters on it.
        await context.MeasureNewColumns(logger);
    }

    // A context of its own, so the session name, the missing pool and the progress log stay out of
    // the contexts that serve requests.
    private static EquiblesFinancialDbContext CreateContext(
        IServiceProvider services,
        DbContextOptions<EquiblesFinancialDbContext> configured,
        MigrationProgress progress
    )
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>(configured);
        progress.Attach(options);
        return new EquiblesFinancialDbContext(
            options.Options,
            services.GetRequiredService<ModuleConfigurationSet<EquiblesFinancialDbContext>>()
        );
    }

    private async Task<MigrationLock> TakeLock(DbContext context, string connectionString)
    {
        try
        {
            return await MigrationLock.Acquire(connectionString, logger);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // An advisory lock belongs to one database, so the database has to exist first.
            await CreateDatabase(context);
            return await MigrationLock.Acquire(connectionString, logger);
        }
    }

    private static async Task CreateDatabase(DbContext context)
    {
        try
        {
            await context.GetService<IRelationalDatabaseCreator>().CreateAsync();
        }
        catch (PostgresException ex)
            when (ex.SqlState
                    is PostgresErrorCodes.DuplicateDatabase
                        or PostgresErrorCodes.UniqueViolation
            )
        {
            // Another migrator created it in the same moment.
        }
    }
}
