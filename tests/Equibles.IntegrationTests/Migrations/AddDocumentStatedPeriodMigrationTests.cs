using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddDocumentStatedPeriodMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task Up_OnPostgres18_AddsAVirtualColumnWithoutRewritingTheTable()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "PERIOD",
            Name: "Period issuer",
            Cik: "0000004862"
        );
        DbContext.AddRange(
            new[] { DateOnly.MinValue, new DateOnly(2025, 12, 31) }.Select(period => new Document
            {
                Issuer = issuer,
                Content = new File
                {
                    Name = "filing",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.Def14A,
                ReportingDate = new DateOnly(2026, 3, 1),
                ReportingForDate = period,
            })
        );
        await DbContext.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        // Rolled back, so the other tests keep the migrated table.
        await using var transaction = await connection.BeginTransactionAsync();
        var migration = new AddDocumentStatedPeriod();

        await Run(connection, migration.DownOperations);
        (await ColumnKind(connection)).Should().BeNull();
        var before = await FileNode(connection);
        await Run(connection, migration.UpOperations);

        (await ColumnKind(connection)).Should().Be("v");
        (await FileNode(connection)).Should().Be(before);
        (await StatedPeriods(connection)).Should().Equal(null, new DateOnly(2025, 12, 31));
    }

    // The search extension's image runs PostgreSQL 18, so the older branch runs on the two columns it reads.
    [Fact]
    public async Task Up_BelowPostgres18_AddsAStoredColumnWithTheSameValues()
    {
        await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await server.StartAsync();
        await using var connection = new NpgsqlConnection(server.GetConnectionString());
        await connection.OpenAsync();
        await Execute(
            connection,
            """
            CREATE TABLE "Document" ("Id" int PRIMARY KEY, "ReportingForDate" date NOT NULL);
            INSERT INTO "Document" VALUES (1, '-infinity'), (2, '2025-12-31'), (3, '2028-06-30');
            """
        );
        var migration = new AddDocumentStatedPeriod();

        await Run(connection, migration.UpOperations);

        (await ColumnKind(connection)).Should().Be("s");
        (await StatedPeriods(connection))
            .Should()
            .Equal(null, new DateOnly(2025, 12, 31), new DateOnly(2028, 6, 30));
        await Run(connection, migration.DownOperations);
        (await ColumnKind(connection)).Should().BeNull();
    }

    private async Task Run(
        NpgsqlConnection connection,
        IReadOnlyList<MigrationOperation> operations
    )
    {
        var commands = DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations);
        foreach (var command in commands)
            await Execute(connection, command.CommandText);
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ColumnKind(NpgsqlConnection connection) =>
        (string)
            await Scalar(
                connection,
                """
                SELECT attgenerated::text FROM pg_attribute
                WHERE attrelid = '"Document"'::regclass
                  AND attname = 'StatedReportingForDate' AND NOT attisdropped
                """
            );

    private static async Task<uint> FileNode(NpgsqlConnection connection) =>
        (uint)
            await Scalar(
                connection,
                """SELECT relfilenode FROM pg_class WHERE oid = '"Document"'::regclass"""
            );

    private static async Task<object> Scalar(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task<List<DateOnly?>> StatedPeriods(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            """SELECT "StatedReportingForDate" FROM "Document" ORDER BY "ReportingForDate" """,
            connection
        );
        await using var reader = await command.ExecuteReaderAsync();
        var periods = new List<DateOnly?>();
        while (await reader.ReadAsync())
            periods.Add(reader.IsDBNull(0) ? null : reader.GetFieldValue<DateOnly>(0));
        return periods;
    }
}
