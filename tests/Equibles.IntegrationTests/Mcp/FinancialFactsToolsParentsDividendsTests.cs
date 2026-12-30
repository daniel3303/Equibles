using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Dividends paid read the parent's part of a total only where the filing's own parts add up to it, and read the same
/// figure in the fact series, the comparison and the statement. Every figure is one a filing states.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsParentsDividendsTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Total = "DividendsPaidClassifiedAsFinancingActivities";
    private const string Parent =
        "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities";
    private const string Minorities =
        "DividendsPaidToNoncontrollingInterestsClassifiedAsFinancingActivities";

    // 2025 reports, in millions of the filer's currency, all shown here as dollars: Vinci's parts add up to its total within rounding, Equinor tags
    // a part with nothing to add it to, and Petrobras states no total.
    public static TheoryData<string, decimal?, decimal?, decimal?, string> Filers =>
        new()
        {
            { "DG", 3_469m, 2_665m, 805m, "$2,665,000,000" },
            { "EQNR", 4_791m, 269m, null, "$4,791,000,000" },
            { "PBR", null, 8_114m, 40m, "$8,114,000,000" },
        };

    [Theory]
    [MemberData(nameof(Filers))]
    public async Task EveryReader_ShowsTheSameDividendsPaid(
        string ticker,
        decimal? total,
        decimal? parent,
        decimal? minorities,
        string expected
    )
    {
        var issuer = Issuer(ticker);
        foreach (
            var (tag, millions) in new[]
            {
                (Total, total),
                (Parent, parent),
                (Minorities, minorities),
            }
        )
        {
            if (millions is { } value)
                Add(issuer, tag, value, new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        }
        await DbContext.SaveChangesAsync();

        (await Facts().GetFinancialFact(ticker, "dividends-paid")).Should().Contain(expected);
        (await Facts().CompareFinancialFact(ticker, "dividends-paid", 2025))
            .Should()
            .Contain(expected);
        (
            await Statement()
                .GetFinancialStatement(ticker, statement: "cashflow", year: 2025, period: "FY")
        )
            .Should()
            .Contain($"| Dividends Paid | {expected} |");
    }

    // Ecopetrol's 2021, in billions of COP: the year's parts add up to its total, but its half-year and nine months state
    // only totals. A parent's year beside them would leave a fourth quarter of 696 less 1,424.
    [Fact]
    public async Task GetFinancialFact_InterimTotalsWithoutParts_KeepsTheWholeYearOnTheTotal()
    {
        var issuer = Issuer("EC");
        var start = new DateOnly(2021, 1, 1);
        Add(issuer, Total, 2_771_287m, start, new DateOnly(2021, 12, 31));
        Add(issuer, Parent, 696_387m, start, new DateOnly(2021, 12, 31));
        Add(issuer, Minorities, 2_074_900m, start, new DateOnly(2021, 12, 31));
        Add(issuer, Total, 1_150_541m, start, new DateOnly(2021, 6, 30));
        Add(issuer, Total, 1_424_456m, start, new DateOnly(2021, 9, 30));
        await DbContext.SaveChangesAsync();

        var facts = await Facts().GetFinancialFact("EC", "dividends-paid");

        facts.Should().Contain("$2,771,287,000,000").And.NotContain("$696,387,000,000");
    }

    // A report translates its newest year into a second currency, and states the split in one of the two alone. Each
    // currency is judged on its own figures, and the filer's own, which its earlier year is stated in, still reads.
    [Theory]
    [InlineData("EUR", "80,000,000", "110,000,000")]
    [InlineData("USD", "110,000,000", "80,000,000")]
    public async Task EveryReader_TheSplitInOneCurrency_ReadsTheFilersOwn(
        string own,
        string expected,
        string other
    )
    {
        var issuer = Issuer("TWO");
        var (start, end) = (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        Add(issuer, Total, 100m, start, end, unit: "EUR");
        Add(issuer, Parent, 80m, start, end, unit: "EUR");
        Add(issuer, Minorities, 20m, start, end, unit: "EUR");
        Add(issuer, Total, 110m, start, end, unit: "USD");
        Add(issuer, Total, 90m, start.AddYears(-1), end.AddYears(-1), unit: own, filed: end);
        // A filing states most of its rows in its own currency, which is how a reader of one period knows it.
        foreach (var flow in new[] { "Operating", "Investing", "Financing" })
            Add(issuer, $"CashFlowsFromUsedIn{flow}Activities", 400m, start, end, unit: own);
        await DbContext.SaveChangesAsync();

        foreach (var answer in await Answers("TWO"))
            answer.Should().Contain(expected).And.NotContain(other);
    }

    // The later report states a parent's line with nothing to add it to, or restates the whole split.
    [Theory]
    [InlineData(null, 10, null, "$80,000,000", "$10,000,000")]
    [InlineData(102, 81, 21, "$81,000,000", "$80,000,000")]
    public async Task EveryReader_ALaterReportsParentLine_NeedsItsOwnReconciliation(
        int? total,
        int parent,
        int? minorities,
        string expected,
        string other
    )
    {
        var issuer = Issuer("LATE");
        var (start, end) = (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        Add(issuer, Total, 100m, start, end);
        Add(issuer, Parent, 80m, start, end);
        Add(issuer, Minorities, 20m, start, end);
        var later = end.AddYears(1);
        foreach (
            var (tag, millions) in new[]
            {
                (Total, total),
                (Parent, parent),
                (Minorities, minorities),
            }
        )
        {
            if (millions is { } value)
                Add(issuer, tag, value, start, end, filed: later);
        }
        await DbContext.SaveChangesAsync();

        foreach (var answer in await Answers("LATE"))
            answer.Should().Contain(expected).And.NotContain(other);
    }

    // A filing that says nothing of its rounding, with no minorities' dividends to explain the difference.
    [Fact]
    public async Task EveryReader_AZeroForTheMinoritiesAndNoStatedPrecision_KeepsTheTotal()
    {
        var issuer = Issuer("ZERO");
        var (start, end) = (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        Add(issuer, Total, 0.425m, start, end, decimals: null);
        Add(issuer, Parent, 0.025m, start, end, decimals: null);
        Add(issuer, Minorities, 0m, start, end, decimals: null);
        await DbContext.SaveChangesAsync();

        foreach (var answer in await Answers("ZERO"))
            answer.Should().Contain("$425,000").And.NotContain("$25,000");
    }

    private async Task<string[]> Answers(string ticker) =>
        [
            await Facts().GetFinancialFact(ticker, "dividends-paid"),
            await Facts().CompareFinancialFact(ticker, "dividends-paid", 2025),
            await Statement()
                .GetFinancialStatement(ticker, statement: "cashflow", year: 2025, period: "FY"),
        ];

    private FinancialFactsTools Facts() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    private FinancialStatementTools Statement() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private EquityIssuer Issuer(string ticker)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        return issuer;
    }

    private void Add(
        EquityIssuer issuer,
        string tag,
        decimal millions,
        DateOnly start,
        DateOnly end,
        string unit = "USD",
        DateOnly? filed = null,
        int? decimals = -6
    )
    {
        var concept =
            DbContext.Set<FinancialConcept>().Local.FirstOrDefault(c => c.Tag == tag)
            ?? DbContext
                .Set<FinancialConcept>()
                .Add(
                    new FinancialConcept
                    {
                        Id = Guid.NewGuid(),
                        Taxonomy = FactTaxonomy.IfrsFull,
                        Tag = tag,
                        Label = tag,
                    }
                )
                .Entity;
        var annual = end.Month == 12;
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = millions * 1_000_000m,
                    Decimals = decimals,
                    FiscalYear = end.Year,
                    FiscalPeriod =
                        annual ? SecFiscalPeriod.FullYear
                        : end.Month == 6 ? SecFiscalPeriod.Q2
                        : SecFiscalPeriod.Q3,
                    Form = annual ? DocumentType.TwentyF : DocumentType.SixK,
                    FiledDate = (filed ?? end).AddDays(80),
                    AccessionNumber = $"{issuer.Id.ToString()[..10]}-{filed ?? end:yyMMdd}",
                    DimensionsKey = "",
                }
            );
    }
}
