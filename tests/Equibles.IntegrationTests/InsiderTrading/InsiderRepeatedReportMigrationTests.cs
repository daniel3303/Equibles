using Equibles.CommonStocks.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.InsiderTrading;

// The schema step and the finite claim repair behind repeated insider reports.
[Collection(ParadeDbCollection.Name)]
public class InsiderRepeatedReportMigrationTests(ParadeDbFixture fixture)
{
    private const string BeforeColumn = "20261207081447_AddIssuerCoverStatementFileNumberIndex";
    private const string WithColumn = "20261207115054_MarkRepeatedInsiderReports";

    private static readonly string[] CoveringIndexes =
    [
        "IX_InsiderTransaction_TransactionDate_Covering",
        "IX_InsiderTransaction_EquityIssuerId_TransactionDate_Covering",
    ];

    [Fact]
    public async Task MarkRepeatedInsiderReports_RebuildsBothCoveringIndexesAsTheModelDeclaresThem()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, BeforeColumn);
        var context = database.Context;
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync(WithColumn);

        // Index includes are a design-time annotation the read-optimized runtime model drops.
        var entity = context
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(InsiderTransaction))!;
        foreach (var name in CoveringIndexes)
        {
            var includes = entity
                .GetIndexes()
                .Single(index => index.GetDatabaseName() == name)
                .GetIncludeProperties()!;
            includes.Should().Contain(nameof(InsiderTransaction.RepeatOfAccessionNumber));
            (await IndexDefinition(database, name))
                .Should()
                .EndWith(
                    "INCLUDE ("
                        + string.Join(", ", includes.Select(column => $"\"{column}\""))
                        + ")"
                );
        }
        (await IndexNames(database))
            .Should()
            .NotContain(name => name.EndsWith("_CoveringBuild"), "each build was renamed in");

        await migrator.MigrateAsync(BeforeColumn);

        foreach (var name in CoveringIndexes)
            (await IndexDefinition(database, name)).Should().NotContain("RepeatOfAccessionNumber");
    }

    [Fact]
    public async Task ReleaseLaterFiledOriginalClaims_ReleasesTheClaimAndDropsTheLaterFilingForReingest()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, WithColumn);
        var context = database.Context;
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CLM", Cik: "0001842731");
        var owner = new InsiderOwner
        {
            Id = Guid.NewGuid(),
            OwnerCik = "0001910424",
            Name = "Owner",
        };
        context.Add(issuer);
        context.Add(owner);
        InsiderTransaction Row(
            string accession,
            DateOnly filed,
            TransactionCode code = TransactionCode.Sale,
            int order = 0,
            string supersedes = null
        ) =>
            new()
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = issuer.Id,
                InsiderOwnerId = owner.Id,
                AccessionNumber = accession,
                TransactionOrder = order,
                FilingDate = filed,
                TransactionDate = filed.AddDays(-2),
                TransactionCode = code,
                Shares = 100,
                SecurityTitle = "Common Stock",
                OwnershipNature = OwnershipNature.Direct,
                IsAmendment = supersedes != null,
                SupersededAccessionNumber = supersedes,
                ParserVersion = InsiderTransaction.CurrentParserVersion,
            };
        var rows = new Dictionary<string, InsiderTransaction>
        {
            // A 4/A filed 2026-09-16 that claimed the Form 4 filed two days after it.
            ["wrongClaim"] = Row(
                "0001976408-26-000852",
                new DateOnly(2026, 9, 16),
                supersedes: "0001976408-26-000856"
            ),
            ["laterMarker"] = Row(
                "0001976408-26-000856",
                new DateOnly(2026, 9, 18),
                TransactionCode.IngestMarker
            ),
            ["laterLeftover"] = Row("0001976408-26-000856", new DateOnly(2026, 9, 18), order: 1),
            // A 4/A that superseded the original filed before it stays as it is.
            ["rightClaim"] = Row(
                "0001976408-24-000200",
                new DateOnly(2024, 4, 2),
                supersedes: "0001976408-24-000100"
            ),
            ["earlierMarker"] = Row(
                "0001976408-24-000100",
                new DateOnly(2024, 3, 16),
                TransactionCode.IngestMarker
            ),
            ["unrelated"] = Row("0001976408-25-000300", new DateOnly(2025, 5, 5)),
        };
        context.AddRange(rows.Values);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        await context.GetService<IMigrator>().MigrateAsync();

        var stored = await context
            .Set<InsiderTransaction>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.Id);
        stored
            .Keys.Should()
            .BeEquivalentTo(
                new[] { "wrongClaim", "rightClaim", "earlierMarker", "unrelated" }.Select(key =>
                    rows[key].Id
                ),
                "the later filing's rows go, so the filing sync reads it again from EDGAR"
            );
        stored[rows["wrongClaim"].Id].SupersededAccessionNumber.Should().BeNull();
        stored[rows["rightClaim"].Id].SupersededAccessionNumber.Should().Be("0001976408-24-000100");
    }

    private static async Task<string> IndexDefinition(
        IsolatedMigrationDatabase database,
        string name
    )
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE indexname = @name",
            connection
        );
        command.Parameters.AddWithValue("name", name);
        return (string)await command.ExecuteScalarAsync();
    }

    private static async Task<List<string>> IndexNames(IsolatedMigrationDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT indexname FROM pg_indexes WHERE tablename = 'InsiderTransaction'",
            connection
        );
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }
}
