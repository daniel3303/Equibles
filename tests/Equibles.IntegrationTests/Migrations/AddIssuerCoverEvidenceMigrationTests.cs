using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddIssuerCoverEvidenceMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // The upgrade of a database in use: what is stored stays as it is, down to the files of the large tables.
    [Fact]
    public async Task Up_OnAPopulatedDatabase_OnlyAddsItsTables()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACME",
            Name: "Acme",
            Cik: "0000000101"
        );
        DbContext.AddRange(
            new Document
            {
                Issuer = issuer,
                Content = Stored("filing"),
                XbrlContent = Stored("capture"),
                DocumentType = DocumentType.TenK,
                ReportingDate = new DateOnly(2026, 3, 1),
                ReportingForDate = new DateOnly(2025, 12, 31),
                AccessionNumber = "0000000101-26-000001",
            },
            new IssuerSecurityRegistration
            {
                Issuer = issuer,
                TradingSymbol = "ACME",
                Title = "Class A Common Stock",
                AccessionNumber = "0000000101-26-000001",
                FiledDate = new DateOnly(2026, 3, 1),
            }
        );
        await DbContext.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        // Rolled back, so the other tests keep the migrated tables.
        await using var transaction = await connection.BeginTransactionAsync();
        var migration = new AddIssuerCoverEvidence();

        await Run(connection, migration.DownOperations);
        var before = await State(connection);
        await Run(connection, migration.UpOperations);

        (await State(connection)).Should().Equal(before);
        migration
            .UpOperations.Should()
            .OnlyContain(operation =>
                operation is CreateTableOperation || operation is CreateIndexOperation
            );
    }

    private static File Stored(string name) =>
        new()
        {
            Name = name,
            Extension = "txt",
            ContentType = "text/plain",
        };

    private async Task Run(
        NpgsqlConnection connection,
        IReadOnlyList<MigrationOperation> operations
    )
    {
        foreach (
            var generated in DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations)
        )
        {
            await using var command = new NpgsqlCommand(generated.CommandText, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    // Each earlier table with its file on disk, its columns and its row count.
    private static async Task<List<string>> State(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname || ' ' || c.relfilenode || ' '
                || (SELECT count(*) FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped)
                || ' ' || (xpath('/row/n/text()', query_to_xml('SELECT count(*) n FROM ' || c.oid::regclass, false, true, '')))[1]
            FROM pg_class c
            WHERE c.oid IN ('"Document"'::regclass, '"File"'::regclass, '"EquityIssuer"'::regclass,
                '"IssuerSecurityRegistration"'::regclass)
            ORDER BY 1
            """,
            connection
        );
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));
        return tables;
    }
}
