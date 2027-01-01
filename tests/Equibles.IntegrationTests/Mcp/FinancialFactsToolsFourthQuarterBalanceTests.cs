using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The year-end balance of a company that reports quarters answers for its fourth quarter. The cash figures, their
/// dates and accessions are Alexandria Real Estate's filed ones; of the flows only the spans are, which is all a
/// balance's quarter is read from.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsFourthQuarterBalanceTests : ParadeDbMcpTestBase
{
    private const string ThirdQuarterReport = "0001035443-25-000198";
    private const string AnnualReport = "0001035443-26-000013";
    private const string LaterQuarterReport = "0001035443-26-000076";

    private const string CostcoThirdQuarterReport = "0000909832-19-000013";
    private const string CostcoAnnualReport = "0000909832-19-000019";

    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    public FinancialFactsToolsFourthQuarterBalanceTests(ParadeDbFixture fixture)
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

    [Theory]
    [InlineData(false, null, "10-Q | 2026-10-26 | " + LaterQuarterReport)]
    [InlineData(true, null, "10-K | 2026-01-26 | " + AnnualReport)]
    [InlineData(false, "10-K", "10-K | 2026-01-26 | " + AnnualReport)]
    [InlineData(true, "10-Q", "10-Q | 2026-10-26 | " + LaterQuarterReport)]
    public async Task GetFinancialFact_FourthQuarterBalance_IsTheYearEndOneAsFiled(
        bool asOriginallyReported,
        string form,
        string source
    )
    {
        await SeedAlexandria();

        var result = await Sut()
            .GetFinancialFact(
                "ARE",
                "cash",
                form: form,
                asOriginallyReported: asOriginallyReported,
                fiscalPeriod: "Q4"
            );

        Rows(result)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain($"| 2025-12-31 | 2025-12-31 | 2025 | Q4 | $549,062,000 | USD | {source} |");
    }

    [Fact]
    public async Task GetFinancialFact_BalanceWithoutAPeriodFilter_KeepsOneRowPerDate()
    {
        await SeedAlexandria();

        var rows = Rows(await Sut().GetFinancialFact("ARE", "cash"));

        rows.Should().HaveCount(2);
        rows[0].Should().Contain("| 2025-12-31 | 2025 | FY | $549,062,000 |");
        rows[1].Should().Contain("| 2025-09-30 | 2025 | Q3 | $579,474,000 |");
    }

    [Theory]
    [InlineData("2025-12-31", null, 1)]
    [InlineData(null, "2025-12-30", 0)]
    public async Task GetFinancialFact_FourthQuarterBalance_KeepsTheDateFilters(
        string from,
        string to,
        int expected
    )
    {
        await SeedAlexandria();

        var result = await Sut()
            .GetFinancialFact("ARE", "cash", fromDate: from, toDate: to, fiscalPeriod: "Q4");

        Rows(result).Should().HaveCount(expected);
    }

    // A balance filed as the quarter's own wins at the close, and one of another day never stands for it.
    [Theory]
    [InlineData("2025-12-31", "$111,000,000")]
    [InlineData("2025-12-15", "$549,062,000")]
    public async Task FourthQuarterBalance_BesideOneStampedAsTheQuarter_IsTheOneAtTheClose(
        string date,
        string value
    )
    {
        var issuer = await SeedAlexandria();
        AddStampedQuarter(issuer, date);
        await DbContext.SaveChangesAsync();

        var history = Rows(await Sut().GetFinancialFact("ARE", "cash", fiscalPeriod: "Q4"));
        var comparison = Rows(
            await Sut().CompareFinancialFact(["ARE"], "cash", 2025, "Q4"),
            "| ARE"
        );

        history
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain($"| 2025-12-31 | 2025 | Q4 | {value} |");
        comparison.Should().ContainSingle().Which.Should().Contain(value).And.Contain("2025-12-31");
    }

    [Fact]
    public async Task GetFinancialFact_BalanceStampedAsTheQuarterOnAnotherDay_StaysInTheFullHistory()
    {
        var issuer = await SeedAlexandria();
        AddStampedQuarter(issuer, "2025-12-15");
        await DbContext.SaveChangesAsync();

        var rows = Rows(await Sut().GetFinancialFact("ARE", "cash"));

        rows.Should().HaveCount(3);
        rows[0].Should().Contain("| 2025-12-31 | 2025 | FY | $549,062,000 |");
        rows[1].Should().Contain("| 2025-12-15 | 2025 | Q4 | $111,000,000 |");
    }

    // Without a proven close, what is stamped as the quarter is all there is to show.
    [Theory]
    [InlineData("2025-12-31")]
    [InlineData("2025-12-15")]
    public async Task FourthQuarterBalance_WithoutAProvenClose_IsTheOneStampedAsTheQuarter(
        string date
    )
    {
        var issuer = AddIssuer("YEAR");
        AddYear(issuer, "2025-01-01", "2025-12-31", 2025);
        AddCash(issuer, "2025-12-31", 2025, 77_000_000m);
        AddStampedQuarter(issuer, date);
        await DbContext.SaveChangesAsync();

        var history = Rows(await Sut().GetFinancialFact("YEAR", "cash", fiscalPeriod: "Q4"));
        var comparison = Rows(
            await Sut().CompareFinancialFact(["YEAR"], "cash", 2025, "Q4"),
            "| YEAR"
        );

        history
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain($"| {date} | 2025 | Q4 | $111,000,000 |");
        comparison
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("$111,000,000")
            .And.Contain(date);
    }

    // Costco's 10-K stamps both of its balance dates as the quarter of its own year. The comparative, or a date after
    // the close, is no year-end balance even where the year's own one is missing.
    [Theory]
    [InlineData("2018-09-02")]
    [InlineData("2019-09-29")]
    public async Task FourthQuarterBalance_StampedOnlyOnAnotherDayOfAProvenYear_IsNotShown(
        string date
    )
    {
        var issuer = SeedCostcoYear();
        AddCostcoCash(issuer, date, 6_055_000_000m);
        await DbContext.SaveChangesAsync();

        var quarter = await Sut().GetFinancialFact("COST", "cash", fiscalPeriod: "Q4");
        var filed = await Sut()
            .GetFinancialFact("COST", "cash", asOriginallyReported: true, fiscalPeriod: "Q4");
        var fiscal = await Sut().CompareFinancialFact(["COST"], "cash", 2019, "Q4");
        var calendar = await Sut()
            .CompareFinancialFact(["COST"], "cash", 2019, "Q4", basis: "calendar");
        var history = Rows(await Sut().GetFinancialFact("COST", "cash"));

        Rows(quarter).Should().BeEmpty();
        Rows(filed).Should().BeEmpty();
        fiscal.Should().Contain("COST (no data)").And.NotContain("$6,055,000,000");
        calendar.Should().NotContain("$6,055,000,000");
        history
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain($"| {date} | 2019 | Q4 | $6,055,000,000 |");
    }

    [Fact]
    public async Task FourthQuarterBalance_BesideAComparativeStampedAlike_IsTheOneAtTheClose()
    {
        var issuer = SeedCostcoYear();
        AddCostcoCash(issuer, "2018-09-02", 6_055_000_000m);
        AddCostcoCash(issuer, "2019-09-01", 8_384_000_000m);
        await DbContext.SaveChangesAsync();

        var quarter = Rows(await Sut().GetFinancialFact("COST", "cash", fiscalPeriod: "Q4"));
        var comparison = await Sut().CompareFinancialFact(["COST"], "cash", 2019, "Q4");
        var history = Rows(await Sut().GetFinancialFact("COST", "cash"));

        quarter
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("| 2019-09-01 | 2019 | Q4 | $8,384,000,000 |");
        comparison.Should().Contain("$8,384,000,000").And.NotContain("$6,055,000,000");
        history.Should().HaveCount(2);
    }

    // An amendment alone on record can carry the year before under its own year's stamp.
    [Fact]
    public async Task FourthQuarterBalance_OfAnotherYearRestamped_IsNotShown()
    {
        var issuer = AddIssuer("LATE");
        AddYear(issuer, "2024-01-01", "2024-12-31", 2025).Form = DocumentType.TenKa;
        AddCash(issuer, "2024-12-31", 2025, 66_000_000m).Form = DocumentType.TenKa;
        AddQuarter(issuer, "2024-07-01", "2024-09-30", 2024, SecFiscalPeriod.Q3);
        await DbContext.SaveChangesAsync();

        var history = await Sut().GetFinancialFact("LATE", "cash", fiscalPeriod: "Q4");
        var comparison = await Sut().CompareFinancialFact(["LATE"], "cash", 2025, "Q4");

        Rows(history).Should().BeEmpty();
        comparison.Should().Contain("LATE (no data)");
    }

    // A count the cover dates after the year is stamped with the year too, and is no year-end balance. The split
    // restates the quarter's count as it does the year's.
    [Fact]
    public async Task GetFinancialFact_FourthQuarterShareCount_IsTheYearEndOneOnTheSameSplitBasis()
    {
        var issuer = await SeedAlexandria();
        var counts = new[] { ("2025-12-31", 170_000_000m), ("2026-01-09", 171_000_000m) };
        foreach (var (date, count) in counts)
        {
            var fact = Add(
                issuer,
                "CommonStockSharesOutstanding",
                date,
                date,
                2025,
                SecFiscalPeriod.FullYear
            );
            fact.Unit = "shares";
            fact.Value = count;
        }
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = UsEquityDirectory.MainLine(issuer).Id,
                PriceSeriesTicker = "ARE",
                EffectiveDate = new DateOnly(2026, 6, 1),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await DbContext.SaveChangesAsync();

        var years = Rows(await Sut().GetFinancialFact("ARE", "shares-outstanding"));
        var quarters = Rows(
            await Sut().GetFinancialFact("ARE", "shares-outstanding", fiscalPeriod: "Q4")
        );

        var yearEnd = years.Single(row => row.Contains("| 2025-12-31 | 2025 | FY |"));
        yearEnd.Should().Contain("340,000,000");
        quarters.Should().Equal(yearEnd.Replace("| FY |", "| Q4 |"));
    }

    [Fact]
    public async Task CompareFinancialFact_FourthQuarterBalance_ReadsTheYearEndOfQuarterlyReportersOnly()
    {
        await SeedAlexandria();
        // A 52/53-week filer whose only quarter on record follows the year.
        var weeks = AddIssuer("AAPL");
        AddYear(weeks, "2024-09-29", "2025-09-27", 2025);
        AddQuarter(weeks, "2025-09-28", "2025-12-27", 2026, SecFiscalPeriod.Q1);
        AddCash(weeks, "2025-09-27", 2025, 35_000_000m);
        var annualOnly = AddIssuer("YEAR");
        AddYear(annualOnly, "2025-01-01", "2025-12-31", 2025);
        AddCash(annualOnly, "2025-12-31", 2025, 77_000_000m);
        await DbContext.SaveChangesAsync();

        string[] tickers = ["ARE", "AAPL", "YEAR"];
        var quarter = await Sut().CompareFinancialFact(tickers, "cash", 2025, "Q4");
        var year = await Sut().CompareFinancialFact(tickers, "cash", 2025);

        quarter
            .Should()
            .Contain("$549,062,000")
            .And.Contain("$35,000,000")
            .And.Contain("YEAR (no data)")
            .And.NotContain("$77,000,000");
        quarter.Should().Contain("2025-12-31").And.Contain("2025-09-27");
        year.Should().Contain("$549,062,000").And.Contain("$35,000,000").And.Contain("$77,000,000");
    }

    private static List<string> Rows(string table, string start = "| 20") =>
        table.Split('\n').Where(line => line.StartsWith(start, StringComparison.Ordinal)).ToList();

    private void AddStampedQuarter(EquityIssuer issuer, string date) =>
        Add(
            issuer,
            "CashAndCashEquivalentsAtCarryingValue",
            date,
            date,
            2025,
            SecFiscalPeriod.Q4
        ).Value = 111_000_000m;

    private EquityIssuer SeedCostcoYear()
    {
        var issuer = AddIssuer("COST");
        var year = AddYear(issuer, "2018-09-03", "2019-09-01", 2019);
        year.Value = 3_659_000_000m;
        Filed(year, DocumentType.TenK, "2019-10-11", CostcoAnnualReport);
        var third = AddQuarter(issuer, "2019-02-18", "2019-05-12", 2019, SecFiscalPeriod.Q3);
        third.Value = 906_000_000m;
        Filed(third, DocumentType.TenQ, "2019-06-06", CostcoThirdQuarterReport);
        return issuer;
    }

    private void AddCostcoCash(EquityIssuer issuer, string date, decimal value)
    {
        var fact = Add(
            issuer,
            "CashAndCashEquivalentsAtCarryingValue",
            date,
            date,
            2019,
            SecFiscalPeriod.Q4
        );
        fact.Value = value;
        Filed(fact, DocumentType.TenK, "2019-10-11", CostcoAnnualReport);
    }

    private async Task<EquityIssuer> SeedAlexandria()
    {
        var issuer = AddIssuer("ARE");
        Filed(
            AddQuarter(issuer, "2025-07-01", "2025-09-30", 2025, SecFiscalPeriod.Q3),
            DocumentType.TenQ,
            "2025-10-27",
            ThirdQuarterReport
        );
        Filed(
            AddYear(issuer, "2025-01-01", "2025-12-31", 2025),
            DocumentType.TenK,
            "2026-01-26",
            AnnualReport
        );
        const string cash = "CashAndCashEquivalentsAtCarryingValue";
        var third = Add(issuer, cash, "2025-09-30", "2025-09-30", 2025, SecFiscalPeriod.Q3);
        third.Value = 579_474_000m;
        Filed(third, DocumentType.TenQ, "2025-10-27", ThirdQuarterReport);
        Filed(
            AddCash(issuer, "2025-12-31", 2025, 549_062_000m),
            DocumentType.TenK,
            "2026-01-26",
            AnnualReport
        );
        Filed(
            AddCash(issuer, "2025-12-31", 2025, 549_062_000m),
            DocumentType.TenQ,
            "2026-10-26",
            LaterQuarterReport
        );
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private EquityIssuer AddIssuer(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: ticker
        );
        DbContext.Add(issuer);
        return issuer;
    }

    private FinancialFact AddYear(EquityIssuer issuer, string start, string end, int year) =>
        Add(issuer, "NetIncomeLoss", start, end, year, SecFiscalPeriod.FullYear);

    private FinancialFact AddQuarter(
        EquityIssuer issuer,
        string start,
        string end,
        int year,
        SecFiscalPeriod period
    )
    {
        var fact = Add(issuer, "NetIncomeLoss", start, end, year, period);
        fact.Form = DocumentType.TenQ;
        return fact;
    }

    private FinancialFact AddCash(EquityIssuer issuer, string date, int year, decimal value)
    {
        var fact = Add(
            issuer,
            "CashAndCashEquivalentsAtCarryingValue",
            date,
            date,
            year,
            SecFiscalPeriod.FullYear
        );
        fact.Value = value;
        return fact;
    }

    private static void Filed(FinancialFact fact, DocumentType form, string filed, string accession)
    {
        fact.Form = form;
        fact.FiledDate = DateOnly.Parse(filed);
        fact.AccessionNumber = accession;
    }

    private FinancialFact Add(
        EquityIssuer issuer,
        string tag,
        string start,
        string end,
        int year,
        SecFiscalPeriod period
    )
    {
        if (!_concepts.TryGetValue(tag, out var concept))
        {
            _concepts[tag] = concept = new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            };
            DbContext.Add(concept);
        }
        var (first, last) = (DateOnly.Parse(start), DateOnly.Parse(end));
        var fact = new FinancialFact
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = concept.Id,
            Unit = "USD",
            PeriodType = first == last ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = first,
            PeriodEnd = last,
            Value = 1_000_000m,
            FiscalYear = year,
            FiscalPeriod = period,
            Form = DocumentType.TenK,
            FiledDate = last.AddDays(30),
            AccessionNumber = Guid.NewGuid().ToString("N"),
        };
        DbContext.Add(fact);
        return fact;
    }
}
