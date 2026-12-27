using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A half-year reporter's series shows its halves beside its years, from HSBC's and KE Holdings' recorded filings.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsHalfYearTests : ParadeDbMcpTestBase
{
    private static readonly DocumentType National = new("NationalReport", "National report");

    public FinancialFactsToolsHalfYearTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut(InterimReportForms forms = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            interimReportForms: forms
        );

    [Fact]
    public async Task GetFinancialFact_ReportedHalfYears_ShowBesideTheYears()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut().GetFinancialFact("HSBC", "revenue");

        result
            .Should()
            .Contain("| 2026-01-01 | 2026-06-30 | 2026 | H1 | $37,742,000,000 | USD | 6-K |")
            .And.Contain(
                "| 2025-07-01 | 2025-12-31 | 2025 | H2 | $34,152,000,000 (derived) | USD |"
            )
            .And.Contain("| 2025-01-01 | 2025-12-31 | 2025 | FY | $68,274,000,000 | USD | 20-F |")
            .And.Contain("| 2025-01-01 | 2025-06-30 | 2025 | H1 | $34,122,000,000 | USD | 6-K |")
            .And.Contain("(derived): a second half no filing on record states")
            .And.NotContain("(derived): a quarter")
            .And.NotContain("| Q2 |");
    }

    [Fact]
    public async Task GetFinancialFact_OneHalfAsked_ShowsThatHalfOfEveryYear()
    {
        await SeedRecorded("HSBC", "HSBC");

        var secondHalves = await Sut().GetFinancialFact("HSBC", "net-income", fiscalPeriod: "H2");

        secondHalves
            .Should()
            .Contain("| 2025-07-01 | 2025-12-31 | 2025 | H2 | $10,690,000,000 | USD | 6-K |")
            .And.Contain("| 2024 | H2 | $7,334,000,000 |")
            .And.NotContain("| H1 |")
            .And.NotContain("| FY | $")
            .And.NotContain("(derived)");
    }

    // A form filter asks for filed figures.
    [Fact]
    public async Task GetFinancialFact_OneFormAsked_WorksOutNoHalf()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut().GetFinancialFact("HSBC", "revenue", form: "6-K");

        result
            .Should()
            .Contain("| 2025 | H1 | $34,122,000,000 |")
            .And.NotContain("| H2 |")
            .And.NotContain("| FY | $");
    }

    // KE Holdings states six months of cash flow beside quarters of its results: a running total, not a half-year.
    [Theory]
    [InlineData("operating-cash-flow")]
    [InlineData("revenue")]
    public async Task GetFinancialFact_QuarterlyReporter_ShowsNoHalfYear(string concept)
    {
        await SeedRecorded("KE Holdings", "BEKE");

        var result = await Sut().GetFinancialFact("BEKE", concept);

        result.Should().NotContain("| H1 |").And.NotContain("| H2 |");
    }

    // A balance is dated, not spanned: the first half's is the one at its end, the second half's the year-end one.
    [Theory]
    [InlineData("H1", "| 2026-06-30 | 2026-06-30 | 2026 | H1 | $3,438,161,000,000 |")]
    [InlineData("H2", "| 2025-12-31 | 2025-12-31 | 2025 | H2 | $3,233,034,000,000 |")]
    public async Task GetFinancialFact_BalanceOfAHalf_IsTheOneAtItsEnd(string half, string row)
    {
        var hsbc = await SeedRecorded("HSBC", "HSBC");
        var assets = Ifrs("Assets");
        DbContext.Add(assets);
        Add(hsbc, assets, "2025-12-31", "2025-12-31", 3_233_034_000_000m, DocumentType.TwentyF);
        Add(hsbc, assets, "2026-06-30", "2026-06-30", 3_438_161_000_000m, DocumentType.SixK);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialFact("HSBC", "total-assets", fiscalPeriod: half);

        result.Should().Contain(row);
        result.Split('\n').Count(line => line.Contains($"| {half} |")).Should().Be(1);
    }

    // A host that collects a national regulator's half-year reports names their form. Such a report states a half-year
    // by its nature, so it needs no figure of the year before beside it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetFinancialFact_NationalReport_IsAHalfYearWhereTheHostNamesItsForm(
        bool named
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "NATL",
            Name: "National Filer PLC",
            Cik: "0000000781"
        );
        var revenue = Ifrs("Revenue");
        DbContext.Add(issuer);
        DbContext.Add(revenue);
        Add(issuer, revenue, "2025-01-01", "2025-12-31", 1_000_000m, DocumentType.TwentyF);
        Add(issuer, revenue, "2026-01-01", "2026-06-30", 540_000m, National);
        await DbContext.SaveChangesAsync();

        var result = await Sut(named ? new InterimReportForms(National) : null)
            .GetFinancialFact("NATL", "revenue");

        result.Contains("| 2026-01-01 | 2026-06-30 | 2026 | H1 | $540,000 |").Should().Be(named);
    }

    private void Add(
        EquityIssuer issuer,
        FinancialConcept concept,
        string start,
        string end,
        decimal value,
        DocumentType form
    )
    {
        var (first, last) = (DateOnly.Parse(start), DateOnly.Parse(end));
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = first == last ? FactPeriodType.Instant : FactPeriodType.Duration,
                PeriodStart = first,
                PeriodEnd = last,
                Value = value,
                FiscalYear = last.Year,
                FiscalPeriod = last.Month == 12 ? SecFiscalPeriod.FullYear : SecFiscalPeriod.Q2,
                Form = form,
                FiledDate = last.AddDays(60),
                AccessionNumber = $"{form.Value}-{end}",
            }
        );
    }

    private async Task<EquityIssuer> SeedRecorded(string company, string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: company,
            Cik: "0000000780"
        );
        var recorded = RecordedHalfYears.Of(company, issuerId: issuer.Id);
        DbContext.Add(issuer);
        DbContext.AddRange(recorded.Concepts);
        DbContext.AddRange(recorded.Facts);
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private static FinancialConcept Ifrs(string tag) =>
        new()
        {
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = tag,
            Label = tag,
        };
}
