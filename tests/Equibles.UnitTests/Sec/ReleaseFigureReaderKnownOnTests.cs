using Equibles.CommonStocks.Data;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

public class ReleaseFigureReaderKnownOnTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    [Fact]
    public void ForAlias_SameNamedExtensionInAnEarningsRelease_CannotSupplyIssuedShares()
    {
        var count = Concept(FactTaxonomy.Custom, "edinet:SingleClassOrdinarySharesIssued");
        var revenue = Concept(FactTaxonomy.UsGaap, "Revenues");
        var filed = new DateOnly(2026, 1, 28);
        ReleaseStatementFigure[] figures =
        [
            Figure(count, "shares", 12_810_089m, filed),
            Figure(revenue, "USD", 1_000m, filed),
        ];

        Assert.Equal(1_000m, Assert.Single(ReleaseFigureReader.ForAlias(figures, "revenue")).Value);
        Assert.Empty(ReleaseFigureReader.ForAlias(figures, "shares-issued"));
    }

    // A release corrected by a later one still reads as it was out on the day asked for.
    [Fact]
    public async Task ARelease_CorrectedLater_ReadsAsItWasOut()
    {
        await using var db = Context();
        var revenue = Concept(FactTaxonomy.UsGaap, "Revenues");
        db.AddRange(
            revenue,
            Figure(revenue, "USD", 1_000m, new DateOnly(2026, 1, 28)),
            Figure(revenue, "USD", 1_010m, new DateOnly(2026, 2, 10))
        );
        await db.SaveChangesAsync();

        var asOf = await Load(db, new DateOnly(2026, 2, 1));
        var today = await Load(db, null);

        Assert.Equal([1_000m], asOf.Select(figure => figure.Value));
        Assert.Equal([1_010m], today.Select(figure => figure.Value));
    }

    // A split after the day asked for had not happened yet, so the release's per-share figure stands.
    [Fact]
    public async Task APerShareFigure_SplitAfterTheDay_IsKept()
    {
        await using var db = Context();
        var eps = Concept(FactTaxonomy.UsGaap, "EarningsPerShareDiluted");
        db.AddRange(
            eps,
            Figure(eps, "USD/shares", 5.98m, new DateOnly(2024, 5, 22)),
            new StockSplit
            {
                EquityIssuerId = Issuer,
                PriceSeriesTicker = "NVDA",
                EffectiveDate = new DateOnly(2024, 6, 10),
                Numerator = 10,
                Denominator = 1,
            }
        );
        await db.SaveChangesAsync();

        Assert.Single(await Load(db, new DateOnly(2024, 5, 25)));
        Assert.Empty(await Load(db, null));
    }

    private static Task<List<ReleaseStatementFigure>> Load(
        EquiblesFinancialDbContext db,
        DateOnly? knownOn
    ) =>
        ReleaseFigureReader.Load(
            new ReleaseStatementFigureRepository(db),
            new FinancialFactRepository(db),
            new StockSplitRepository(db),
            Issuer,
            default,
            knownOn
        );

    private static FinancialConcept Concept(FactTaxonomy taxonomy, string tag) =>
        new() { Taxonomy = taxonomy, Tag = tag };

    private static ReleaseStatementFigure Figure(
        FinancialConcept concept,
        string unit,
        decimal value,
        DateOnly filed
    ) =>
        new()
        {
            ReleaseStatementReadId = Guid.NewGuid(),
            EquityIssuerId = Issuer,
            FinancialConcept = concept,
            FinancialConceptId = concept.Id,
            DocumentId = Guid.NewGuid(),
            FiledDate = filed,
            Unit = unit,
            PeriodStart = new DateOnly(2025, 10, 1),
            PeriodEnd = new DateOnly(2025, 12, 31),
            Value = value,
            FiscalYear = 2025,
            FiscalPeriod = SecFiscalPeriod.Q4,
            SourceLine = 1,
            SourceLabel = "Line",
        };

    private static EquiblesFinancialDbContext Context() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
                new FinancialFactsModuleConfiguration(),
                new IgnoreVectors(),
            }
        );

    private sealed class IgnoreVectors : IFinancialModule
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Ignore<Chunk>();
            builder.Ignore<Embedding>();
        }
    }
}
