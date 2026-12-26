using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The IFRS period-end count on the fact tools, against Postgres: it answers shares outstanding for a company that
/// states no other count, and never for one that counts its shares on its cover page, whose notes use the tag for its
/// options or one class. The second company's figures are a Brazilian 20-F's: 1,344 million shares, and 931,000 under
/// the note tag.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsToolsIfrsShareCountTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly YearEnd = new(2021, 12, 31);

    public FinancialFactsToolsIfrsShareCountTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    [Fact]
    public async Task GetFinancialFact_OnlyTheIfrsCount_AnswersIt()
    {
        await Seed();

        var result = await Sut().GetFinancialFact("ONLY", "shares-outstanding");

        result.Should().Contain("93,540,000");
    }

    // The note count is on another date than the cover count, so priority alone would list it as a date of its own.
    [Fact]
    public async Task GetFinancialFact_CoverCountStated_NeverAnswersTheNoteCount()
    {
        await Seed();

        var result = await Sut().GetFinancialFact("COVER", "shares-outstanding");

        result.Should().Contain("1,344,000,000").And.NotContain("931,000");
    }

    // The cover count sits outside the year compared; the company's whole history still refuses the note count.
    [Fact]
    public async Task CompareFinancialFact_OneOfEach_ComparesOnlyTheCountThatAnswers()
    {
        await Seed();

        var result = await Sut()
            .CompareFinancialFact(
                ["ONLY", "COVER"],
                "shares-outstanding",
                fiscalYear: 2021,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("93,540,000").And.NotContain("931,000");
    }

    private async Task Seed()
    {
        var note = Concept(FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding");
        var cover = Concept(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding");
        var only = Stock("ONLY", "0000000001");
        var covered = Stock("COVER", "0000000002");
        DbContext.AddRange(
            note,
            cover,
            only,
            covered,
            Count(only, note, YearEnd, 93_540_000m),
            Count(covered, note, YearEnd, 931_000m),
            Count(covered, cover, YearEnd.AddYears(1), 1_344_000_000m)
        );
        await DbContext.SaveChangesAsync();
    }

    private static EquityIssuer Stock(string ticker, string cik) =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Inc.",
            Cik: cik
        );

    private static FinancialConcept Concept(FactTaxonomy taxonomy, string tag) =>
        new()
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };

    private static FinancialFact Count(
        EquityIssuer stock,
        FinancialConcept concept,
        DateOnly date,
        decimal value
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = date,
            PeriodEnd = date,
            Value = value,
            FiscalYear = date.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = date.AddDays(100),
            AccessionNumber = $"{stock.Id:N}"[..10] + $"-{date.Year % 100:00}-000001",
        };
}
