using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The IFRS note count answers only for a company that counts its shares nowhere else. The figures are filings' own:
/// a Brazilian 20-F of 1,344 million shares tags 931,000 under it, one that lists two classes counts them on its cover
/// page by class only, and an Indian company states nothing else.
/// </summary>
public class ReportedShareCountFactsTests
{
    private static readonly DateOnly YearEnd = new(2021, 12, 31);

    [Theory]
    [InlineData("")]
    [InlineData("us-gaap:StatementClassOfStockAxis=us-gaap:CommonClassAMember")]
    public async Task Read_CoverPageCountsTheShares_DropsOnlyThatCompanysNoteCount(
        string dimensionsKey
    )
    {
        await using var db = NewDb();
        var note = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "NumberOfSharesOutstanding",
        };
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        EquityIssuer covered = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "COVER",
            Cik: "0000000001"
        );
        EquityIssuer only = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ONLY",
            Cik: "0000000002"
        );
        var stated = Count(only, note, 93_540_000m);
        var noted = Count(covered, note, 931_000m);
        var counted = Count(covered, cover, 1_344_000_000m, dimensionsKey);
        db.AddRange(note, cover, covered, only, stated, noted, counted);
        await db.SaveChangesAsync();

        var read = await ReportedShareCountFacts.Read(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            [stated, noted, counted]
        );

        read.Should().Equal(stated, counted);
    }

    // Two readers fold a stand-in by the alias's chain, so the reported chain must be the stand-in's family too.
    [Fact]
    public void IsFamily_ReportedChain_IsTheStandInsFamilyToo()
    {
        FinancialConceptAliases.TryResolveReported("shares-outstanding", out var reported);
        FinancialConceptAliases.TryResolve("shares-outstanding", out var marketValue);

        ReportedShareCountFacts.IsFamily(reported).Should().BeTrue();
        ReportedShareCountFacts.IsFamily(marketValue).Should().BeFalse();
        AnchoredStandIns.ForAll(reported).Should().Equal(AnchoredStandIns.SharesOutstanding);
        AnchoredStandIns.ForAll(marketValue).Should().Equal(AnchoredStandIns.SharesOutstanding);
    }

    private static FinancialFact Count(
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value,
        string dimensionsKey = ""
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = YearEnd,
            PeriodEnd = YearEnd,
            Value = value,
            FiscalYear = YearEnd.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = YearEnd.AddDays(100),
            AccessionNumber = "0000000001-22-000001",
            DimensionsKey = dimensionsKey,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var context = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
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
