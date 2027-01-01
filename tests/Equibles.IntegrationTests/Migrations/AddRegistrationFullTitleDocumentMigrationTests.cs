using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class AddRegistrationFullTitleDocumentMigrationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task UpDownReapply_AddsOnlyTwoNullableUuidColumnsWithoutBackfillOrConstraints()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "FULL",
            Name: "Full Title Issuer",
            Cik: "0000004911"
        );
        DbContext.AddRange(
            issuer,
            new IssuerSecurityRegistration
            {
                Issuer = issuer,
                TradingSymbol = "FULL",
                Title = "Common",
                AccessionNumber = "0000004911-26-000001",
                FiledDate = new DateOnly(2026, 3, 1),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var migration = new AddRegistrationFullTitleDocument();
        migration
            .UpOperations.Should()
            .HaveCount(2)
            .And.AllSatisfy(operation =>
            {
                var add = operation.Should().BeOfType<AddColumnOperation>().Subject;
                add.Table.Should().Be("IssuerSecurityRegistration");
                add.ColumnType.Should().Be("uuid");
                add.IsNullable.Should().BeTrue();
                add.DefaultValue.Should().BeNull();
                add.DefaultValueSql.Should().BeNull();
            });
        migration
            .UpOperations.Cast<AddColumnOperation>()
            .Select(op => op.Name)
            .Should()
            .Equal("FullTitleDocumentId", "FullTitleXbrlContentId");

        // Rolled back so other tests keep the migrated table.
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        await Run(migration.DownOperations);
        await Run(migration.UpOperations);
        await Run(migration.DownOperations);
        await Run(migration.UpOperations);

        var stored = await DbContext
            .Set<IssuerSecurityRegistration>()
            .AsNoTracking()
            .SingleAsync();
        stored.TradingSymbol.Should().Be("FULL");
        stored.Title.Should().Be("Common");
        stored.FullTitleDocumentId.Should().BeNull();
        stored.FullTitleXbrlContentId.Should().BeNull();
    }

    private async Task Run(IReadOnlyList<MigrationOperation> operations)
    {
        var commands = DbContext.GetService<IMigrationsSqlGenerator>().Generate(operations);
        foreach (var command in commands)
            await DbContext.Database.ExecuteSqlRawAsync(command.CommandText);
    }
}
