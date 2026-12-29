using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddNportHoldingDebtTermsMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // A stored position was never examined for a debt section, which "no" would misstate.
    [Fact]
    public async Task Up_LeavesEveryStoredPositionUnread()
    {
        var filing = new NportFiling
        {
            RegistrantCik = "0000000991",
            AccessionNumber = "stored",
            Holdings = [new NportHolding { Name = "Stored bond", ValueUsd = 10 }],
        };
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        // Rolled back, so the other tests keep the migrated table.
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        var migration = new AddNportHoldingDebtTerms();

        await Run(migration.DownOperations);
        await Run(migration.UpOperations);

        var stored = await DbContext.Set<NportHolding>().AsNoTracking().SingleAsync();
        stored.Name.Should().Be("Stored bond");
        stored.DebtSectionStated.Should().BeNull();
        stored.DebtMaturityDate.Should().BeNull();
        stored.DebtCouponKind.Should().BeNull();
        stored.DebtAnnualizedRate.Should().BeNull();
        stored.DebtInDefault.Should().BeNull();
        stored.DebtInterestInArrears.Should().BeNull();
        stored.DebtInterestPaidInKind.Should().BeNull();
    }

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        var commands = DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations);
        foreach (var command in commands)
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }
}
