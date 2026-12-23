using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.UnitTests.Sec;

// A cover page may state a count a thousand or a million times too large. A case that names a company holds
// counts it filed; the others are constructed.
public sealed class SharesOutstandingProviderCoverPageScaleTests : IDisposable
{
    private const string IfrsClassAxis = "ifrs-full:ClassesOfShareCapitalAxis";

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly EquityIssuer _issuer = EquityIssuerSeed.Create(
        Ticker: "TST",
        Name: "Issuer",
        Cik: "0001000001"
    );
    private readonly FinancialConcept _cover = new()
    {
        Taxonomy = FactTaxonomy.Dei,
        Tag = "EntityCommonStockSharesOutstanding",
    };
    private readonly FinancialConcept _basic = new()
    {
        Taxonomy = FactTaxonomy.UsGaap,
        Tag = "WeightedAverageNumberOfSharesOutstandingBasic",
    };
    private readonly FinancialConcept _ifrsAverage = new()
    {
        Taxonomy = FactTaxonomy.IfrsFull,
        Tag = "WeightedAverageShares",
    };

    public SharesOutstandingProviderCoverPageScaleTests() =>
        _db.AddRange(_issuer, _cover, _basic, _ifrsAverage);

    public void Dispose() => _db.Dispose();

    // JBS: the 20-F for 2025 states 1,068,508,877 shares in two classes and the same weighted average;
    // both 10-Q covers since state each class a thousand times over.
    [Theory]
    [InlineData(false, 1_070_929_187)]
    [InlineData(true, 1_071_859_412)]
    public async Task GetCurrentSharesOutstanding_ClassCountsInThousandsTooMany_ReadsTheProvenScale(
        bool withNovember,
        long expected
    )
    {
        JbsAnnualReport();
        Average(_ifrsAverage, 1_068_508_877m, "2025-12-31", "2026-03-25", "20-F-2025");
        JbsQuarter(776_086_920_000m, "2026-06-30", "2026-08-10", "10-Q-June");
        if (withNovember)
            JbsQuarter(777_017_145_000m, "2026-09-30", "2026-11-09", "10-Q-September");

        (await Read()).Should().Be(expected);
    }

    // JBS without the weighted average it filed. One earlier cover alone may be the wrong one.
    [Fact]
    public async Task GetCurrentSharesOutstanding_OnlyAnEarlierCoverDisagrees_StatesNoCount()
    {
        JbsAnnualReport();
        JbsQuarter(777_017_145_000m, "2026-09-30", "2026-11-09", "10-Q-September");

        (await Read()).Should().BeNull();
    }

    // Hexcel: two 10-Q covers of 2024 state the count a million times over.
    [Fact]
    public async Task GetCurrentSharesOutstanding_ConsolidatedCountInMillionsTooMany_ReadsTheProvenScale()
    {
        Cover(83_114_360m, "2024-04-19", "2024-04-22", "10-Q-March");
        Cover(81_748_036_000_000m, "2024-07-15", "2024-07-18", "10-Q-June");
        Average(_basic, 82_500_000m, "2024-06-30", "2024-07-18", "10-Q-June");
        Cover(81_002_128_000_000m, "2024-10-18", "2024-10-21", "10-Q-September");
        Average(_basic, 81_500_000m, "2024-09-30", "2024-10-21", "10-Q-September");

        (await Read()).Should().Be(81_002_128);
    }

    // Packaging Corp of America filed the larger size once before too, so the covers leave open which
    // size is the wrong one.
    [Fact]
    public async Task GetCurrentSharesOutstanding_BothSizesFiledBefore_StatesNoCount()
    {
        Cover(89_797_979_000m, "2024-04-30", "2024-05-08", "10-Q-March-2024");
        Cover(89_977_067m, "2025-10-31", "2025-11-06", "10-Q-September");
        Cover(89_213_394_000m, "2026-02-20", "2026-02-26", "10-K-2025");
        Average(_basic, 89_300_000m, "2025-12-31", "2026-02-26", "10-K-2025");

        (await Read()).Should().BeNull();
    }

    // Armata: the cover of one 10-Q states 36,710 shares, a thousand times too few. The counts around it
    // are right, and its weighted averages say so.
    [Fact]
    public async Task GetCurrentSharesOutstanding_EarlierCoverWasTooSmall_KeepsTheCountAsFiled()
    {
        Cover(36_632_775m, "2026-03-18", "2026-03-25", "10-K-2025");
        Cover(36_710m, "2026-05-08", "2026-05-13", "10-Q-March");
        Cover(37_181_979m, "2026-08-06", "2026-08-12", "10-Q-June");
        Average(_basic, 36_747_840m, "2026-06-30", "2026-08-12", "10-Q-June");

        (await Read()).Should().Be(37_181_979);
    }

    // The filing's own weighted average states the larger count, so its shares did multiply.
    [Fact]
    public async Task GetCurrentSharesOutstanding_WeightedAverageHoldsTheLargerCount_KeepsTheCountAsFiled()
    {
        Cover(4_000m, "2026-08-04", "2026-08-10", "10-Q-June");
        Average(_basic, 4_000m, "2026-06-30", "2026-08-10", "10-Q-June");
        Cover(4_010_000m, "2026-11-04", "2026-11-16", "10-Q-September");
        Average(_basic, 4_000_000m, "2026-09-30", "2026-11-16", "10-Q-September");

        (await Read()).Should().Be(4_010_000);
    }

    // A hundred is no scale a statement is presented in, and a reverse split leaves the same gap.
    [Fact]
    public async Task GetCurrentSharesOutstanding_AHundredTimesItsNeighbours_KeepsTheCountAsFiled()
    {
        Cover(9_970_000m, "2025-12-31", "2026-04-02", "20-F-2025");
        Average(_basic, 9_900_000m, "2025-12-31", "2026-04-02", "20-F-2025");
        Cover(997_000_000m, "2026-06-30", "2026-08-10", "10-Q-June");

        (await Read()).Should().Be(997_000_000);
    }

    // A recorded split of a thousand shares for one explains the gap by itself.
    [Fact]
    public async Task GetCurrentSharesOutstanding_ForwardSplitExplainsTheGap_KeepsTheCountAsFiled()
    {
        _db.Add(
            new StockSplit
            {
                EquityIssuerId = _issuer.Id,
                EffectiveDate = new DateOnly(2026, 7, 1),
                Numerator = 1_000m,
                Denominator = 1m,
            }
        );
        Cover(1_000_000m, "2026-05-01", "2026-05-08", "10-Q-March");
        Average(_basic, 1_000_000m, "2026-03-31", "2026-05-08", "10-Q-March");
        Cover(1_001_000_000m, "2026-08-01", "2026-08-08", "10-Q-June");

        (await Read()).Should().Be(1_001_000_000);
    }

    private void JbsAnnualReport()
    {
        ClassCover(
            773_666_610m,
            "A",
            "2025-12-31",
            "2026-03-25",
            "20-F-2025",
            DocumentType.TwentyF
        );
        ClassCover(
            294_842_267m,
            "B",
            "2025-12-31",
            "2026-03-25",
            "20-F-2025",
            DocumentType.TwentyF
        );
    }

    private void JbsQuarter(decimal classA, string asOf, string filed, string accession)
    {
        ClassCover(classA, "A", asOf, filed, accession, DocumentType.TenQ);
        ClassCover(294_842_267_000m, "B", asOf, filed, accession, DocumentType.TenQ);
    }

    private async Task<long?> Read()
    {
        await _db.SaveChangesAsync();
        return await new SharesOutstandingProvider(
            new FinancialFactRepository(_db),
            new FinancialConceptRepository(_db),
            new StockSplitRepository(_db)
        ).GetCurrentSharesOutstanding(_issuer);
    }

    private FinancialFact Cover(decimal shares, string asOf, string filed, string accession) =>
        Add(_cover, shares, asOf, filed, accession, DocumentType.TenQ);

    private void Average(
        FinancialConcept concept,
        decimal shares,
        string asOf,
        string filed,
        string accession
    ) => Add(concept, shares, asOf, filed, accession, DocumentType.TenQ);

    private void ClassCover(
        decimal shares,
        string shareClass,
        string asOf,
        string filed,
        string accession,
        DocumentType form
    ) =>
        Add(_cover, shares, asOf, filed, accession, form).DimensionsKey =
            FinancialDimensionSeed.Key(_db, (IfrsClassAxis, $"jbs:Class{shareClass}Member"));

    private FinancialFact Add(
        FinancialConcept concept,
        decimal shares,
        string asOf,
        string filed,
        string accession,
        DocumentType form
    )
    {
        var end = DateOnly.Parse(asOf);
        var fact = new FinancialFact
        {
            EquityIssuerId = _issuer.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = end,
            PeriodEnd = end,
            Value = shares,
            FiscalYear = end.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = form,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
            DimensionsKey = "",
        };
        _db.Add(fact);
        return fact;
    }

    private static EquiblesFinancialDbContext NewDb()
    {
        var context = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        context.Database.EnsureCreated();
        return context;
    }
}
