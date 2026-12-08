using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Equibles.IntegrationTests.Data;

[Collection(ParadeDbCollection.Name)]
public class NewColumnStatisticsTests
{
    private readonly ParadeDbFixture _fixture;

    public NewColumnStatisticsTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ColumnAddedToAnAnalyzedTable_IsMeasuredOnce()
    {
        await InScratchDatabase(
            async (setup, context) =>
            {
                await Execute(
                    setup,
                    """
                    CREATE TABLE "Trade" ("Id" int PRIMARY KEY);
                    INSERT INTO "Trade" SELECT generate_series(1, 2000);
                    ANALYZE "Trade";
                    ALTER TABLE "Trade" ADD COLUMN "RepeatOf" text;
                    """
                );
                (await MeasuredColumns(setup, "Trade")).Should().NotContain("RepeatOf");

                var analyzed = await context.MeasureNewColumns(NullLogger.Instance);

                analyzed.Should().Equal("public.\"Trade\"");
                (await MeasuredColumns(setup, "Trade")).Should().Contain("RepeatOf");
                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            }
        );
    }

    // Each of these would otherwise be analyzed again on every start: none ever gains the
    // statistics row the check looks for. The scratch database also carries the image's
    // extension tables, which hold rows no analyze has measured and belong to their extension.
    [Fact]
    public async Task TablesAnAnalyzeCannotMeasure_AreLeftAlone()
    {
        await InScratchDatabase(
            async (setup, context) =>
            {
                await Execute(
                    setup,
                    """
                    CREATE TABLE "NeverAnalyzed" ("Id" int) WITH (autovacuum_enabled = false);
                    INSERT INTO "NeverAnalyzed" SELECT generate_series(1, 2000);
                    CREATE TABLE "Empty" ("Id" int);
                    ANALYZE "Empty";
                    CREATE TABLE "SwitchedOff" ("Id" int, "Blob" text);
                    ALTER TABLE "SwitchedOff" ALTER COLUMN "Blob" SET STATISTICS 0;
                    INSERT INTO "SwitchedOff" SELECT n, 'x' FROM generate_series(1, 2000) AS n;
                    ANALYZE "SwitchedOff";
                    """
                );

                (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
            }
        );
    }

    [Fact]
    public async Task DatabaseThatCannotBeRead_DoesNotStopTheHost()
    {
        await using var context = ContextFor($"not_created_{Guid.NewGuid():N}");

        (await context.MeasureNewColumns(NullLogger.Instance)).Should().BeEmpty();
    }

    private async Task InScratchDatabase(Func<NpgsqlConnection, DbContext, Task> body)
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
            await using var context = ContextFor(database);
            await body(setup, context);
        }
        finally
        {
            await Execute(admin, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private DbContext ContextFor(string database) =>
        new(new DbContextOptionsBuilder().UseNpgsql(ScratchConnectionString(database)).Options);

    private string ScratchConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Database = database,
            Pooling = false,
        }.ToString();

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

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
