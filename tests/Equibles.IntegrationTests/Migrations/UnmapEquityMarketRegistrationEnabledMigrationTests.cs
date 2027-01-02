using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Migrations.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Equibles.IntegrationTests.Migrations;

[Collection(ParadeDbCollection.Name)]
public class UnmapEquityMarketRegistrationEnabledMigrationTests(ParadeDbFixture fixture)
{
    private const string PreviousMigration = "20270101220541_IndexLegacyCombinedStatementEvidence";

    [Fact]
    public async Task UpAndDown_PreserveRegistrationsFromBothModels()
    {
        await using var database = await IsolatedMigrationDatabase.Create(fixture, PreviousMigration);
        var migrator = database.Context.GetService<IMigrator>();
        await using var current = fixture.CreateDbContext(options =>
            options.UseNpgsql(database.ConnectionString)
        );
        var legacyOptions = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql(database.ConnectionString);
        await using var legacy = new EquiblesFinancialDbContext(
            legacyOptions.Options,
            new ModuleConfigurationSet<EquiblesFinancialDbContext>([new LegacyRegistrationMapping()])
        );

        var oldEnabled = EquityMarketCatalog.ByMarketIdentifierCode("XPAR");
        var oldDisabled = EquityMarketCatalog.ByMarketIdentifierCode("XAMS");
        var newMarket = EquityMarketCatalog.ByMarketIdentifierCode("XBRU");
        await InsertLegacyRegistration(legacy, oldEnabled.Code, true);
        await InsertLegacyRegistration(legacy, oldDisabled.Code, false);
        await AssertInsertRequiresEnabled(current, newMarket.Code);

        await migrator.MigrateAsync(nameof(UnmapEquityMarketRegistrationEnabled));
        await InsertLegacyRegistration(legacy, "legacy-after-upgrade", true);
        var registrations = new EquityMarketRegistrationRepository(current);
        await registrations.EnsureSeeded([oldEnabled, oldDisabled, newMarket]);
        var rows = await registrations.GetAll().AsNoTracking().ToListAsync();
        rows.Select(row => row.Code)
            .Should()
            .BeEquivalentTo(
                [oldEnabled.Code, oldDisabled.Code, newMarket.Code, "legacy-after-upgrade"]
            );

        var expectedFlags = new Dictionary<string, bool>
        {
            [oldEnabled.Code] = true,
            [oldDisabled.Code] = false,
            [newMarket.Code] = false,
            ["legacy-after-upgrade"] = true,
        };
        (await ReadLegacyFlags(legacy)).Should().BeEquivalentTo(expectedFlags);
        var nullFlag = await Assert.ThrowsAsync<PostgresException>(() =>
            current.Database.ExecuteSqlRawAsync(
                """
                UPDATE "EquityMarketRegistration" SET "Enabled" = NULL
                """
            )
        );
        nullFlag.SqlState.Should().Be(PostgresErrorCodes.NotNullViolation);
        nullFlag.ColumnName.Should().Be("Enabled");

        await migrator.MigrateAsync(PreviousMigration);
        await AssertInsertRequiresEnabled(current, "new-after-rollback");
        await InsertLegacyRegistration(legacy, "legacy-after-rollback", false);
        expectedFlags["legacy-after-rollback"] = false;
        (await ReadLegacyFlags(legacy)).Should().BeEquivalentTo(expectedFlags);
    }

    private static async Task AssertInsertRequiresEnabled(
        EquiblesFinancialDbContext context,
        string code
    )
    {
        var entry = context.Add(new EquityMarketRegistration { Code = code });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        var postgres = error.InnerException.Should().BeOfType<PostgresException>().Subject;
        postgres.SqlState.Should().Be(PostgresErrorCodes.NotNullViolation);
        postgres.ColumnName.Should().Be("Enabled");
        entry.State = EntityState.Detached;
    }

    private static async Task InsertLegacyRegistration(
        EquiblesFinancialDbContext context,
        string code,
        bool enabled
    )
    {
        context.Add(new EquityMarketRegistration { Code = code })
            .Property<bool>("Enabled")
            .CurrentValue = enabled;
        await context.SaveChangesAsync();
    }

    private static Task<Dictionary<string, bool>> ReadLegacyFlags(EquiblesFinancialDbContext context) =>
        context
            .Set<EquityMarketRegistration>()
            .Select(row => new { row.Code, Enabled = EF.Property<bool>(row, "Enabled") })
            .ToDictionaryAsync(row => row.Code, row => row.Enabled);

    private sealed class LegacyRegistrationMapping : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) =>
            builder.Entity<EquityMarketRegistration>().Property<bool>("Enabled");
    }
}
