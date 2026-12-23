using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Equibles.IntegrationTests.Data;

[Collection(ParadeDbCollection.Name)]
public class NewColumnStatisticsTests
{
    // Autovacuum is off on every table a test measures: its own analyze, landing between the
    // setup and the call, would measure the column first.
    private const string AnalyzedTableWithANewColumn = """
        CREATE TABLE "Trade" ("Id" int PRIMARY KEY) WITH (autovacuum_enabled = false);
        INSERT INTO "Trade" SELECT generate_series(1, 2000);
        ANALYZE "Trade";
        ALTER TABLE "Trade" ADD COLUMN "RepeatOf" text;
        """;

    private readonly ParadeDbFixture _fixture;

    public NewColumnStatisticsTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ColumnAddedToAnAnalyzedTable_IsMeasuredOnce()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(setup, AnalyzedTableWithANewColumn);
                (await MeasuredColumns(setup, "Trade")).Should().Equal("Id");
                await using var context = ContextFor(database);

                var analyzed = await context.MeasureNewColumns(NullLogger.Instance);

                analyzed.Should().Equal("public.\"Trade\"");
                (await MeasuredColumns(setup, "Trade")).Should().Contain("RepeatOf");
                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            }
        );
    }

    // An analyze of named columns gathers nothing for an index on an expression, so such a table
    // is analyzed whole.
    [Fact]
    public async Task IndexOnAnExpressionOfTheNewColumn_IsMeasuredToo()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(
                    setup,
                    $"""
                    {AnalyzedTableWithANewColumn}
                    CREATE INDEX "IX_Trade_RepeatOfFold" ON "Trade" (lower("RepeatOf"));
                    """
                );
                await using var context = ContextFor(database);

                await context.MeasureNewColumns(NullLogger.Instance);

                (await MeasuredColumns(setup, "IX_Trade_RepeatOfFold")).Should().NotBeEmpty();
            }
        );
    }

    // A migration that creates a table and fills it in one go leaves it with rows and no
    // statistics at all.
    [Fact]
    public async Task TableFilledButNeverAnalyzed_IsMeasuredOnce()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(
                    setup,
                    """
                    CREATE TABLE "Cursor" ("Id" int PRIMARY KEY, "Name" text)
                        WITH (autovacuum_enabled = false);
                    INSERT INTO "Cursor" SELECT n, 'x' FROM generate_series(1, 2000) AS n;
                    """
                );
                await using var context = ContextFor(database);

                (await context.MeasureNewColumns(NullLogger.Instance))
                    .Should()
                    .Equal("public.\"Cursor\"");

                (await MeasuredColumns(setup, "Cursor")).Should().BeEquivalentTo("Id", "Name");
                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            }
        );
    }

    // Each of these would otherwise be analyzed again on every start: none ever gains the
    // statistics row the check looks for.
    [Fact]
    public async Task TablesAnAnalyzeCannotMeasure_AreLeftAlone()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(
                    setup,
                    """
                    CREATE TABLE "Empty" ("Id" int);
                    ANALYZE "Empty";
                    CREATE TABLE "SwitchedOff" ("Id" int, "Blob" text)
                        WITH (autovacuum_enabled = false);
                    ALTER TABLE "SwitchedOff" ALTER COLUMN "Blob" SET STATISTICS 0;
                    INSERT INTO "SwitchedOff" SELECT n, 'x' FROM generate_series(1, 2000) AS n;
                    ANALYZE "SwitchedOff";
                    CREATE TABLE "Computed" ("Id" int, "Twice" int GENERATED ALWAYS AS ("Id" * 2) VIRTUAL)
                        WITH (autovacuum_enabled = false);
                    INSERT INTO "Computed" ("Id") SELECT generate_series(1, 2000);
                    ANALYZE "Computed";
                    CREATE TABLE "Place" ("Id" int, "Shape" geometry)
                        WITH (autovacuum_enabled = false);
                    INSERT INTO "Place" ("Id") SELECT generate_series(1, 2000);
                    ANALYZE "Place";
                    """
                );
                // The image's own extension tables are the proof for the extension rule: they hold
                // rows no analyze has measured. An image without them must fail here, not pass.
                (await ExtensionTablesNeverAnalyzed(setup))
                    .Should()
                    .BePositive();
                await using var context = ContextFor(database);

                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            }
        );
    }

    // A role sees no statistics of a table it may not read, and may not analyze it either.
    [Fact]
    public async Task TableOfAnotherRole_IsLeftAlone()
    {
        var role = $"app_{Guid.NewGuid():N}";
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(
                    setup,
                    $"""
                    CREATE ROLE {role} LOGIN PASSWORD 'scratch';
                    {AnalyzedTableWithANewColumn}
                    ALTER TABLE "Trade" OWNER TO {role};
                    CREATE TABLE "Foreign" ("Id" int) WITH (autovacuum_enabled = false);
                    INSERT INTO "Foreign" SELECT generate_series(1, 2000);
                    ANALYZE "Foreign";
                    CREATE TABLE "Guarded" ("Id" int) WITH (autovacuum_enabled = false);
                    INSERT INTO "Guarded" SELECT generate_series(1, 2000);
                    ALTER TABLE "Guarded" OWNER TO {role};
                    ALTER TABLE "Guarded" ENABLE ROW LEVEL SECURITY;
                    ALTER TABLE "Guarded" FORCE ROW LEVEL SECURITY;
                    """
                );
                await using var context = ContextFor(database, role, "scratch");

                (await context.MeasureNewColumns(NullLogger.Instance))
                    .Should()
                    .Equal("public.\"Trade\"");
                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            },
            cleanUp: $"DROP ROLE IF EXISTS {role}"
        );
    }

    [Fact]
    public async Task TableHeldByAnotherSession_IsLeftForTheNextStart()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(setup, AnalyzedTableWithANewColumn);
                await using var context = ContextFor(database);
                // Sized for index rebuilds, as after migrations: only the lock wait can end the
                // analyze within the time asserted below.
                context.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
                var shortWait = TimeSpan.FromMilliseconds(200);

                // What a vacuum or an index build on the table holds.
                await using (var held = await setup.BeginTransactionAsync())
                {
                    await Execute(setup, "LOCK TABLE \"Trade\" IN SHARE UPDATE EXCLUSIVE MODE");
                    var waited = System.Diagnostics.Stopwatch.StartNew();

                    (await context.MeasureNewColumns(NullLogger.Instance, shortWait))
                        .Should()
                        .BeEmpty();

                    waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
                    await held.RollbackAsync();
                }

                (await context.MeasureNewColumns(NullLogger.Instance, shortWait))
                    .Should()
                    .Equal("public.\"Trade\"");
            }
        );
    }

    [Fact]
    public async Task DatabaseThatCannotBeRead_DoesNotStopTheHost()
    {
        await using var context = ContextFor($"not_created_{Guid.NewGuid():N}");

        (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
    }

    [Fact]
    public async Task CancelledStart_DoesNotThrow()
    {
        await InScratchDatabase(
            async (setup, database) =>
            {
                await Execute(setup, AnalyzedTableWithANewColumn);
                await using var context = ContextFor(database);
                using var cancelled = new CancellationTokenSource();
                await cancelled.CancelAsync();

                (
                    await context.MeasureNewColumns(
                        NullLogger.Instance,
                        cancellationToken: cancelled.Token
                    )
                )
                    .Should()
                    .BeEmpty();
            }
        );
    }

    private async Task InScratchDatabase(
        Func<NpgsqlConnection, string, Task> body,
        string cleanUp = null
    )
    {
        // The check reads every table of its database, so a scratch one keeps other tests' tables
        // out of the answer.
        var database = $"column_statistics_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(_fixture.ConnectionString);
        await admin.OpenAsync();
        await Execute(admin, $"CREATE DATABASE {database}");
        try
        {
            await using var setup = new NpgsqlConnection(ScratchConnectionString(database));
            await setup.OpenAsync();
            await body(setup, database);
        }
        finally
        {
            await Execute(admin, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            if (cleanUp != null)
                await Execute(admin, cleanUp);
        }
    }

    private DbContext ContextFor(string database, string username = null, string password = null) =>
        new(
            new DbContextOptionsBuilder()
                .UseNpgsql(ScratchConnectionString(database, username, password))
                .Options
        );

    private string ScratchConnectionString(
        string database,
        string username = null,
        string password = null
    )
    {
        var builder = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = database,
            Pooling = false,
        };
        if (username != null)
        {
            builder.Username = username;
            builder.Password = password;
        }
        return builder.ToString();
    }

    private static async Task<List<string>> MeasuredColumns(
        NpgsqlConnection connection,
        string table
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT attname::text FROM pg_stats WHERE tablename = @table",
            connection
        );
        command.Parameters.AddWithValue("table", table);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            columns.Add(reader.GetString(0));
        return columns;
    }

    private static async Task<long> ExtensionTablesNeverAnalyzed(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM pg_class AS c
            JOIN pg_depend AS d
              ON d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e'
            WHERE c.relkind = 'r'
              AND c.reltuples <> 0
              AND NOT EXISTS (
                  SELECT 1
                  FROM pg_stats AS s
                  WHERE s.schemaname = c.relnamespace::regnamespace::text
                    AND s.tablename = c.relname
              )
            """,
            connection
        );
        return (long)await command.ExecuteScalarAsync();
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
