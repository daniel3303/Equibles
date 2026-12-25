using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A bank's revenue reads net interest plus noninterest income when its Revenues tag is a fee
/// slice. Live repro: Zions' FY2026 10-Qs tag Revenues 172M (Q1) and 182M (Q2) beside 662M + 187M
/// and 677M + 460M, so GetFinancialFact revenue returned 182M for a bank with a 1.14B top line.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsBankRevenueTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsBankRevenueTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools FactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext)
        );

    private FinancialConcept Concept(string tag)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void AddQuarter(
        EquityIssuer stock,
        FinancialConcept concept,
        SecFiscalPeriod period,
        decimal millions
    )
    {
        var q1 = period == SecFiscalPeriod.Q1;
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = q1 ? new DateOnly(2026, 1, 1) : new DateOnly(2026, 4, 1),
                    PeriodEnd = q1 ? new DateOnly(2026, 3, 31) : new DateOnly(2026, 6, 30),
                    Value = millions * 1_000_000m,
                    FiscalYear = 2026,
                    FiscalPeriod = period,
                    Form = DocumentType.TenQ,
                    FiledDate = q1 ? new DateOnly(2026, 5, 7) : new DateOnly(2026, 8, 6),
                    AccessionNumber = q1 ? "0000109380-26-000083" : "0000109380-26-000111",
                }
            );
    }

    // One filing's figures in thousands, in the order of the concepts.
    private void AddFiling(
        EquityIssuer stock,
        FinancialConcept[] concepts,
        int year,
        SecFiscalPeriod stamp,
        int firstMonth,
        int lastMonth,
        string filed,
        params int[] thousands
    )
    {
        foreach (var (concept, value) in concepts.Zip(thousands))
            DbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        Id = Guid.NewGuid(),
                        EquityIssuerId = stock.Id,
                        FinancialConceptId = concept.Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(year, firstMonth, 1),
                        PeriodEnd = new DateOnly(year, lastMonth, 1).AddMonths(1).AddDays(-1),
                        Value = value * 1_000m,
                        FiscalYear = year,
                        FiscalPeriod = stamp,
                        Form =
                            stamp == SecFiscalPeriod.FullYear
                                ? DocumentType.TenK
                                : DocumentType.TenQ,
                        FiledDate = DateOnly.Parse(filed),
                        AccessionNumber = $"{stock.Id:N}-{filed}"[^20..],
                    }
                );
    }

    private async Task SeedZions(bool tagsRevenues = true)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ZION",
            Name: "Zions Bancorporation, National Association",
            Cik: "0000109380"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenues = Concept("Revenues");
        var netInterest = Concept("InterestIncomeExpenseNet");
        var noninterest = Concept("NoninterestIncome");
        if (tagsRevenues)
        {
            AddQuarter(stock, revenues, SecFiscalPeriod.Q1, 172m);
            AddQuarter(stock, revenues, SecFiscalPeriod.Q2, 182m);
        }
        AddQuarter(stock, netInterest, SecFiscalPeriod.Q1, 662m);
        AddQuarter(stock, netInterest, SecFiscalPeriod.Q2, 677m);
        AddQuarter(stock, noninterest, SecFiscalPeriod.Q1, 187m);
        AddQuarter(stock, noninterest, SecFiscalPeriod.Q2, 460m);
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialFact_RevenuesIsAFeeSlice_ReturnsTheBankTopLine()
    {
        await SeedZions();

        var result = await FactsSut().GetFinancialFact("ZION", "revenue");

        result
            .Should()
            .Contain("| 2026-04-01 | 2026-06-30 | 2026 | Q2 | $1,137,000,000 | USD | 10-Q |");
        result
            .Should()
            .Contain("| 2026-01-01 | 2026-03-31 | 2026 | Q1 | $849,000,000 | USD | 10-Q |");
        result.Should().NotContain("$182,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_BankWithoutARevenueTag_ReturnsTheBankTopLine()
    {
        await SeedZions(tagsRevenues: false);

        var result = await FactsSut().GetFinancialFact("ZION", "revenue");

        result.Should().Contain("$1,137,000,000");
    }

    [Fact]
    public async Task CompareFinancialFact_RevenuesIsAFeeSlice_ComparesTheBankTopLine()
    {
        await SeedZions();

        var result = await FactsSut()
            .CompareFinancialFact(["ZION"], "revenue", fiscalYear: 2026, fiscalPeriod: "Q2");

        result.Should().Contain("$1,137,000,000");
        result.Should().NotContain("$182,000,000");
    }

    // Only revenue folds, since the fold also drops revenue slices (RevenueSlices): another concept compares the figure
    // its first tag states, as GetFinancialFact reads it, never a sibling tag's beside a zero.
    [Fact]
    public async Task CompareFinancialFact_AnotherConceptsFirstTagIsZero_ComparesTheFirstTag()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CAPX",
            Name: "Capex Example Corp",
            Cik: "0000999001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        AddQuarter(
            stock,
            Concept("PaymentsToAcquirePropertyPlantAndEquipment"),
            SecFiscalPeriod.Q2,
            0m
        );
        AddQuarter(stock, Concept("PaymentsToAcquireProductiveAssets"), SecFiscalPeriod.Q2, 120m);
        await DbContext.SaveChangesAsync();

        var result = await FactsSut()
            .CompareFinancialFact(
                ["CAPX"],
                "capital-expenditures",
                fiscalYear: 2026,
                fiscalPeriod: "Q2"
            );

        result.Should().Contain("CAPX");
        result.Should().NotContain("$120,000,000");
    }

    // Flagstar's fiscal 2019: its contract revenue is one line of its fees, and only the bank sum's own year
    // and quarters give the fourth quarter. The year is as a later report restates it, in round millions.
    [Theory]
    [InlineData("Q1", 266_110)]
    [InlineData("Q3", 260_301)]
    [InlineData("Q4", 259_302)]
    [InlineData("FY", 1_041_000)]
    public async Task GetFinancialStatement_ABanksPeriod_ShowsTheFigureTheFactSeriesShows(
        string period,
        int thousands
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FBC",
            Name: "Flagstar Bancorp",
            Cik: "0001033012"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        FinancialConcept[] concepts =
        [
            Concept("InterestIncomeExpenseNet"),
            Concept("NoninterestIncome"),
            Concept("RevenueFromContractWithCustomerExcludingAssessedTax"),
        ];
        AddFiling(
            stock,
            concepts,
            2019,
            SecFiscalPeriod.Q1,
            1,
            3,
            "2019-05-10",
            241_325,
            24_785,
            7_228
        );
        AddFiling(
            stock,
            concepts,
            2019,
            SecFiscalPeriod.Q2,
            4,
            6,
            "2019-08-09",
            237_690,
            17_597,
            7_487
        );
        AddFiling(
            stock,
            concepts,
            2019,
            SecFiscalPeriod.Q3,
            7,
            9,
            "2019-11-12",
            235_915,
            24_386,
            7_580
        );
        AddFiling(
            stock,
            concepts,
            2019,
            SecFiscalPeriod.FullYear,
            1,
            12,
            "2020-02-28",
            957_400,
            84_230,
            29_297
        );
        AddFiling(
            stock,
            concepts,
            2019,
            SecFiscalPeriod.FullYear,
            1,
            12,
            "2022-02-25",
            957_000,
            84_000,
            29_000
        );
        await DbContext.SaveChangesAsync();
        var shown = $"${thousands:N0},000";

        var series = await FactsSut().GetFinancialFact("FBC", "revenue");
        var statement = await StatementSut()
            .GetFinancialStatement("FBC", statement: "income", year: 2019, period: period);

        series
            .Split('\n')
            .Single(row => row.Contains($"| 2019 | {period} |"))
            .Should()
            .Contain(shown);
        statement
            .Split('\n')
            .Single(line => line.StartsWith("| Revenue |"))
            .Should()
            .Contain($"| {shown} |");
    }

    // Northern Trust's fiscal 2021: the year's own Revenues equals the bank sum, so the series keeps the bank's
    // tags, and its quarters are contract revenue, a part. The statement keeps the sum its own components give,
    // in a quarter the series shows as that part and in the fourth, which the series cannot work out.
    [Theory]
    [InlineData("Q1", "$1,583,400,000 | USD |", "$1,063,700,000")]
    [InlineData("Q4", "$1,667,000,000 | USD | Derived quarter |", null)]
    public async Task GetFinancialStatement_TheSeriesShowsNoBankSum_KeepsItsOwnComponents(
        string period,
        string shown,
        string part
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "NTRS",
            Name: "Northern Trust Corporation",
            Cik: "0000073124"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        FinancialConcept[] concepts =
        [
            Concept("InterestIncomeExpenseNet"),
            Concept("NoninterestIncome"),
            Concept("RevenueFromContractWithCustomerExcludingAssessedTax"),
            Concept("Revenues"),
        ];
        AddFiling(
            stock,
            concepts,
            2021,
            SecFiscalPeriod.Q1,
            1,
            3,
            "2021-04-27",
            340_100,
            1_243_300,
            1_063_700
        );
        AddFiling(
            stock,
            concepts,
            2021,
            SecFiscalPeriod.Q2,
            4,
            6,
            "2021-07-27",
            335_600,
            1_244_700,
            1_075_400
        );
        AddFiling(
            stock,
            concepts,
            2021,
            SecFiscalPeriod.Q3,
            7,
            9,
            "2021-10-26",
            346_400,
            1_287_400,
            1_111_000
        );
        AddFiling(
            stock,
            concepts,
            2021,
            SecFiscalPeriod.FullYear,
            1,
            12,
            "2022-02-28",
            1_382_700,
            5_081_800,
            4_361_100,
            6_464_500
        );
        await DbContext.SaveChangesAsync();

        var series = await FactsSut().GetFinancialFact("NTRS", "revenue");
        var statement = await StatementSut()
            .GetFinancialStatement("NTRS", statement: "income", year: 2021, period: period);

        var row = series.Split('\n').SingleOrDefault(line => line.Contains($"| 2021 | {period} |"));
        if (part == null)
            row.Should().BeNull();
        else
            row.Should().Contain(part);
        statement.Should().Contain($"| Revenue | {shown}");
    }

    // A report that states the parts in rand and, as a convenience, in dollars ties the two sums, and the series
    // settles the tie by name. The statement's other lines are in rand, so its revenue stays in rand.
    [Fact]
    public async Task GetFinancialStatement_TheSeriesReadsAnotherCurrency_KeepsItsOwn()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "RAND",
            Name: "Rand Example Bank",
            Cik: "0000999002"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        FinancialConcept[] parts =
        [
            Concept("InterestIncomeExpenseNet"),
            Concept("NoninterestIncome"),
        ];
        FinancialConcept[] others = [Concept("NetIncomeLoss"), Concept("IncomeTaxExpenseBenefit")];
        AddFiling(
            stock,
            [.. parts, .. others],
            2024,
            SecFiscalPeriod.FullYear,
            1,
            12,
            "2025-03-20",
            600_000,
            300_000,
            200_000,
            50_000
        );
        foreach (var fact in DbContext.Set<FinancialFact>().Local)
            fact.Unit = "ZAR";
        AddFiling(
            stock,
            parts,
            2024,
            SecFiscalPeriod.FullYear,
            1,
            12,
            "2025-03-20",
            32_000,
            16_000
        );
        await DbContext.SaveChangesAsync();

        var series = await FactsSut().GetFinancialFact("RAND", "revenue");
        var statement = await StatementSut()
            .GetFinancialStatement("RAND", statement: "income", year: 2024, period: "FY");

        series.Should().Contain("| 2024 | FY | $48,000,000 | USD |");
        statement
            .Split('\n')
            .Single(line => line.StartsWith("| Revenue |"))
            .Should()
            .Contain("900,000,000 | ZAR |");
    }

    [Fact]
    public async Task GetFinancialStatement_RevenuesIsAFeeSlice_RevenueLineIsTheBankTopLine()
    {
        await SeedZions();
        var report = FactDocumentSeed.Filing(
            DbContext.Set<EquityIssuer>().Local.Single(),
            DocumentType.TenQ,
            "Net interest income 677 million"
        );
        var interest = DbContext.Set<FinancialFact>().Local.Single(f => f.Value == 677_000_000m);
        DbContext.Add(report);
        interest.Document = report;
        await DbContext.SaveChangesAsync();

        var result = await StatementSut()
            .GetFinancialStatement("ZION", statement: "income", year: 2026, period: "Q2");

        result.Should().Contain("| Revenue | $1,137,000,000 | USD | Reported |");
        result.Should().Contain("| Net Interest Income | $677,000,000 |");
        result
            .Split('\n')
            .Single(line => line.StartsWith("| Net Interest Income |"))
            .Should()
            .EndWith($"| {report.Id} |");
        result.Split('\n').Single(line => line.StartsWith("| Revenue |")).Should().EndWith("|  |");
    }
}
