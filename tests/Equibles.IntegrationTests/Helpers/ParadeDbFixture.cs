using Equibles.Cboe.Data;
using Equibles.Cftc.Data;
using Equibles.CommonStocks.Data;
using Equibles.Congress.Data;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.DelayedTrades.Data;
using Equibles.EquityMarkets.Data;
using Equibles.Errors.Data;
using Equibles.FdaCatalysts.Data;
using Equibles.Finra.Data;
using Equibles.Fred.Data;
using Equibles.GovernmentContracts.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.Media.Data;
using Equibles.Messaging;
using Equibles.ParadeDB.EntityFrameworkCore;
using Equibles.Prices.Data;
using Equibles.Sec.Data;
using Equibles.Sec.FinancialFacts.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Respawn;
using Testcontainers.PostgreSql;
using Xunit;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Boots a ParadeDB (PostgreSQL + pgvector + pg_search) container once per xUnit collection,
/// applies the production EF Core migrations against it, and exposes helpers for tests to
/// pull a fresh <see cref="EquiblesFinancialDbContext"/> and truncate user data between tests via
/// Respawn.
///
/// MCP integration tests share a single container — boot cost (~30s on a cold pull,
/// migration apply is ~5-10s) is amortised across the suite. Each test calls
/// <see cref="ResetAsync"/> from its <see cref="IAsyncLifetime.InitializeAsync"/> to guarantee
/// a clean state without re-running migrations.
/// </summary>
public class ParadeDbFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(
        "paradedb/paradedb:0.26.2-pg18"
    )
        .WithDatabase("equibles_integration")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    protected virtual string MigrationTarget => null;
    protected virtual bool IncludeLegacyMappings => false;

    // Columns a pinned schema predates but the current code filters on in SQL, which an ignored
    // mapping cannot serve.
    protected virtual string PostMigrationSql => null;

    private Respawner _respawner;

    public string ConnectionString { get; private set; }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        ConnectionString = _container.GetConnectionString();
        await WaitUntilAcceptingHostConnections();

        await using (var ctx = CreateNativeDbContext())
        {
            // Production timeout: SetCommandTimeout for paranoid index rebuilds. Tests don't need
            // the hour-long ceiling, but a few minutes guards against a slow container on a
            // first-run cold start where Postgres is still warming up its shared buffers.
            ctx.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await ctx.GetService<IMigrator>().MigrateAsync(MigrationTarget);
            if (PostMigrationSql != null)
                await ctx.Database.ExecuteSqlRawAsync(PostMigrationSql);
        }

        // Respawn snapshots user tables once and replays TRUNCATE on every reset — far faster
        // than dropping/recreating schemas. Excluding __EFMigrationsHistory means the migration
        // state survives resets so we never re-apply migrations between tests.
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        _respawner = await Respawner.CreateAsync(
            connection,
            new RespawnerOptions
            {
                DbAdapter = DbAdapter.Postgres,
                SchemasToInclude = ["public"],
                TablesToIgnore = [new Respawn.Graph.Table("__EFMigrationsHistory")],
            }
        );
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    // On a loaded Docker VM the first host connection can exceed Npgsql's connect timeout after
    // the container's readiness probe has already passed, so retry until one actually opens.
    private async Task WaitUntilAcceptingHostConnections()
    {
        var deadline = DateTime.UtcNow.AddMinutes(5);
        var probe = new NpgsqlConnectionStringBuilder(ConnectionString) { Timeout = 5 }.ToString();
        while (true)
        {
            try
            {
                await using var connection = new NpgsqlConnection(probe);
                await connection.OpenAsync();
                return;
            }
            catch (NpgsqlException ex) when (ex.IsTransient && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    /// <summary>
    /// Returns a fresh, attached <see cref="EquiblesFinancialDbContext"/>. The caller owns disposal.
    /// Configurations mirror production: pgvector, ParadeDB, query splitting, lazy loading,
    /// and the migrations assembly so any future <c>MigrateAsync</c> call (e.g., reset)
    /// uses the same migration set.
    /// </summary>
    public EquiblesFinancialDbContext CreateNativeDbContext() =>
        CreateDbContext(null, null, includeLegacyMappings: false);

    public EquiblesFinancialDbContext CreateDbContext() =>
        CreateDbContext(configure: null, configureNpgsql: null);

    /// <summary>
    /// Returns a fresh <see cref="EquiblesFinancialDbContext"/> after applying the
    /// caller-supplied <paramref name="configure"/> delegate to the
    /// <see cref="DbContextOptionsBuilder{TContext}"/> — used by tests that
    /// need to attach EF Core interceptors or otherwise tweak the context
    /// without duplicating the full production-mirror setup.
    /// </summary>
    public EquiblesFinancialDbContext CreateDbContext(
        Action<DbContextOptionsBuilder<EquiblesFinancialDbContext>> configure,
        Action<Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder> configureNpgsql =
            null,
        bool? includeLegacyMappings = null,
        bool? pinnedSchema = null
    )
    {
        var legacyMappings = includeLegacyMappings ?? IncludeLegacyMappings;
        var pinned = pinnedSchema ?? MigrationTarget != null;
        var optionsBuilder = new DbContextOptionsBuilder<EquiblesFinancialDbContext>();
        optionsBuilder.UseNpgsql(
            ConnectionString,
            npgsql =>
            {
                npgsql.UseVector();
                npgsql.UseParadeDb();
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                npgsql.MigrationsAssembly(
                    typeof(Equibles.Migrations.DesignTimeDbContextFactory).Assembly
                );
                configureNpgsql?.Invoke(npgsql);
            }
        );
        if (legacyMappings || pinned)
            optionsBuilder.ConfigureWarnings(warnings =>
                warnings.Ignore(RelationalEventId.PendingModelChangesWarning)
            );
        optionsBuilder.UseLazyLoadingProxies();
        optionsBuilder.AddInterceptors(new DailyStockPriceSeedInterceptor());
        configure?.Invoke(optionsBuilder);

        IModuleConfiguration[] modules =
        [
            new CommonStocksModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new FinraModuleConfiguration(),
            new FredModuleConfiguration(),
            new PricesModuleConfiguration(),
            new Equibles.EquiblesApi.Data.EquiblesApiModuleConfiguration(),
            new CftcModuleConfiguration(),
            new CboeModuleConfiguration(),
            new FdaCatalystsModuleConfiguration(),
            new GovernmentContractsModuleConfiguration(),
            new EquityMarketsModuleConfiguration(),
            new DelayedTradesModuleConfiguration(),
            new SecModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new MediaModuleConfiguration(),
            new ErrorsModuleConfiguration(),
        ];

        IEnumerable<IModuleConfiguration> configured = modules;
        if (legacyMappings)
            configured = configured.Append(new Equibles.TestSupport.LegacyEquityTestMappings());
        if (pinned)
            configured = configured.Append(
                pinnedSchema == null
                    ? new Equibles.TestSupport.HistoricalSchemaTestMappings()
                    : new Equibles.TestSupport.PinnedSchemaTestMappings()
            );
        return new EquiblesFinancialDbContext(
            optionsBuilder.Options,
            new ModuleConfigurationSet<EquiblesFinancialDbContext>(configured)
        );
    }

    /// <summary>
    /// Truncates every user table in <c>public</c> while keeping the schema and migration
    /// history intact. Call from a test's <c>InitializeAsync</c> so each test starts from
    /// an empty database without paying the migration cost again. Also drops the holdings
    /// repository's process-wide report-date cache — every test shares this one database
    /// (same connection string), so a list cached by one test would leak into the next.
    /// </summary>
    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await Equibles.TestSupport.ImmutableEvidenceTestReset.Run(
            connection,
            () => _respawner.ResetAsync(connection)
        );
        // TRUNCATE keeps planner statistics, so one test's ANALYZE would steer a later test's
        // plans; clearing them gives every test a never-analyzed database.
        await using (
            var clearStatistics = new NpgsqlCommand(
                """
                DELETE FROM pg_statistic
                WHERE starelid IN (
                    SELECT oid FROM pg_class WHERE relnamespace = 'public'::regnamespace
                );
                """,
                connection
            )
        )
            await clearStatistics.ExecuteNonQueryAsync();
        InstitutionalHoldingRepository.ResetProcessWideCaches();
    }
}
