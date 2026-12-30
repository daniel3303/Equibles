using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddFiscalYearNamingSourceMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // Every naming stored before the migration came from the annual reports, so it is also what they say;
    // its source stays null, the state the import reads as annual reports.
    [Fact]
    public async Task Up_CopiesEveryStoredNamingAsWhatTheAnnualReportsSay()
    {
        var startYear = Seed("STRT", "0000004871", -1);
        var endYear = Seed("ENDS", "0000004872", 0);
        var unsettled = Seed("NONE", "0000004873", null);
        DbContext.AddRange(startYear, endYear, unsettled);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        // Rolled back, so the other tests keep the migrated table.
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        var migration = new AddFiscalYearNamingSource();

        await Run(migration.DownOperations);
        await Run(migration.UpOperations);

        var stored = await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .ToDictionaryAsync(issuer => issuer.Id);
        foreach (var (seeded, naming) in new[] { (startYear, (int?)-1), (endYear, 0), (unsettled, null) })
        {
            stored[seeded.Id].FiscalYearLabelOffset.Should().Be(naming);
            stored[seeded.Id].FilingFiscalYearLabelOffset.Should().Be(naming);
            stored[seeded.Id].FiscalYearLabelOffsetSource.Should().BeNull();
            stored[seeded.Id].FilingMajorityFiscalYearLabelOffset.Should().BeNull();
        }
    }

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        var commands = DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations);
        foreach (var command in commands)
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }

    private static EquityIssuer Seed(string ticker, string cik, int? naming)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} issuer",
            Cik: cik
        );
        issuer.FiscalYearLabelOffset = naming;
        return issuer;
    }
}
