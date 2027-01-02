using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class WithholdEquityDailyOpenMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task Down_WhileAnOpenIsWithheld_FailsInsteadOfWritingAPrice()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc");
        var price = new EquityDailyStockPrice
        {
            Listing = issuer.Presentation.Listing,
            SourceTicker = "AAPL",
            Date = new DateOnly(2026, 12, 31),
            High = 11m,
            Low = 9m,
            Close = 10m,
            AdjustedClose = 10m,
            Volume = 100,
        };
        DbContext.AddRange(issuer, price);
        await DbContext.SaveChangesAsync();

        // Each rollback of the migration is itself rolled back, so the other tests keep the migrated table.
        await using (await DbContext.Database.BeginTransactionAsync())
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(Down);
            failure.SqlState.Should().Be(PostgresErrorCodes.NotNullViolation);
            failure.ColumnName.Should().Be("Open");
        }
        (await DbContext.Set<EquityDailyStockPrice>().AsNoTracking().SingleAsync())
            .Open.Should()
            .BeNull();

        price.Open = 9.5m;
        await DbContext.SaveChangesAsync();
        await using (await DbContext.Database.BeginTransactionAsync())
        {
            await Down();
            (await DbContext.Set<EquityDailyStockPrice>().AsNoTracking().SingleAsync())
                .Open.Should()
                .Be(9.5m);
        }
    }

    private async Task Down()
    {
        var commands = DbContext
            .GetService<IMigrationsSqlGenerator>()
            .Generate(new WithholdEquityDailyOpen().DownOperations);
        foreach (var command in commands)
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }
}
