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

[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsToolsIfrsReadTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly YearEnd = new(2021, 12, 31);

    public FinancialFactsToolsIfrsReadTests(ParadeDbFixture fixture)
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
    public async Task GetFinancialFact_OnlyAnAmbiguousCount_ReportsNoShareData()
    {
        await Seed();

        var result = await Sut().GetFinancialFact("ONLY", "shares-outstanding");

        result.Should().Contain("No 'shares-outstanding' data");
    }

    // A Brazilian 20-F reports 1,344 million on the cover and 931,000 in a note.
    // Different dates make the note a separate point if the alias admits it.
    [Fact]
    public async Task GetFinancialFact_CoverCountStated_KeepsOnlyTheCoverCount()
    {
        await Seed();

        var result = await Sut().GetFinancialFact("COVER", "shares-outstanding");

        result.Should().Contain("1,344,000,000").And.NotContain("931,000");
    }

    [Fact]
    public async Task CompareFinancialFact_OnlyOneBalanceSheetCount_ComparesThatCountAlone()
    {
        await Seed();

        var result = await Sut()
            .CompareFinancialFact(
                ["ONLY", "SHEET"],
                "shares-outstanding",
                fiscalYear: 2021,
                fiscalPeriod: "FY"
            );

        result.Should().Contain("14,061,261").And.NotContain("93,540,000");
    }

    [Fact]
    public async Task CurrentInvestments_AnswersTheFactAndComparison_LeavesTheBalanceSheetAlone()
    {
        await Seed();
        var statements = new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

        var history = await Sut().GetFinancialFact("ONLY", "short-term-investments");
        var comparison = await Sut()
            .CompareFinancialFact(
                ["ONLY", "SHEET"],
                "short-term-investments",
                fiscalYear: 2021,
                fiscalPeriod: "FY"
            );
        var sheet = await statements.GetFinancialStatement(
            "ONLY",
            "balance",
            year: 2021,
            period: "FY"
        );

        history.Should().Contain("6,770,000,000");
        comparison.Should().Contain("6,770,000,000").And.Contain("365,946,000");
        sheet.Should().Contain("1,460,042,000,000").And.NotContain("6,770,000,000");
    }

    private async Task Seed()
    {
        var note = Concept(FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding");
        var cover = Concept(FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding");
        var shares = Concept(FactTaxonomy.UsGaap, "CommonStockSharesOutstanding");
        var investments = Concept(FactTaxonomy.IfrsFull, "CurrentInvestments");
        var securities = Concept(FactTaxonomy.UsGaap, "MarketableSecuritiesCurrent");
        var total = Concept(FactTaxonomy.IfrsFull, "EquityAndLiabilities");
        var only = Stock("ONLY", "0000000001");
        var covered = Stock("COVER", "0000000002");
        var sheet = Stock("SHEET", "0000000003");
        DbContext.AddRange(
            note,
            cover,
            shares,
            investments,
            securities,
            total,
            only,
            covered,
            sheet,
            Balance(only, note, YearEnd, 93_540_000m, "shares"),
            Balance(covered, note, YearEnd, 931_000m, "shares"),
            Balance(covered, cover, YearEnd.AddYears(1), 1_344_000_000m, "shares"),
            Balance(sheet, shares, YearEnd, 14_061_261m, "shares"),
            Balance(only, investments, YearEnd, 6_770_000_000m, "USD"),
            Balance(only, total, YearEnd, 1_460_042_000_000m, "USD"),
            Balance(sheet, securities, YearEnd, 365_946_000m, "USD")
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

    private static FinancialFact Balance(
        EquityIssuer stock,
        FinancialConcept concept,
        DateOnly date,
        decimal value,
        string unit
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = unit,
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
