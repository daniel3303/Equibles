using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;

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

    private FinancialFactsTools FactsSut(
        AsFirstFiledRevenueQuarterOptIn option = null,
        StatementFactRepository facts = null
    ) =>
        new(
            facts ?? new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            asFirstFiledRevenueOptIn: option,
            statedRevenueRepository: option == null
                ? null
                : new ReleaseStatedRevenueRepository(DbContext)
        );

    private FinancialStatementTools StatementSut(AsFirstFiledRevenueQuarterOptIn option = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext),
            asFirstFiledRevenueOptIn: option,
            statedRevenueRepository: option == null
                ? null
                : new ReleaseStatedRevenueRepository(DbContext)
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
    [Fact]
    public async Task GetFinancialStatement_ABanksFourthQuarter_ShowsTheFigureTheFactSeriesShows()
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
        const string shown = "$259,302,000";

        var series = await FactsSut().GetFinancialFact("FBC", "revenue");
        var statement = await StatementSut()
            .GetFinancialStatement("FBC", statement: "income", year: 2019, period: "Q4");

        series.Split('\n').Single(row => row.Contains("| 2019 | Q4 |")).Should().Contain(shown);
        statement
            .Split('\n')
            .Single(line => line.StartsWith("| Revenue |"))
            .Should()
            .Contain($"| {shown} |");
    }

    // Northern Trust's fiscal 2021: the year's own Revenues equals the bank sum and keeps the bank's tag, while its
    // quarters tag only contract fees. The series and the statement both show the sum the year adds up to.
    [Theory]
    [InlineData("Q1", "$1,583,400,000 | USD |")]
    [InlineData("Q4", "$1,667,000,000 | USD | Derived quarter |")]
    public async Task Tools_OnlyTheYearStatesTheTotal_BothShowTheQuartersSum(
        string period,
        string shown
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

        series
            .Split('\n')
            .Single(line => line.Contains($"| 2021 | {period} |"))
            .Should()
            .Contain($"| {shown.Split(' ')[0]} ");
        series.Should().Contain("$6,464,500,000");
        statement.Should().Contain($"| Revenue | {shown}");
    }

    [Fact]
    public async Task AnnualOnlyRevenue_QuartersSurviveTheFilingAndFollowTheAmendment()
    {
        const string rows = """
            0000000001-15-000001 10-Q 2014-04-28 2014-01-01 2014-03-31 2014 Q1 NII=245700 NONII=794800
            0000000001-15-000002 10-K 2015-02-26 2014-01-01 2014-12-31 2014 FY REV=4331200 NII=1005500 NONII=3325700
            0000000001-15-000003 10-Q/A 2015-03-06 2014-01-01 2014-03-31 2014 Q1 NII=245700 NONII=794900
            """;
        await SeedRecorded("BANK", rows);
        foreach (var day in new[] { "2015-02-25", "2015-02-26", "2015-03-05", "2015-03-06" })
        {
            var value = day == "2015-03-06" ? "$1,040,600,000" : "$1,040,500,000";
            var statement = await StatementSut()
                .GetFinancialStatement("BANK", "income", 2014, "Q1", day);
            statement.Should().Contain($"| Revenue | {value} |");
        }
        var shown = await Series("BANK", 2014);
        shown["FY"].Should().Be("$4,331,200,000");
        shown["Q1"].Should().Be("$1,040,600,000");
        // The amendment restates the quarter; the earliest filing keeps its own amount and date.
        (await FactsSut().GetFinancialFact("BANK", "revenue", asOriginallyReported: true))
            .Should()
            .Contain("| 2014 | Q1 | $1,040,500,000 | USD | 10-Q | 2014-04-28 |");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2014, "Q1"))
            .Should()
            .Contain("$1,040,600,000");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitQuarter_OnlyAfterCorroboration_AllReadersAgree(bool hasRevenueTag)
    {
        await SeedRecorded("BANK", RecordedBankQuarters.SplitQuarter, hasRevenueTag);
        var tools = StatementSut();
        var before = await tools.GetFinancialStatement("BANK", "income", 2011, "Q2", "2013-03-12");
        before.Should().NotContain("| Revenue | $17,283,000 |");
        const string shown = "$17,283,000";
        foreach (var day in new[] { "2013-03-13", "2013-03-14" })
        {
            var statement = await tools.GetFinancialStatement("BANK", "income", 2011, "Q2", day);
            statement.Should().Contain($"| Revenue | {shown} |");
        }

        (await Series("BANK", 2011))["Q2"].Should().Be(shown);
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2011, "Q2"))
            .Should()
            .Contain(shown);
        (await FactsSut().GetFinancialFact("BANK", "revenue", asOriginallyReported: true))
            .Should()
            .NotContain(shown);
    }

    [Theory]
    [InlineData("NII=127554")]
    [InlineData("NONII=14530")]
    public async Task OneBankLineAndAContractFee_NoReaderTreatsTheFeeAsRevenue(string part)
    {
        await SeedRecorded(
            "BANK",
            $"0000000001-22-000001 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 {part} FEE=9758 AFTER=137810 COST=92624"
        );
        (await Series("BANK", 2021)).Should().NotContainKey("Q2");
        (await StatementRevenue("BANK", 2021, "Q2")).Should().BeNull();
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2021, "Q2"))
            .Should()
            .NotContain("$9,758,000");
    }

    // The quarter needs the annual report of 2013-03-13, and the year's fourth needs the quarter.
    [Theory]
    [InlineData("2011 Q2")]
    [InlineData("2012 FY")]
    public async Task SplitQuarter_EveryReaderCarriesTheDayItBecameKnown(string stamp)
    {
        await SeedRecorded(
            "BANK",
            """
            0000000001-11-000010 10-Q 2011-05-09 2011-01-01 2011-03-31 2011 Q1 NII=13500 NONII=3500 NI=2500
            0000000001-11-000012 10-Q 2011-11-08 2011-07-01 2011-09-30 2011 Q3 NII=13900 NONII=3600 NI=2700
            0000000001-12-000001 10-K 2012-03-12 2011-01-01 2011-12-31 2011 FY NII=55000 NONII=14000 NI=10000

            """
                + RecordedBankQuarters.SplitQuarter.Replace(
                    "10-K 2013-03-13 2011-04-01 2011-06-30 2011 Q2",
                    $"10-K 2013-03-13 2011-04-01 2011-06-30 {stamp}"
                )
        );
        const string source = "| 10-K | 2013-03-13 |";

        using var scope = McpResultCapture.Begin();
        var history = await FactsSut().GetFinancialFact("BANK", "revenue");
        history
            .Should()
            .Contain($"| 2011 | Q2 | $17,283,000 | USD {source} 0000000001-13-000003 |")
            .And.Contain("| 2011 | Q4 | $17,217,000 (derived) | USD |  | 2013-03-13 |");
        scope
            .Get<FinancialFactHistoryCapture>()
            .Rows.Where(row => row.Period is SecFiscalPeriod.Q2 or SecFiscalPeriod.Q4)
            .Select(row => row.Filed)
            .Should()
            .Equal(new DateOnly(2013, 3, 13), new DateOnly(2013, 3, 13));
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2011, "Q2"))
            .Should()
            .Contain("| $17,283,000 |")
            .And.Contain(source);
        (await StatementRevenue("BANK", 2011, "Q2"))
            .Should()
            .Contain("| $17,283,000 |")
            .And.Contain(source);
        (await StatementRevenue("BANK", 2011, "Q4"))
            .Should()
            .Contain("| $17,217,000 |")
            .And.Contain("| 2013-03-13 |");
        foreach (var (period, value) in new[] { ("Q2", "$17,283,000"), ("Q4", "$17,217,000") })
        {
            foreach (var day in new[] { "2012-08-07", "2013-03-12" })
                (await StatementSut().GetFinancialStatement("BANK", "income", 2011, period, day))
                    .Should()
                    .NotContain(value);
            (
                await StatementSut()
                    .GetFinancialStatement("BANK", "income", 2011, period, "2013-03-13")
            )
                .Should()
                .Contain(value);
        }
    }

    // Reports date the year and its quarters a day apart, and another report's exact dates prove the fourth quarter.
    [Theory]
    [InlineData("the year", 2011, "2013-11-26", "$109,237,000")]
    [InlineData("a quarter", 2015, "2018-02-27", "$117,357,000")]
    [InlineData("an early quarter", 2010, "2013-02-22", "$4,668,000,000")]
    public async Task GetFinancialFact_DatesADayApart_ShowsTheFourthAnotherReportProves(
        string misdated,
        int year,
        string filed,
        string shown
    )
    {
        await SeedRecorded(
            "BANK",
            misdated switch
            {
                "the year" => WashingtonFederal2011,
                "a quarter" => RecordedBankQuarters.HomeBancShares,
                _ => RecordedBankQuarters.UsBancorp2010,
            }
        );

        (await FactsSut().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain($"| {year} | Q4 | {shown} (derived) | USD |  | {filed} |");
        (await FactsSut().GetFinancialFact("BANK", "revenue", asOriginallyReported: true))
            .Should()
            .NotContain(shown);
        // A form filter and one tag ask for filed figures.
        foreach (var form in new[] { "10-K", "10-Q" })
            (await FactsSut().GetFinancialFact("BANK", "revenue", form: form))
                .Should()
                .NotContain(shown)
                .And.NotContain("(derived)");
        (await FactsSut().GetFinancialFact("BANK", "us-gaap:NoninterestIncome"))
            .Should()
            .NotContain($"| {year} | Q4 |");
    }

    // Two provisions in the 10-K for 2012 leave the year unproven until the next one.
    [Fact]
    public async Task GetFinancialStatement_DatesADayApart_ShowsTheFourthFromTheDayItIsProven()
    {
        await SeedRecorded("BANK", WashingtonFederal2011);

        foreach (
            var (day, isKnown) in new[]
            {
                ("2011-11-18", true),
                ("2012-11-21", false),
                ("2013-11-25", false),
                ("2013-11-26", true),
            }
        )
            (await StatementSut().GetFinancialStatement("BANK", "income", 2011, "Q4", day))
                .Contains("| Revenue | $109,237,000 |")
                .Should()
                .Be(isKnown, day);
        (await StatementRevenue("BANK", 2011, "Q4")).Should().Contain("| $109,237,000 |");
    }

    private const string WashingtonFederal2011 =
        RecordedBankQuarters.WashingtonFederal
        + "\n"
        + RecordedBankQuarters.WashingtonFederalInterims2011;

    // The annual report stamps the comparative quarter into its own fiscal year, where the compared period does not look.
    [Theory]
    [InlineData("2011 Q2")]
    [InlineData("2012 FY")]
    public async Task SplitQuarter_WhateverStampTheLaterReportCarries_AllReadersShowIt(string stamp)
    {
        await SeedRecorded(
            "BANK",
            RecordedBankQuarters.SplitQuarter.Replace(
                "10-K 2013-03-13 2011-04-01 2011-06-30 2011 Q2",
                $"10-K 2013-03-13 2011-04-01 2011-06-30 {stamp}"
            )
        );

        (await Series("BANK", 2011))["Q2"].Should().Be("$17,283,000");
        (await StatementRevenue("BANK", 2011, "Q2")).Should().Contain("| $17,283,000 |");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2011, "Q2"))
            .Should()
            .Contain("| $17,283,000 |");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitQuarter_ComparativeAndCurrentQuartersKeepTheirOwnPeriodsAndDates(
        bool earlierAnnualDisclosure
    )
    {
        await SeedRecorded(
            "BANK",
            earlierAnnualDisclosure
                ? RecordedBankQuarters.SplitQuarterWithEarlierAnnualDisclosure()
                : RecordedBankQuarters.SplitQuarterWithCurrent("2012 Q2")
        );

        var history = await FactsSut().GetFinancialFact("BANK", "revenue");
        history
            .Should()
            .Contain(
                "| 2011-04-01 | 2011-06-30 | 2011 | Q2 | $17,283,000 | USD | 10-K | 2013-03-13 | 0000000001-13-000003 |"
            )
            .And.Contain(
                "| 2012-04-01 | 2012-06-30 | 2012 | Q2 | $18,000,000 | USD | 10-Q | 2012-08-07 | 0000000001-12-000002 |"
            );
        foreach (
            var (year, value, form, filed) in new[]
            {
                (2011, "$17,283,000", "10-K", "2013-03-13"),
                (2012, "$18,000,000", "10-Q", "2012-08-07"),
            }
        )
        {
            (await StatementRevenue("BANK", year, "Q2"))
                .Should()
                .Contain($"| {value} |")
                .And.Contain($"| {year}-04-01 | {year}-06-30 | {form} | {filed} |");
            (await FactsSut().CompareFinancialFact(["BANK"], "revenue", year, "Q2"))
                .Should()
                .Contain($"| {value} |")
                .And.Contain($"| {year}-06-30 | {form} | {filed} |");
        }

        var statements = StatementSut();
        (await statements.GetFinancialStatement("BANK", "income", 2011, "Q2", "2013-03-12"))
            .Should()
            .NotContain("$17,283,000");
        (await statements.GetFinancialStatement("BANK", "income", 2011, "Q2", "2013-03-13"))
            .Should()
            .Contain("$17,283,000");
        (await statements.GetFinancialStatement("BANK", "income", 2012, "Q2", "2012-08-07"))
            .Should()
            .Contain("$18,000,000");
    }

    // A quarter two reports prove belongs to the series, so beside a year on another basis no reader shows it.
    [Theory]
    [InlineData("2011 Q2")]
    [InlineData("2012 FY")]
    public async Task SplitQuarter_BesideAYearOnAnotherBasis_AllReadersAgree(string stamp)
    {
        await SeedRecorded(
            "BANK",
            "0000000001-12-000001 10-K 2012-03-12 2011-01-01 2011-12-31 2011 FY REV=90000\n"
                + RecordedBankQuarters.SplitQuarter.Replace(
                    "10-K 2013-03-13 2011-04-01 2011-06-30 2011 Q2",
                    $"10-K 2013-03-13 2011-04-01 2011-06-30 {stamp}"
                )
        );

        (await Series("BANK", 2011)).Keys.Should().Equal("FY");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2011, "Q2"))
            .Should()
            .NotContain("$17,283,000");
        (await StatementSut().GetFinancialStatement("BANK", "income", 2011, "Q2"))
            .Should()
            .NotContain("$17,283,000");
    }

    // The first report tags the fee alone. The later one repeats it beside the lines that show it is a part.
    [Fact]
    public async Task AnEarlierFilingTagsTheFeeAlone_NoReaderFallsBackToIt()
    {
        await SeedRecorded(
            "BANK",
            """
            0000000001-21-000001 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 FEE=9758
            0000000001-22-000001 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 FEE=9758 AFTER=137810 COST=92624
            """
        );

        foreach (var original in new[] { false, true })
            (await FactsSut().GetFinancialFact("BANK", "revenue", asOriginallyReported: original))
                .Should()
                .NotContain("$9,758,000")
                .And.Contain("No revenue is shown for FY2021 Q2");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2021, "Q2"))
            .Should()
            .NotContain("$9,758,000");
        ((await StatementRevenue("BANK", 2021, "Q2")) ?? "").Should().NotContain("$");
    }

    [Fact]
    public async Task OnlyAWithheldFeeOnAnotherForm_TheAnswerDoesNotDenyIt()
    {
        await SeedRecorded(
            "BANK",
            "0000946673-22-000012 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 FEE=9758 AFTER=137810 COST=92624"
        );

        (await FactsSut().GetFinancialFact("BANK", "revenue", form: "10-K"))
            .Should()
            .NotContain("tag no 'revenue'")
            .And.Contain(
                "No revenue is shown for FY2021 Q2: the filing's tagged figure does not cover total bank revenue"
            );
    }

    // Banner's 10-Q of 2022-08-04 tags a contract fee as revenue in both quarters and never tags its noninterest income.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAFeeIsTagged_EveryAnswerSaysWhyNoRevenueIsShown(bool otherQuarterShown)
    {
        const string fees = """
            0000946673-22-000012 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 FEE=9758 AFTER=137810 COST=92624
            0000946673-22-000012 10-Q 2022-08-04 2022-04-01 2022-06-30 2022 Q2 NII=129011 FEE=11000 AFTER=124477 COST=92053
            """;
        // A constructed quarter with both lines, so the answer has a table.
        const string pair =
            "\n0000000001-23-000001 10-Q 2023-05-04 2023-01-01 2023-03-31 2023 Q1 NII=150000 NONII=20000 AFTER=149000 COST=94000";
        await SeedRecorded("BANK", otherQuarterShown ? fees + pair : fees);

        foreach (var original in new[] { false, true })
        {
            var all = await FactsSut()
                .GetFinancialFact("BANK", "revenue", asOriginallyReported: original);
            var one = await FactsSut()
                .GetFinancialFact(
                    "BANK",
                    "revenue",
                    fromDate: "2021-04-01",
                    toDate: "2021-12-31",
                    fiscalPeriod: "Q2",
                    asOriginallyReported: original
                );

            all.Should()
                .Contain(
                    "No revenue is shown for FY2022 Q2, FY2021 Q2: the filings' tagged figures do not cover total bank revenue"
                );
            one.Should()
                .Contain("No supported 'revenue' total is on record for BANK")
                .And.Contain(
                    "No revenue is shown for FY2021 Q2: the filing's tagged figure does not cover total bank revenue"
                );
            foreach (var answer in new[] { all, one })
                answer
                    .Should()
                    .NotContain("tag no 'revenue'")
                    .And.NotContain("ingested")
                    .And.NotContain("data found")
                    .And.NotContain("$9,758,000")
                    .And.NotContain("$11,000,000");
            if (otherQuarterShown)
                all.Should().Contain("| 2023 | Q1 | $170,000,000 |");
        }

        (await StatementSut().GetFinancialStatement("BANK", "income", 2022, "Q2"))
            .Should()
            .Contain("Revenue is left out although the filing tags some")
            .And.NotContain("| Revenue |");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2022, "Q2"))
            .Should()
            .Contain("BANK (the tagged figure does not cover total revenue)")
            .And.NotContain("(no data)");
    }

    // Northern Trust's structured data begins with its 2009 reports, which repeat the quarters of 2008 beside their own.
    // Its report on the first quarter of 2014 is on record itself.
    [Fact]
    public async Task OriginalReading_RecordedFilings_SaysWhichReportStatesEachQuarter()
    {
        await SeedRecorded(
            "BANK",
            """
            0001193125-09-162276 10-Q/A 2009-08-03 2008-04-01 2008-06-30 2008 Q2 NII=236100 NONII=845300
            0001193125-09-218667 10-Q 2009-10-30 2008-07-01 2008-09-30 2008 Q3 NII=253400 NONII=672800
            0001193125-14-163062 10-Q 2014-04-28 2014-01-01 2014-03-31 2014 Q1 NII=245700 NONII=794800
            """
        );
        await SeedFilings(
            ("0001193125-09-162276", DocumentType.TenQa, "2009-06-30"),
            ("0001193125-09-218667", DocumentType.TenQ, "2009-09-30"),
            ("0001193125-14-163062", DocumentType.TenQ, "2014-03-31")
        );

        using var scope = McpResultCapture.Begin();
        var original = await DocumentedFactsSut()
            .GetFinancialFact("BANK", "revenue", asOriginallyReported: true);

        original
            .Should()
            .Contain("— earliest available filings:")
            .And.Contain(
                "| 2008 | Q2 | $1,081,400,000 | USD | 10-Q/A | 2009-08-03 | 0001193125-09-162276 | later report (period ended 2009-06-30) |"
            )
            .And.Contain(
                "| 2008 | Q3 | $926,200,000 | USD | 10-Q | 2009-10-30 | 0001193125-09-218667 | later report (period ended 2009-09-30) |"
            )
            .And.Contain(
                "| 2014 | Q1 | $1,040,500,000 | USD | 10-Q | 2014-04-28 | 0001193125-14-163062 | own period |"
            )
            .And.Contain("'later report' covers a later period and repeats this one");
        scope
            .Get<FinancialFactHistoryCapture>()
            .Rows.Select(row => row.SourceReport)
            .Should()
            .Equal(
                new SourceReport(SourceReportKind.OwnPeriod, new DateOnly(2014, 3, 31)),
                new SourceReport(SourceReportKind.LaterReport, new DateOnly(2009, 9, 30)),
                new SourceReport(SourceReportKind.LaterReport, new DateOnly(2009, 6, 30))
            );
        (await DocumentedFactsSut().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("$1,081,400,000")
            .And.NotContain("Source Report")
            .And.NotContain("earliest available");
    }

    // Only the period the stored filing says it covers settles which report it is. A late filing date does not.
    [Theory]
    [InlineData("10-Q", "2014-04-28", "2014-03-31", "own period")]
    [InlineData("10-Q", "2016-04-28", "2014-03-31", "own period")]
    [InlineData("10-Q/A", "2014-05-28", "2014-03-31", "own period, amended")]
    [InlineData("10-Q", "2015-04-28", "2015-03-31", "later report (period ended 2015-03-31)")]
    [InlineData("10-Q", "2015-04-28", null, "earliest available")]
    [InlineData("10-Q", "2014-04-28", "2014-03-29", "earliest available")]
    [InlineData("10-Q", "2014-04-28", "2014-04-02", "earliest available")]
    [InlineData("10-Q", "2015-04-28", "no filing", "earliest available")]
    [InlineData("10-Q", "2015-04-28", "another form", "earliest available")]
    public async Task OriginalReading_FilingPeriod_AloneDecidesTheSourceReport(
        string form,
        string filed,
        string filingPeriod,
        string expected
    )
    {
        const string accession = "0000000001-14-000001";
        await SeedRecorded(
            "BANK",
            $"{accession} {form} {filed} 2014-01-01 2014-03-31 2014 Q1 NII=245700 NONII=794800"
        );
        if (filingPeriod == "another form")
            await SeedFilings((accession, DocumentType.TenK, "2014-03-31"));
        else if (filingPeriod != "no filing")
            await SeedFilings((accession, DocumentType.FromDisplayName(form), filingPeriod));

        var original = await DocumentedFactsSut()
            .GetFinancialFact("BANK", "revenue", asOriginallyReported: true);

        original
            .Should()
            .Contain($"| $1,040,500,000 | USD | {form} | {filed} | {accession} | {expected} |");
        if (expected == "own period")
            original.Should().NotContain("earliest available' means");
        else
            original.Should().Contain("earliest available' means");
    }

    private FinancialFactsTools DocumentedFactsSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(DbContext)
        );

    // Stored filings of the one seeded bank, found by accession; a null period is a filing that states none.
    private async Task SeedFilings(
        params (string Accession, DocumentType Form, string Period)[] filings
    )
    {
        var bank = await DbContext.Set<EquityIssuer>().SingleAsync();
        foreach (var (accession, form, period) in filings)
        {
            var document = FactDocumentSeed.Filing(bank, form, accession);
            document.AccessionNumber = accession;
            document.ReportingForDate = period == null ? default : DateOnly.Parse(period);
            DbContext.Add(document);
        }
        await DbContext.SaveChangesAsync();
    }

    private async Task SeedRecorded(string ticker, string rows, bool hasRevenueTag = true)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Bancorp"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        if (hasRevenueTag)
            Concept("Revenues");
        var concepts = new Dictionary<string, FinancialConcept>();
        foreach (var (tag, fact) in RecordedBankQuarters.Read(rows))
        {
            if (!concepts.TryGetValue(tag, out var concept))
                concepts[tag] = concept =
                    DbContext.Set<FinancialConcept>().Local.SingleOrDefault(c => c.Tag == tag)
                    ?? Concept(tag);
            fact.EquityIssuerId = stock.Id;
            fact.FinancialConceptId = concept.Id;
            DbContext.Set<FinancialFact>().Add(fact);
        }
        await DbContext.SaveChangesAsync();
        // Without statistics on a freshly filled table the readers' plans can run past the command timeout.
        await DbContext.Database.ExecuteSqlRawAsync("ANALYZE");
    }

    // The one seeded bank's year end: recorded by a source, or filled in from its own annual reports.
    private async Task PlaceYears(bool fromReports)
    {
        var bank = DbContext.Set<EquityIssuer>().Local.Single();
        bank.FiscalYearEndMonth = 12;
        bank.FiscalYearEndDay = 31;
        bank.FiscalYearLabelOffset = 0;
        if (fromReports)
            bank.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();
    }

    // The rows of one fiscal year, by the period and the figure each shows.
    private async Task<Dictionary<string, string>> Series(string ticker, int year) =>
        (await FactsSut().GetFinancialFact(ticker, "revenue", maxResults: 200))
            .Split('\n')
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length > 5 && cells[3] == year.ToString())
            .ToDictionary(cells => cells[4], cells => cells[5].Split(' ')[0]);

    private async Task<string> StatementRevenue(string ticker, int year, string period) =>
        (await StatementSut().GetFinancialStatement(ticker, "income", year, period))
            .Split('\n')
            .SingleOrDefault(line => line.StartsWith("| Revenue |"));

    // A later report repeats one part in coarser figures (F.N.B.) or a thousand apart (S&T, Wilson Bank). The report
    // that states both parts still gives the quarter. A restatement beyond rounding leaves it empty.
    [Theory]
    [InlineData(
        2017,
        "Q1",
        "$227,868,000",
        """
            0001193125-17-162835 10-Q 2017-05-08 2017-01-01 2017-03-31 2017 Q1 NII=172752 NONII=55116 IE=21941
            0000037808-18-000005 10-K 2018-02-28 2017-01-01 2017-03-31 2017 Q1 NII=172752 IE=21941
            0000037808-18-000012 10-Q 2018-05-10 2017-01-01 2017-03-31 2017 Q1 NII=172752 NONII=55116 IE=21941
            0000037808-19-000005 10-K 2019-02-26 2017-01-01 2017-03-31 2017 Q1 NII=173000 IE=22000
            """
    )]
    [InlineData(
        2014,
        "Q1",
        "$47,007,000",
        """
            0000719220-14-000005 10-Q 2014-05-07 2014-01-01 2014-03-31 2014 Q1 NII=35591 NONII=11416 IE=3074
            0000719220-15-000003 10-K 2015-02-23 2014-01-01 2014-03-31 2014 Q1 NONII=11415 IE=3074
            0000719220-15-000007 10-Q 2015-05-06 2014-01-01 2014-03-31 2014 Q1 NII=35591 NONII=11416 IE=3074
            0000719220-16-000019 10-K 2016-02-23 2014-01-01 2014-03-31 2014 Q1 NONII=11415 IE=3074
            """
    )]
    [InlineData(
        2021,
        "Q3",
        "$40,226,000",
        """
            0001437749-21-025885 10-Q 2021-11-09 2021-07-01 2021-09-30 2021 Q3 NII=31133 NONII=9348 IE=2586
            0001437749-22-006238 10-K 2022-03-15 2021-07-01 2021-09-30 2021 Q3 NII=31133 IE=2586
            0001437749-22-026485 10-Q 2022-11-09 2021-07-01 2021-09-30 2021 Q3 NII=30878 NONII=9348 IE=2841
            0001437749-23-005518 10-K 2023-03-06 2021-07-01 2021-09-30 2021 Q3 NII=30879 IE=2840
            """
    )]
    [InlineData(
        2020,
        "Q1",
        null,
        """
            0001437749-20-009959 10-Q 2020-05-08 2020-01-01 2020-03-31 2020 Q1 NII=25093 NONII=6435 IE=4994
            0001437749-21-011239 10-Q 2021-05-07 2020-01-01 2020-03-31 2020 Q1 NII=25093 NONII=6435 IE=4994
            0001437749-23-005518 10-K 2023-03-06 2020-01-01 2020-03-31 2020 Q1 NII=24891 IE=5196
            """
    )]
    public async Task Tools_ALaterReportRepeatsOnePart_OnlyARestatementEmptiesTheQuarter(
        int year,
        string period,
        string shown,
        string rows
    )
    {
        await SeedRecorded("BANK", rows);

        var series = await Series("BANK", year);
        var compared = await FactsSut().CompareFinancialFact(["BANK"], "revenue", year, period);
        var statement = await StatementRevenue("BANK", year, period);

        if (shown == null)
        {
            series.Should().BeEmpty();
            compared.Should().NotContain("$31,");
            (statement ?? "").Should().NotContain("$");
            return;
        }
        series.Should().ContainKey(period).WhoseValue.Should().Be(shown);
        compared.Should().Contain(shown);
        statement.Should().Contain($"| {shown} | USD | Reported |").And.Contain("| 10-Q |");
    }

    // Washington Federal's 10-Q of 2011-08-09 restates the quarter's net interest income to 167,371 and its nine
    // months with it; the 10-K repeats 99,285. The nine months less the half-year must not give the quarter back.
    [Fact]
    public async Task GetFinancialFact_AContradictedQuarter_IsNotWorkedOutFromTheFiguresAroundIt()
    {
        await SeedRecorded(
            "WAFD",
            """
            0001193125-11-028730 10-Q 2011-02-09 2009-10-01 2009-12-31 2010 Q1 NII=97765 NONII=24238
            0000936528-11-000005 10-Q 2011-05-10 2010-01-01 2010-03-31 2010 Q2 NII=97040 NONII=91054
            0000936528-11-000005 10-Q 2011-05-10 2009-10-01 2010-03-31 2010 Q2 NII=194806 NONII=115291
            0001193125-10-179911 10-Q 2010-08-06 2010-04-01 2010-06-30 2010 Q3 NII=99285 NONII=5154
            0000936528-11-000016 10-Q 2011-08-09 2010-04-01 2010-06-30 2010 Q3 NII=167371 NONII=5154
            0001200836-11-000020 10-K 2011-11-18 2010-04-01 2010-06-30 2010 Q3 NII=99285
            0001193125-10-179911 10-Q 2010-08-06 2009-10-01 2010-06-30 2010 Q3 NII=294091 NONII=120445
            0000936528-11-000016 10-Q 2011-08-09 2009-10-01 2010-06-30 2010 Q3 NII=498076 NONII=120445
            """
        );

        (await Series("WAFD", 2010)).Keys.Should().BeEquivalentTo("Q1", "Q2");
    }

    // The later filing contradicts Q3. Both the older column under that label and the nine months less
    // the half-year could fill its place. The only report on 2022 also gives 2021's Q4 under 2022.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetFinancialFact_BankWithAContradictedQuarter_OnlyPromotesSupportedFourthQuarters(
        bool yearsFromReports
    )
    {
        await SeedRecorded(
            "BANK",
            """
            0000000009-20-000001 10-Q 2020-08-06 2020-01-01 2020-06-30 2020 Q2 NII=170000 NONII=30000
            0000000009-20-000002 10-Q 2020-11-06 2019-07-01 2019-09-30 2020 Q3 NII=70000 NONII=15000
            0000000009-20-000002 10-Q 2020-11-06 2020-07-01 2020-09-30 2020 Q3 NII=80000 NONII=20000
            0000000009-20-000002 10-Q 2020-11-06 2020-01-01 2020-09-30 2020 Q3 NII=250000 NONII=50000
            0000000009-21-000001 10-K 2021-03-15 2020-07-01 2020-09-30 2020 Q3 NII=74000
            0000000009-23-000001 10-K 2023-03-06 2021-01-01 2021-12-31 2021 FY NII=320000 NONII=80000
            0000000009-23-000001 10-K 2023-03-06 2021-10-01 2021-12-31 2022 FY NII=85000 NONII=25000
            0000000009-23-000001 10-K 2023-03-06 2022-01-01 2022-12-31 2022 FY NII=380000 NONII=90000
            0000000009-23-000001 10-K 2023-03-06 2022-10-01 2022-12-31 2022 FY NII=95000 NONII=30000
            """
        );
        await PlaceYears(yearsFromReports);

        var tools = FactsSut();
        var history = await tools.GetFinancialFact("BANK", "revenue");
        var annual = await tools.GetFinancialFact("BANK", "revenue", form: "10-K");
        var original = await tools.GetFinancialFact("BANK", "revenue", asOriginallyReported: true);

        history.Should().NotContain("| 2020 | Q3 |");
        original.Should().Contain("| 2020 | Q3 | $100,000,000");
        foreach (var reading in new[] { history, annual, original })
        {
            reading.Should().Contain("| 2022 | Q4 | $125,000,000");
            if (yearsFromReports)
                reading.Should().NotContain("| 2021 | Q4 |");
            else
                reading.Should().Contain("| 2021 | Q4 | $110,000,000");
        }
    }

    // Only the report on 2022 states 2021, beside a third quarter the next year's filing labels as its own. At a company
    // whose years come from its reports, the year less its three quarters then shows in no reader. The profit, under
    // 2021 throughout, dates the statement.
    [Theory]
    [InlineData(true, "2022 Q3", false)]
    [InlineData(false, "2022 Q3", true)]
    [InlineData(true, "2021 Q3", true)]
    public async Task BankYearKnownOnlyAsAComparative_FourthQuarterNeedsTheYearsOwnLabels(
        bool yearsFromReports,
        string thirdQuarter,
        bool shown
    )
    {
        await SeedRecorded(
            "BANK",
            $"""
            0000000009-21-000001 10-Q 2021-05-07 2021-01-01 2021-03-31 2021 Q1 NII=70000 NONII=15000 NI=20000
            0000000009-21-000002 10-Q 2021-08-06 2021-04-01 2021-06-30 2021 Q2 NII=75000 NONII=20000 NI=21000
            0000000009-21-000003 10-Q 2021-11-05 2021-07-01 2021-09-30 2021 Q3 NI=22000
            0000000009-22-000003 10-Q 2022-11-04 2021-07-01 2021-09-30 {thirdQuarter} NII=80000 NONII=25000
            0000000009-23-000001 10-K 2023-03-06 2021-01-01 2021-12-31 2021 FY NII=310000 NONII=90000 NI=87000
            0000000009-23-000001 10-K 2023-03-06 2022-01-01 2022-12-31 2022 FY NII=380000 NONII=100000
            """
        );
        await PlaceYears(yearsFromReports);
        const string fourth = "$115,000,000";

        var history = await FactsSut().GetFinancialFact("BANK", "revenue");
        var statement = await StatementSut().GetFinancialStatement("BANK", "income", 2021, "Q4");

        history.Should().Contain("| 2021 | FY | $400,000,000 |");
        statement.Should().Contain("| $24,000,000 | USD | Derived quarter |");
        if (shown)
        {
            history.Should().Contain($"| 2021 | Q4 | {fourth} (derived) |");
            statement.Should().Contain($"| Revenue | {fourth} | USD | Derived quarter |");
        }
        else
        {
            history.Should().NotContain("| 2021 | Q4 |");
            statement.Should().NotContain("| Revenue |");
        }
        // A comparison takes filed quarters alone, whatever the history works out.
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2021, "Q4"))
            .Should()
            .NotContain(fourth);
    }

    [Theory]
    [InlineData("shown", false)]
    [InlineData("shown", true)]
    [InlineData("contradicted", false)]
    [InlineData("contradicted", true)]
    [InlineData("displaced", false)]
    [InlineData("displaced", true)]
    public async Task ComparativeBankQuarter_CannotReturnAsASmallerRevenueRemainder(
        string shape,
        bool yearsFromReports
    )
    {
        await SeedComparativePartialRevenue(shape, yearsFromReports);
        var issuer = DbContext.Set<EquityIssuer>().Local.Single();
        issuer.FiscalYearsFromReports.Should().Be(yearsFromReports);
        var revenue = DbContext
            .Set<FinancialFact>()
            .Local.Where(fact => fact.FinancialConceptId == ConceptId("Revenues"))
            .ToList();
        var priority = new Dictionary<Guid, int> { [ConceptId("Revenues")] = 0 };
        var aliases = new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
        {
            [ConceptId("Revenues")] = new(FactTaxonomy.UsGaap, "Revenues"),
        };
        // Prove the fallback independently of the statement reader's qualifying bank evidence.
        var fallback = DerivedFourthQuarter
            .Append(revenue, rejectNegative: true)
            .Should()
            .ContainSingle(row => row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.Q4)
            .Which;
        fallback.Value.Should().Be(1_200_000m);
        fallback.WorkedOutFrom.Should().HaveCount(4);

        var bank = await BankTopLineFacts.Load(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            issuer.Id
        );
        var (facts, ranks, withheld) = bank.Read(revenue, priority, aliases, RevenueTotals.None);
        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        bool ComparativeQ3(FinancialFact row) =>
            row.FinancialConceptId == BankTopLine.ConceptId
            && row.PeriodStart == new DateOnly(2021, 7, 1)
            && row.PeriodEnd == new DateOnly(2021, 9, 30)
            && row.FiscalYear == 2022
            && row.FiscalPeriod == SecFiscalPeriod.Q3;
        var picked = FlowFactRows.Pick(facts, ranks, false, null, yearsFromReports);
        if (shape == "contradicted")
        {
            picked.Where(ComparativeQ3).Should().BeEmpty();
            withheld.Quarters(facts).Where(ComparativeQ3).Should().ContainSingle();
            var year = facts.Single(row =>
                row.FinancialConceptId == BankTopLine.ConceptId
                && row.FiscalYear == 2021
                && row.FiscalPeriod == SecFiscalPeriod.FullYear
            );
            withheld
                .HasContradictedQuarter(
                    year.Restamped(2022, SecFiscalPeriod.FullYear),
                    SecFiscalPeriod.Q3,
                    facts
                )
                .Should()
                .BeTrue("the withheld row is a real sum with both bank parts");
        }
        else
        {
            facts.Where(ComparativeQ3).Should().ContainSingle();
            withheld.Quarters(facts).Where(ComparativeQ3).Should().BeEmpty();
            picked.Any(ComparativeQ3).Should().Be(shape == "shown");
        }

        using var assertions = new AssertionScope();
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn(true) })
        {
            var history = await FactsSut(option).GetFinancialFact("BANK", "revenue");
            history.Should().Contain("| 2021 | FY | $400,000,000 |");
            if (!yearsFromReports && shape == "shown")
                history.Should().Contain("| 2021 | Q4 | $115,000,000 (derived) |");
            else
                history.Should().NotContain("| 2021 | Q4 |");

            var statements = StatementSut(option);
            var before = await statements.GetFinancialStatement(
                "BANK",
                "income",
                2021,
                "Q4",
                asOf: "2023-03-05"
            );
            before.Should().NotContain("$1,200,000").And.NotContain("$115,000,000");
            var on = await statements.GetFinancialStatement(
                "BANK",
                "income",
                2021,
                "Q4",
                asOf: "2023-03-06"
            );
            var current = await statements.GetFinancialStatement("BANK", "income", 2021, "Q4");
            foreach (var statement in new[] { on, current })
            {
                statement.Should().Contain("| $24,000,000 | USD | Derived quarter |");
                if (yearsFromReports)
                    statement.Should().NotContain("| Revenue |");
                else if (shape == "shown")
                    statement.Should().Contain("| Revenue | $115,000,000 |");
                else
                    statement.Should().Contain("| Revenue | $1,200,000 |");
            }
        }

        (await FactsSut().GetFinancialFact("BANK", "revenue", asOriginallyReported: true))
            .Should()
            .NotContain("| 2021 | Q4 |");
        (await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2021, "Q4"))
            .Should()
            .NotContain("$115,000,000")
            .And.NotContain("$1,200,000");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("one-part")]
    [InlineData("wrong-year")]
    [InlineData("currency")]
    [InlineData("stub")]
    [InlineData("gap")]
    [InlineData("overlap")]
    public async Task ComparativeBankQuarter_AnUnprovedChainLeavesTheSmallerRevenueRemainder(
        string shape
    )
    {
        await SeedComparativePartialRevenue(shape, yearsFromReports: true);
        var statement = await StatementSut().GetFinancialStatement("BANK", "income", 2021, "Q4");
        statement.Should().Contain("| $24,000,000 | USD | Derived quarter |");
        statement.Should().Contain("| Revenue | $1,200,000 |");
    }

    // The comparative states the third quarter's interest before interest expense, so no bank sum stands for it and
    // nothing proves its small revenue tag whole. The tag then supports no fourth quarter either, whoever places the
    // company's years.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ComparativeBankQuarter_ARefusedQuarterLeavesNoRevenueRemainder(
        bool yearsFromReports
    )
    {
        await SeedComparativePartialRevenue("refused-gross", yearsFromReports);
        var issuer = DbContext.Set<EquityIssuer>().Local.Single();
        var bank = await BankTopLineFacts.Load(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            issuer.Id
        );
        bank.Proof.Refused.Should()
            .Contain(row => row.PeriodEnd == new DateOnly(2021, 9, 30) && row.FiscalYear == 2022);

        (await StatementSut().GetFinancialStatement("BANK", "income", 2021, "Q4"))
            .Should()
            .Contain("| $24,000,000 | USD | Derived quarter |")
            .And.NotContain("| Revenue |");
        (await FactsSut().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2021 | FY | $400,000,000 |")
            .And.NotContain("| 2021 | Q3 |")
            .And.NotContain("| 2021 | Q4 |");
    }

    [Fact]
    public async Task ComparativeBankQuarter_AFiledCrossLabelWitnessKeepsTheSmallerQuarter()
    {
        await SeedComparativePartialRevenue("corroborated", yearsFromReports: true);
        var tools = StatementSut();

        var before = await tools.GetFinancialStatement(
            "BANK",
            "income",
            2021,
            "Q4",
            asOf: "2023-03-06"
        );
        before
            .Should()
            .Contain("| $24,000,000 | USD | Derived quarter |")
            .And.NotContain("| Revenue |");
        var after = await tools.GetFinancialStatement(
            "BANK",
            "income",
            2021,
            "Q4",
            asOf: "2023-08-03"
        );
        after.Should().Contain("| Revenue | $1,200,000 | USD | Derived quarter |");
    }

    [Theory]
    [InlineData("aligned-year", false, false)]
    [InlineData("aligned-year", false, true)]
    [InlineData("aligned-year", true, false)]
    [InlineData("aligned-year", true, true)]
    [InlineData("nine-months", false, false)]
    [InlineData("nine-months", false, true)]
    [InlineData("nine-months", true, false)]
    [InlineData("nine-months", true, true)]
    public async Task ComparativeBankQuarter_WithBankPeriodProofCannotReturnAsASmallerRemainder(
        string shape,
        bool yearsFromReports,
        bool zeroFourth
    )
    {
        await SeedComparativePartialRevenue(shape, yearsFromReports, zeroFourth);
        var annualValue = zeroFourth ? 285_000_000m : 400_000_000m;
        var fourthValue = zeroFourth ? 0m : 115_000_000m;
        var annualCell = zeroFourth ? "$285,000,000" : "$400,000,000";
        var fourthCell = zeroFourth ? "$0" : "$115,000,000";
        var issuer = DbContext.Set<EquityIssuer>().Local.Single();
        var repository = new StatementFactRepository(DbContext);
        var concepts = new FinancialConceptRepository(DbContext);
        var bank = await BankTopLineFacts.Load(repository, concepts, issuer.Id);
        var revenueId = ConceptId("Revenues");
        var revenue = DbContext
            .Set<FinancialFact>()
            .Local.Where(fact => fact.FinancialConceptId == revenueId)
            .ToList();
        var remainder = DerivedFourthQuarter
            .Append(revenue, rejectNegative: true)
            .Should()
            .ContainSingle(row => row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.Q4)
            .Which;
        remainder.WorkedOutFrom[0].Value.Should().Be(4_200_000m);
        remainder.WorkedOutFrom.Skip(1).Sum(row => row.Value).Should().Be(3_000_000m);
        remainder.Value.Should().Be(1_200_000m);
        var (facts, ranks, withheld) = bank.Read(
            revenue,
            new Dictionary<Guid, int> { [revenueId] = 0 },
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
            {
                [revenueId] = new(FactTaxonomy.UsGaap, "Revenues"),
            },
            RevenueTotals.None
        );
        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        List<FinancialFact> Pick(bool useReportedYears) =>
            FlowFactRows.PickWithDerivedQuarters(
                facts,
                ranks,
                true,
                ComparableRevenueTotals.None,
                revenue,
                [],
                null,
                yearsFromReports: useReportedYears,
                withheld: withheld,
                bankPeriods: bank.Proof.Periods
            );
        var baseline = Pick(false);
        bool IsAnnual(FinancialFact row) =>
            row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.FullYear;
        var annual = baseline.Single(IsAnnual);
        annual.FinancialConceptId.Should().Be(BankTopLine.ConceptId);
        annual.Value.Should().Be(annualValue);
        var fourth = baseline
            .Should()
            .ContainSingle(row => row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.Q4)
            .Which;
        fourth.Value.Should().Be(fourthValue);
        fourth.WorkedOutFrom[0].Should().BeSameAs(annual);
        fourth.WorkedOutFrom.Skip(1).Should().Contain(row => row.FiscalYear == 2022);
        fourth.BankPeriods.Should().NotBeNull();
        fourth
            .BankPeriods.Kind.Should()
            .Be(
                shape == "aligned-year"
                    ? BankPeriodMatchKind.AlignedYear
                    : BankPeriodMatchKind.NineMonths
            );
        LateYearFourthQuarter.Withheld(baseline, facts).Should().Contain(fourth);
        var recovered = Pick(true);
        recovered.Single(IsAnnual).Should().BeSameAs(annual);
        recovered
            .Should()
            .NotContain(row => row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.Q4);

        void CheckStatement(string statement)
        {
            statement.Should().Contain("| Net Income | $24,000,000 | USD | Derived quarter |");
            var revenueRows = statement.Split('\n').Where(row => row.StartsWith("| Revenue |"));
            if (yearsFromReports)
                revenueRows
                    .Should()
                    .BeEmpty("the bank's private {0} proof owns the annual measure", fourthValue);
            else
                revenueRows
                    .Should()
                    .ContainSingle()
                    .Which.Should()
                    .StartWith($"| Revenue | {fourthCell} | USD | Derived quarter |");
        }

        void CheckHistory(string history)
        {
            history.Should().Contain($"| 2021 | FY | {annualCell} |");
            if (yearsFromReports)
                history.Should().NotContain("| 2021 | Q4 |");
            else
                history.Should().Contain($"| 2021 | Q4 | {fourthCell} (derived) |");
        }

        var cutoff = shape == "aligned-year" ? "2024-03-06" : "2023-03-06";
        var knownFacts = (StatementFactRepository)repository.KnownOn(DateOnly.Parse(cutoff));
        using var assertions = new AssertionScope();
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn(true) })
        {
            CheckHistory(await FactsSut(option).GetFinancialFact("BANK", "revenue"));
            CheckHistory(await FactsSut(option, knownFacts).GetFinancialFact("BANK", "revenue"));

            var statements = StatementSut(option);
            var before = await statements.GetFinancialStatement(
                "BANK",
                "income",
                2021,
                "Q4",
                asOf: "2023-03-05"
            );
            before
                .Should()
                .NotContain("| Revenue | $1,200,000 |")
                .And.NotContain($"| Revenue | {fourthCell} |");
            if (shape == "aligned-year")
            {
                const string beforeShiftDate = "2023-03-06";
                var preShiftFacts = (StatementFactRepository)
                    repository.KnownOn(DateOnly.Parse(beforeShiftDate));
                CheckHistory(
                    await FactsSut(option, preShiftFacts).GetFinancialFact("BANK", "revenue")
                );
                var beforeShift = await statements.GetFinancialStatement(
                    "BANK",
                    "income",
                    2021,
                    "Q4",
                    asOf: beforeShiftDate
                );
                CheckStatement(beforeShift);
            }
            var on = await statements.GetFinancialStatement(
                "BANK",
                "income",
                2021,
                "Q4",
                asOf: cutoff
            );
            var current = await statements.GetFinancialStatement("BANK", "income", 2021, "Q4");
            CheckStatement(on);
            CheckStatement(current);
        }
    }

    private Guid ConceptId(string tag) =>
        DbContext.Set<FinancialConcept>().Local.Single(concept => concept.Tag == tag).Id;

    private async Task SeedComparativePartialRevenue(
        string shape,
        bool yearsFromReports,
        bool zeroFourth = false
    )
    {
        const string comparative = "0000000009-22-000003";
        var (start, end, pair) = shape switch
        {
            "missing" => ("", "", ""),
            "one-part" => ("2021-07-01", "2021-09-30", "NII=80000"),
            "wrong-year" => ("2022-07-01", "2022-09-30", "NII=80000 NONII=25000"),
            "stub" => ("2021-08-20", "2021-09-30", "NII=80000 NONII=25000"),
            "gap" => ("2021-07-02", "2021-09-30", "NII=80000 NONII=25000"),
            "nine-months" => ("2021-07-02", "2021-09-30", "NII=80000 NONII=25000"),
            "overlap" => ("2021-06-30", "2021-09-30", "NII=80000 NONII=25000"),
            "refused-gross" => (
                "2021-07-01",
                "2021-09-30",
                "NII=26519 IE=2519 AFTER=23000 PROV=1000"
            ),
            _ => ("2021-07-01", "2021-09-30", "NII=80000 NONII=25000"),
        };
        var rows = """
            0000000009-21-000001 10-Q 2021-05-07 2021-01-01 2021-03-31 2021 Q1 NII=70000 NONII=15000 NI=20000 REV=1000
            0000000009-21-000002 10-Q 2021-08-06 2021-04-01 2021-06-30 2021 Q2 NII=75000 NONII=20000 NI=21000 REV=1000
            0000000009-21-000003 10-Q 2021-11-05 2021-07-01 2021-09-30 2021 Q3 NI=22000 REV=1000
            0000000009-23-000001 10-K 2023-03-06 2021-01-01 2021-12-31 2021 FY NII=310000 NONII=90000 NI=87000 REV=4200
            0000000009-23-000001 10-K 2023-03-06 2022-01-01 2022-12-31 2022 FY NII=380000 NONII=100000
            """;
        if (pair.Length > 0)
            rows += $"\n{comparative} 10-Q 2022-11-04 {start} {end} 2022 Q3 {pair}";
        if (shape is "aligned-year" or "nine-months")
            rows = rows.Replace(
                "NII=310000 NONII=90000 NI",
                "NII=310000 NONII=90000 GROSS=330000 IE=20000 NI"
            );
        if (shape == "aligned-year")
            rows += """

                0000000009-24-000001 10-K 2024-03-06 2020-12-31 2021-12-31 2021 FY NII=310000 NONII=90000 GROSS=330000 IE=20000
                0000000009-24-000001 10-K 2024-03-06 2023-01-01 2023-12-31 2023 FY NII=400000 NONII=110000
                """;
        if (shape == "nine-months")
            rows +=
                "\n0000000009-22-000006 10-Q 2022-12-01 2021-01-01 2021-09-30 2022 Q3 NII=225000 NONII=60000 GROSS=240000 IE=15000";
        if (shape == "contradicted")
            rows +=
                "\n0000000009-22-000004 10-Q 2022-12-01 2021-07-01 2021-09-30 2022 Q3 NII=85000";
        if (shape == "displaced")
            rows +=
                $"\n{comparative} 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=90000 NONII=28000";
        if (shape == "corroborated")
            rows += "\n0000000009-23-000005 10-K 2023-08-03 2021-10-01 2021-12-31 2022 Q4 REV=1200";
        if (zeroFourth)
            rows = rows.Replace(
                "2021 FY NII=310000 NONII=90000 GROSS=330000 IE=20000",
                "2021 FY NII=255000 NONII=30000 GROSS=275000 IE=20000"
            );
        await SeedRecorded("BANK", rows);
        if (shape == "currency")
            foreach (
                var fact in DbContext
                    .Set<FinancialFact>()
                    .Local.Where(row => row.AccessionNumber == comparative)
            )
                fact.Unit = "CAD";
        await PlaceYears(yearsFromReports);
    }

    // Two reports prove the fourth quarter of 2011 under its own label, and the later one also tags a total for it
    // under 2012. The comparison reads the quarter off the bank's series, so it has to read the company's years as the
    // history does: only where they come from its reports does the figure under 2011 keep the place.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SplitFourthQuarter_BesideATotalUnderTheNextYear_TheComparisonFollowsTheSeries(
        bool yearsFromReports
    )
    {
        await SeedRecorded("BANK", RecordedBankQuarters.SplitFourthQuarterBesideNextYearsTotal);
        await PlaceYears(yearsFromReports);
        const string proven = "$17,284,000";

        var history = await Series("BANK", 2011);
        var compared = await FactsSut().CompareFinancialFact(["BANK"], "revenue", 2011, "Q4");

        history["Q4"].Should().Be(yearsFromReports ? proven : "$20,000,000");
        if (yearsFromReports)
            compared.Should().Contain($"| {proven} |");
        else
            compared.Should().NotContain(proven);
    }

    [Fact]
    public async Task Compare_MixedFiscalYearSources_KeepEachIssuersPeriod()
    {
        const string rows = RecordedBankQuarters.SplitFourthQuarterBesideNextYearsTotal;
        await SeedRecorded("REPORT", rows);
        await PlaceYears(fromReports: true);
        await SeedRecorded("RECORDED", rows, hasRevenueTag: false);

        var facts = FactsSut();
        var quarter = await facts.CompareFinancialFact(
            ["REPORT", "RECORDED"],
            "revenue",
            2011,
            "Q4"
        );
        quarter
            .Split('\n')
            .Should()
            .ContainSingle(line => line.StartsWith("| REPORT |"))
            .Which.Should()
            .Contain("$17,284,000");
        quarter
            .Split('\n')
            .Where(line => line.StartsWith("| RECORDED |"))
            .Should()
            .NotContain(line => line.Contains("$17,284,000"));

        foreach (var basis in new[] { "fiscal", "calendar" })
        {
            var annual = await facts.CompareFinancialFact(
                ["REPORT", "RECORDED"],
                "revenue",
                2011,
                basis: basis
            );
            foreach (var ticker in new[] { "REPORT", "RECORDED" })
                annual
                    .Split('\n')
                    .Should()
                    .ContainSingle(line => line.StartsWith($"| {ticker} |"))
                    .Which.Should()
                    .Contain("$69,000,000");
        }
    }

    // Each quarter's later report moves one part of the sum. Where its filings prove the sum all the same, every tool
    // shows it: from the report that proves it on its own lines, or as first filed where the later figure is a slip,
    // another year's column or interest income before interest expense.
    [Theory]
    [InlineData(
        nameof(RecordedBankQuarters.Zions),
        2011,
        "Q1",
        "$557,999,000",
        "10-K",
        "2013-02-28"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Zions),
        2011,
        "Q2",
        "$544,521,000",
        "10-K",
        "2013-02-28"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Zions),
        2011,
        "Q3",
        "$591,637,000",
        "10-K",
        "2013-02-28"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Zions),
        2011,
        "Q4",
        "$560,212,000",
        "10-K",
        "2013-02-28"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        2017,
        "Q1",
        "$66,874,000",
        "10-K",
        "2018-03-01"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        2017,
        "Q2",
        "$72,835,000",
        "10-K",
        "2018-03-01"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorp),
        2017,
        "Q4",
        "$70,478,000",
        "10-K",
        "2018-03-01"
    )]
    [InlineData(nameof(RecordedBankQuarters.Cvb), 2012, "Q2", "$65,252,000", "10-Q", "2012-08-09")]
    [InlineData(
        nameof(RecordedBankQuarters.Cvb),
        2012,
        "Q4",
        "$61,373,000",
        "Derived",
        "2014-03-03"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        2011,
        "Q1",
        "$301,598,000",
        "10-Q",
        "2012-05-10"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        2011,
        "Q2",
        "$298,810,000",
        "10-Q",
        "2012-08-09"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        2011,
        "Q3",
        "$361,995,000",
        "10-Q",
        "2012-11-09"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.Synovus),
        2011,
        "Q4",
        "$300,625,000",
        "Derived",
        "2014-02-28"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        2010,
        "Q3",
        "$104,439,000",
        "10-Q",
        "2010-08-06"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        2010,
        "FY",
        "$514,889,000",
        "10-K",
        "2010-11-16"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        2011,
        "FY",
        "$442,872,000",
        "10-K",
        "2013-11-26"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.WashingtonFederal),
        2011,
        "Q2",
        "$114,066,000",
        "10-Q",
        "2011-05-10"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        2012,
        "Q1",
        "$46,390,000",
        "10-K",
        "2014-02-21"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        2012,
        "Q2",
        "$46,350,000",
        "10-K",
        "2014-02-21"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        2012,
        "Q3",
        "$48,541,000",
        "10-K",
        "2014-02-21"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        2012,
        "Q4",
        "$45,856,000",
        "10-K",
        "2014-02-21"
    )]
    [InlineData(
        nameof(RecordedBankQuarters.StBancorpTwoYears),
        2013,
        "Q4",
        "$46,966,000",
        "10-K",
        "2014-02-21"
    )]
    [InlineData(nameof(RecordedBankQuarters.WilsonBank), 2020, "Q1", null, null, null)]
    public async Task Tools_ALaterReportMovesOnePart_ShowTheSumOnlyWhereItsFilingsProveIt(
        string filings,
        int year,
        string period,
        string shown,
        string form,
        string filed
    )
    {
        var rows = (string)typeof(RecordedBankQuarters).GetField(filings).GetRawConstantValue();
        await SeedRecorded("BANK", rows);

        var series = (await FactsSut().GetFinancialFact("BANK", "revenue", maxResults: 200))
            .Split('\n')
            .SingleOrDefault(line => line.Contains($"| {year} | {period} |"));
        var statement = await StatementRevenue("BANK", year, period);
        var compared = await FactsSut().CompareFinancialFact(["BANK"], "revenue", year, period);

        if (shown == null)
        {
            series.Should().BeNull();
            (statement + compared).Should().NotContain("| $");
            return;
        }
        if (form == "Derived")
        {
            series.Should().Contain($"| {shown} (derived) |").And.Contain(filed);
            statement.Should().Contain($"| {shown} | USD | Derived quarter |");
            return;
        }
        series.Should().Contain($"| {shown} | USD | {form} | {filed} |");
        statement
            .Should()
            .Contain($"| {shown} | USD | Reported |")
            .And.Contain($"| {form} | {filed} |");
        // A comparison reads one period of a company; a fourth quarter only a 10-K proves is not among its facts.
        if (period != "Q4")
            compared.Should().Contain(shown);
    }

    // Webster tags contract revenue inside its noninterest income for 2016 to 2021 and a total equal to the sum from
    // 2022; its 10-K for 2019 also dates its full-year columns January to September. Every period reads the sum.
    [Fact]
    public async Task Tools_AFeeIsTheYearsOnlyRevenueTag_ShowTheSumInEveryPeriod()
    {
        await SeedRecorded(
            "WBS",
            """
            0000801337-18-000066 10-Q 2018-05-07 2018-01-01 2018-03-31 2018 Q1 NII=214168 NONII=68747 IE=31753 FEE=49671
            0000801337-19-000018 10-Q 2019-05-07 2018-01-01 2018-03-31 2018 Q1 NII=214168 NONII=68747 IE=31753 FEE=49671
            0000801337-20-000014 10-K 2020-02-28 2018-01-01 2018-03-31 2018 Q1 NII=214168 IE=31753
            0000801337-19-000034 10-Q 2019-11-01 2018-01-01 2018-09-30 2018 Q3 NII=669550 NONII=209405 IE=105225 FEE=150732
            0000801337-20-000014 10-K 2020-02-28 2018-01-01 2018-09-30 2018 Q3 NONII=282568 FEE=200673
            0000801337-21-000011 10-K 2021-02-26 2018-01-01 2018-09-30 2018 Q3 NONII=285315 FEE=208293
            0000801337-19-000011 10-K 2019-03-01 2018-01-01 2018-12-31 2018 FY NII=906681 NONII=282568 IE=148486 FEE=200673
            0000801337-20-000014 10-K 2020-02-28 2018-01-01 2018-12-31 2018 FY NII=906681 NONII=282568 IE=148486
            0000801337-21-000011 10-K 2021-02-26 2018-01-01 2018-12-31 2018 FY NII=906681 NONII=282568 IE=148486 FEE=200673
            0000801337-23-000020 10-Q 2023-05-08 2022-01-01 2022-03-31 2022 Q1 NII=394248 NONII=104035 IE=15580 FEE=65131
            0000801337-24-000007 10-K 2024-02-27 2022-01-01 2022-12-31 2022 FY NII=2034286 NONII=440783 IE=250451 FEE=268672
            0000801337-25-000004 10-K 2025-03-03 2022-01-01 2022-12-31 2022 FY NII=2034286 NONII=440783 IE=250451 REV=2475069 FEE=268672
            """
        );

        (await Series("WBS", 2018))
            .Should()
            .Equal(
                new Dictionary<string, string>
                {
                    ["FY"] = "$1,189,249,000",
                    ["Q1"] = "$282,915,000",
                }
            );
        (await Series("WBS", 2022))
            .Should()
            .Equal(
                new Dictionary<string, string>
                {
                    ["FY"] = "$2,475,069,000",
                    ["Q1"] = "$498,283,000",
                }
            );
        (await StatementRevenue("WBS", 2018, "FY")).Should().Contain("| $1,189,249,000 |");
        (await StatementRevenue("WBS", 2022, "Q1")).Should().Contain("| $498,283,000 |");
        (await FactsSut().CompareFinancialFact(["WBS"], "revenue", 2018, "FY"))
            .Should()
            .Contain("$1,189,249,000");
    }

    // The quarters tag only fees, so the series fills the year with sums, and a later annual report restates that year
    // without its quarters: the fourth quarter it can show as first filed has to be looked up in the releases.
    [Fact]
    public async Task FirstFiledRevenueYears_AYearFilledWithBankSums_IsLookedUp()
    {
        await SeedRecorded(
            "BANK",
            """
            0000000009-21-000001 10-Q 2021-05-07 2021-01-01 2021-03-31 2021 Q1 NII=27709 NONII=9581 FEE=2529
            0000000009-21-000002 10-Q 2021-08-06 2021-04-01 2021-06-30 2021 Q2 NII=28790 NONII=8993 FEE=3353
            0000000009-21-000003 10-Q 2021-11-09 2021-07-01 2021-09-30 2021 Q3 NII=31133 NONII=9348 FEE=3012
            0000000009-22-000001 10-K 2022-03-15 2021-01-01 2021-12-31 2021 FY NII=119193 NONII=37096
            0000000009-23-000001 10-K 2023-03-06 2021-01-01 2021-12-31 2021 FY NII=118205 NONII=32850
            0000000009-23-000001 10-K 2023-03-06 2022-01-01 2022-12-31 2022 FY NII=141407 NONII=27281 REV=168688
            """
        );
        var bank = DbContext.Set<EquityIssuer>().Local.Single();

        var years = await FirstFiledRevenueYears.Load(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            bank.Id,
            yearsFromReports: bank.FiscalYearsFromReports
        );

        years.Should().Equal((new DateOnly(2021, 12, 31), "USD"));
    }

    // Northrim's Revenues from 2022 is above the sum by its interest expense, as its own filings show, which says
    // nothing against the sum in 2018. With a total nothing explains, no measure is known for 2018: these lines alone do
    // not prove its sum whole, and the contract fee inside its noninterest income is no total either.
    [Theory]
    [InlineData(42_769, "$93,375,000", "$21,725,000")]
    [InlineData(0, null, null)]
    public async Task GetFinancialFact_AnotherYearsTotalOnItsOwnBasis_BlocksTheSumOnlyWithoutItsInterestExpense(
        int interestExpense,
        string year,
        string quarter
    )
    {
        await SeedRecorded(
            "NRIM",
            $"""
            0001163370-18-000013 10-Q 2018-05-07 2018-01-01 2018-03-31 2018 Q1 NII=14263 NONII=7462 IE=532 FEE=1342
            0001163370-19-000019 10-Q 2019-05-07 2018-01-01 2018-03-31 2018 Q1 NII=14263 NONII=7462 IE=532 FEE=1342
            0001163370-21-000012 10-K 2021-03-05 2018-01-01 2018-03-31 2018 Q1 NII=14263 NONII=7462 IE=532
            0001163370-19-000009 10-K 2019-03-13 2018-01-01 2018-12-31 2018 FY NII=61208 NONII=32167 IE=2969 FEE=5911
            0001163370-21-000012 10-K 2021-03-05 2018-01-01 2018-12-31 2018 FY NII=61208 NONII=32167 IE=2969
            0001163370-26-000007 10-K 2026-03-06 2025-01-01 2025-12-31 2025 FY NII=135609 NONII=77203 IEO={interestExpense} REV=255581
            """
        );

        (await Series("NRIM", 2018))
            .Should()
            .Equal(
                year == null
                    ? []
                    : new Dictionary<string, string> { ["FY"] = year, ["Q1"] = quarter }
            );
        (await Series("NRIM", 2025))
            .Should()
            .Equal(new Dictionary<string, string> { ["FY"] = "$255,581,000" });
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
        Concept("Revenues");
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
