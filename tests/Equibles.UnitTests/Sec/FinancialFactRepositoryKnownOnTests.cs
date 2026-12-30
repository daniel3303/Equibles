using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

public class FinancialFactRepositoryKnownOnTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly Guid Revenue = Guid.NewGuid();

    // FY2024 revenue as first filed (2025-02-20), then restated in the FY2025 report (2026-02-19).
    [Fact]
    public async Task AFigureALaterFilingRestatedReadsAsFirstFiled()
    {
        await using var db = await Seeded();
        var asOf = new FinancialFactRepository(db).KnownOn(new DateOnly(2025, 6, 30));

        var facts = await asOf.GetConsolidatedByIssuerId(Issuer).ToListAsync();

        Assert.Equal([100m], facts.Select(f => f.Value));
    }

    [Fact]
    public async Task WithoutADayEveryFilingIsRead()
    {
        await using var db = await Seeded();

        var facts = await new FinancialFactRepository(db)
            .GetConsolidatedByIssuerId(Issuer)
            .ToListAsync();

        Assert.Equal(3, facts.Count);
    }

    // The statement readers' repository keeps its own source and gains the same limit.
    [Fact]
    public async Task TheStatementRepositoryCopyKeepsItsKindAndTheLimit()
    {
        await using var db = await Seeded();
        var asOf = new StatementFactRepository(db).KnownOn(new DateOnly(2026, 2, 19));

        Assert.IsType<StatementFactRepository>(asOf);
        Assert.Equal(3, await asOf.GetByIssuerId(Issuer).CountAsync());
        Assert.Equal(
            1,
            await asOf.KnownOn(new DateOnly(2025, 2, 20)).GetByIssuerId(Issuer).CountAsync()
        );
    }

    // The copy leaves the repository it came from reading every filing.
    [Fact]
    public async Task TheOriginalRepositoryIsUnchanged()
    {
        await using var db = await Seeded();
        var all = new FinancialFactRepository(db);
        _ = all.KnownOn(new DateOnly(2025, 6, 30));

        Assert.Equal(3, await all.GetByIssuerId(Issuer).CountAsync());
    }

    [Fact]
    public async Task KnownOn_PreservesCatalogReferenceOnBothRepositories()
    {
        await using var db = await Seeded();
        using var catalog = new FinancialConceptCatalog(_ =>
            Task.FromResult<IReadOnlyList<ConceptKey>>([])
        );

        var factAsOf = new FinancialFactRepository(db, catalog).KnownOn(new DateOnly(2025, 6, 30));
        var statementAsOf = new StatementFactRepository(db, catalog).KnownOn(
            new DateOnly(2025, 6, 30)
        );

        Assert.Same(catalog, factAsOf.Catalog);
        Assert.Same(catalog, statementAsOf.Catalog);
    }

    private static async Task<EquiblesFinancialDbContext> Seeded()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
                new FinancialFactsModuleConfiguration(),
                new IgnoreVectors(),
            }
        );
        db.AddRange(
            Fact(new DateOnly(2024, 12, 31), 100m, new DateOnly(2025, 2, 20)),
            Fact(new DateOnly(2024, 12, 31), 104m, new DateOnly(2026, 2, 19)),
            Fact(new DateOnly(2025, 12, 31), 120m, new DateOnly(2026, 2, 19))
        );
        await db.SaveChangesAsync();
        return db;
    }

    private static FinancialFact Fact(DateOnly end, decimal value, DateOnly filed) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = Revenue,
            Unit = "USD",
            DimensionsKey = "",
            PeriodStart = end.AddYears(-1).AddDays(1),
            PeriodEnd = end,
            Value = value,
            FiledDate = filed,
            Form = DocumentType.TenK,
            AccessionNumber = $"acc-{filed:yyyyMMdd}",
        };

    private sealed class IgnoreVectors : IFinancialModule
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Ignore<Chunk>();
            builder.Ignore<Embedding>();
        }
    }
}
