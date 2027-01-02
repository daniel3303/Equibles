using System.Data.Common;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A bank prints its total noninterest income and tags it as operating income, so its only revenue tags are deposit fees:
/// Banner's quarter to June 2022 has 11.000 million of them in a revenue of 156.184 million.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public partial class FinancialFactsToolsBankStatedTotalsTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // Every command of an ordinary bank's revenue: a check that adds one shows here.
    private const int OrdinaryBankCommands = 11;

    private readonly CommandLog _commands = new();
    private EquiblesFinancialDbContext _reads;

    // The tools read through their own context, whose commands are kept.
    private EquiblesFinancialDbContext Reads =>
        _reads ??= Fixture.CreateDbContext(options => options.AddInterceptors(_commands));

    private FinancialFactsTools Facts(
        AsFirstFiledRevenueQuarterOptIn option = null,
        INotedFigureSource noted = null,
        IAnnualFinancialFactsReader annual = null,
        bool preliminary = false
    ) =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(Reads),
            releaseFigureRepository: preliminary
                ? new ReleaseStatementFigureRepository(Reads)
                : null,
            annualFactsReader: annual,
            asFirstFiledRevenueOptIn: option,
            statedRevenueRepository: option == null
                ? null
                : new ReleaseStatedRevenueRepository(Reads),
            notedFigureSource: noted
        );

    private FinancialStatementTools Statements(
        AsFirstFiledRevenueQuarterOptIn option = null,
        IAnnualFinancialFactsReader annual = null,
        INotedFigureSource noted = null,
        bool preliminary = false
    ) =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(Reads),
            releaseFigureRepository: preliminary
                ? new ReleaseStatementFigureRepository(Reads)
                : null,
            annualFactsReader: annual,
            asFirstFiledRevenueOptIn: option,
            statedRevenueRepository: option == null
                ? null
                : new ReleaseStatedRevenueRepository(Reads),
            notedFigureSource: noted
        );

    public override async Task DisposeAsync()
    {
        if (_reads != null)
            await _reads.DisposeAsync();
        await base.DisposeAsync();
    }

    [Theory]
    [InlineData(2021, "Q2", "$149,890,000", false)]
    [InlineData(2021, "Q3", "$155,480,000", false)]
    [InlineData(2022, "Q2", "$156,184,000", false)]
    [InlineData(2022, "Q3", "$162,028,000", false)]
    [InlineData(2022, "Q3", "$162,028,000", true)]
    public async Task Tools_OnlyFeesCarryARevenueTag_AllShowTheTotalTheStatementPrints(
        int year,
        string period,
        string revenue,
        bool yearsFromReports
    )
    {
        await Seed(yearsFromReports: yearsFromReports);

        (await Series()).Should().Contain($"| {year} | {period} | {revenue} | USD | 10-Q |");
        var statement = await Statements().GetFinancialStatement("BANK", "income", year, period);
        statement
            .Should()
            .Contain($"| Revenue | {revenue} |")
            .And.NotContain("Revenue is left out");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", year, period))
            .Should()
            .Contain(revenue)
            .And.NotContain("no supported total");
    }

    [Fact]
    public async Task GetFinancialFact_ListsEachQuarterWithItsOwnReportAndNoFourth()
    {
        await Seed();
        var september = await Reads
            .Set<Equibles.Sec.Data.Models.Document>()
            .SingleAsync(d => d.AccessionNumber == "0000946673-22-000016");

        var current = await Series();
        var original = await Series(original: true);

        Rows(current).Should().HaveCount(8);
        current
            .Should()
            .NotContain("| Q4 |")
            .And.NotContain("| FY | $")
            .And.NotContain("(derived)");
        current.Should().NotContain("Coverage warning");
        // A year later the same quarter stands beside the new one, and the first report keeps its day.
        Rows(current)
            .Single(row => row.Contains("| 2021 | Q3 |"))
            .Should()
            .Contain($"| 2022-11-03 | 0000946673-22-000016 | {september.Id} |");
        Rows(original)
            .Single(row => row.Contains("| 2021 | Q3 |"))
            .Should()
            .Contain("| 2021-11-04 | 0000946673-21-000016 |")
            .And.EndWith("| own period |");
        // The first report prints two provisions, so only the next year's comparative column shows this quarter.
        Rows(original)
            .Single(row => row.Contains("| 2020 | Q1 | $138,423,000 |"))
            .Should()
            .Contain("| 2021-05-05 | 0000946673-21-000010 |")
            .And.EndWith("| later report (period ended 2021-03-31) |");
        // The fees these reports tag are no longer all that is known of their quarters.
        current.Should().NotContain("No revenue is shown");
        (await Facts().GetFinancialFact("BANK", "revenue", form: "10-K"))
            .Should()
            .StartWith("No 'revenue' data found")
            .And.Contain(
                "Rows on record for 'revenue' have period ends from 2020-03-31 to 2022-09-30"
            );
    }

    // The year less its three quarters would leave a fourth, which no filing states.
    [Fact]
    public async Task Tools_AYearAndItsThreeQuartersArePrinted_ShowThemAndWorkOutNoFourth()
    {
        await Seed(RecordedBankStatements.YearFacts, filed: [RecordedBankStatements.Year()]);

        var rows = Rows(await Series()).Where(row => row.Contains("| 2021 |")).ToList();

        rows.Should().HaveCount(4).And.NotContain(row => row.Contains("| Q4 |"));
        rows.Should().ContainSingle(row => row.Contains("| FY | $447,303,000 | USD | 10-K |"));
        (await StatementRevenue(2021, "FY")).Should().StartWith("| Revenue | $447,303,000 |");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "FY"))
            .Should()
            .Contain("$447,303,000");
        (await StatementRevenue(2021, "Q4")).Should().BeNull();
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "Q4"))
            .Should()
            .NotContain("$");
    }

    [Theory]
    [InlineData("2021-05-04", null)]
    [InlineData("2021-05-05", "$138,423,000")]
    public async Task GetFinancialStatement_AsOfADay_ShowsNoTotalBeforeItsReport(
        string knownOn,
        string revenue
    )
    {
        await Seed();

        var line = await StatementRevenue(2020, "Q1", knownOn);

        if (revenue == null)
            line.Should().BeNull();
        else
            line.Should().StartWith($"| Revenue | {revenue} |");
    }

    [Fact]
    public async Task Tools_AnAnnualReportStatesRevenueItself_KeepTheYearOnItsOwnMeasure()
    {
        await Seed("0000000001-23-000001 10-K 2023-02-21 2022-01-01 2022-12-31 2022 FY REV=701000");

        var series = await Series();

        Rows(series)
            .Where(row => row.Contains("| 2022 |"))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("| FY | $701,000,000 |");
        Rows(series).Should().Contain(row => row.Contains("| 2021 | Q3 | $155,480,000 |"));
        (await StatementRevenue(2022, "Q3")).Should().BeNull();
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2022, "Q3"))
            .Should()
            .NotContain("$162,028,000")
            .And.NotContain("$11,449,000");
    }

    [Fact]
    public async Task Statement_HostAnnualRevenueOnAnotherMeasure_DoesNotFillItsQuarter()
    {
        var issuer = await Seed(yearsFromReports: true);
        const string printed = "$162,028,000";
        var annual = new FakeAnnualFactsReader().States(
            issuer.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2022, 701_000_000m)
        );

        (await StatementRevenue(2022, "Q3")).Should().StartWith($"| Revenue | {printed} |");
        var facts = await Facts(annual: annual).GetFinancialFact("BANK", "revenue");
        facts.Should().Contain("| 2022 | FY | $701,000,000 |");
        facts.Should().NotContain("| 2022 | Q3 |");

        var commands = await Count(async () =>
        {
            var statement = await Statements(annual: annual)
                .GetFinancialStatement("BANK", "income", 2022, "Q3");
            statement.Should().Contain("FY2022 Q3").And.NotContain("| Revenue |");
            return statement;
        });
        commands.Statements.Should().Be(0);
    }

    [Fact]
    public async Task Statement_HostOwnsAnnualRevenueWithoutAFigure_StillFillsItsQuarter()
    {
        var issuer = await Seed(
            RecordedBankStatements.YearFacts,
            yearsFromReports: true,
            filed: [RecordedBankStatements.Year()]
        );
        var annual = new FakeAnnualFactsReader().States(issuer.Id, AnnualFactsMetric.Revenue);

        (await StatementRevenue(2021, "FY")).Should().StartWith("| Revenue | $447,303,000 |");
        var statements = Statements(annual: annual);
        var commands = await Count(async () =>
        {
            var year = await statements.GetFinancialStatement("BANK", "income", 2021, "FY");
            year.Should().Contain("FY2021").And.NotContain("| Revenue |");
            return year;
        });
        commands.Statements.Should().Be(0);
        (await statements.GetFinancialStatement("BANK", "income", 2021, "Q3"))
            .Should()
            .Contain("| Revenue | $155,480,000 |");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statement_HostOnTheBankBasis_KeepsThePrintedQuarter(bool yearsFromReports)
    {
        var issuer = await Seed(yearsFromReports: yearsFromReports);
        var annual = new FakeAnnualFactsReader().States(
            issuer.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2022, 701_000_000m) with
            {
                FinancialConceptId = BankTopLine.ConceptId,
            }
        );
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
            (await Statements(option, annual).GetFinancialStatement("BANK", "income", 2022, "Q3"))
                .Should()
                .Contain("| Revenue | $162,028,000 |");
    }

    [Fact]
    public async Task GetFinancialFact_AnAvailableFilteredYear_ReadsNoUnrelatedStatements()
    {
        await Seed("0000000001-23-000001 10-K 2023-02-21 2022-01-01 2022-12-31 2022 FY REV=701000");

        var commands = await Count(async () =>
        {
            var series = await Facts()
                .GetFinancialFact(
                    "BANK",
                    "revenue",
                    fromDate: "2022-01-01",
                    toDate: "2022-12-31",
                    fiscalPeriod: "FY"
                );
            Rows(series).Should().ContainSingle().Which.Should().Contain("| FY | $701,000,000 |");
            return series;
        });

        commands.Statements.Should().Be(0);
    }

    [Fact]
    public async Task GetFinancialFact_ALaterStandardTag_LeavesTheOriginalPrintedTotal()
    {
        await Seed(
            "0000000001-23-000001 10-K 2023-02-21 2022-07-01 2022-09-30 2022 Q3 NONII=15585"
        );

        Rows(await Series(original: true))
            .Should()
            .ContainSingle(row => row.Contains("| 2022 | Q3 |"))
            .Which.Should()
            .Contain("| $162,028,000 | USD | 10-Q | 2022-11-03 | 0000946673-22-000016 |")
            .And.EndWith("| own period |");
        Rows(await Series()).Should().NotContain(row => row.Contains("| 2022 | Q3 |"));
    }

    // The figure under the other tag costs its concept and its rows; the statements are read once, for one bank.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_OnlyABankWithoutTheLine_ReadStatements(bool yearsFromReports)
    {
        await Seed(
            "0000000001-23-000001 10-K 2023-02-21 2022-10-01 2022-12-31 2022 Q4 NI=47000",
            yearsFromReports: yearsFromReports
        );
        await SeedOrdinaryBank();
        var ordinary = await Count(() => Facts().GetFinancialFact("PLAIN", "revenue"));
        var printed = await Count(() => Facts().GetFinancialFact("BANK", "revenue"));

        ordinary.Statements.Should().Be(0);
        printed.Statements.Should().Be(1);
        // Beside the three reads, the shown rows' documents are looked up.
        printed.All.Should().Be(ordinary.All + 4);
        ordinary.All.Should().Be(OrdinaryBankCommands);
        // A load of its own counts beside the read, in both numbers.
        var withAnother = await Count(async () =>
        {
            await new StatementFactRepository(Reads).GetReportedStatements().CountAsync();
            return await Facts().GetFinancialFact("PLAIN", "revenue");
        });
        withAnother.Should().Be((ordinary.All + 1, 1));

        (await Count(() => Facts().CompareFinancialFact(["PLAIN"], "revenue", 2022, "Q3")))
            .Statements.Should()
            .Be(0);
        (await Count(() => Facts().CompareFinancialFact(["PLAIN", "BANK"], "revenue", 2022, "Q3")))
            .Statements.Should()
            .Be(1);
        (await Count(() => Facts().GetFinancialFact("BANK", "net-income")))
            .Statements.Should()
            .Be(0);

        (await Count(() => Statements().GetFinancialStatement("BANK", "income", 2022, "Q4")))
            .Statements.Should()
            .Be(0);
        (await Count(() => Statements().GetFinancialStatement("BANK", "income", 2022, "Q3")))
            .Statements.Should()
            .Be(1);
        (await Count(() => Statements().GetFinancialStatement("BANK", "income")))
            .Statements.Should()
            .Be(1);
    }

    [Fact]
    public async Task GetFinancialFact_OperatingIncome_StaysAsTagged()
    {
        await Seed();

        (await Facts().GetFinancialFact("BANK", "operating-income"))
            .Should()
            .Contain("| 2022 | Q3 | $15,585,000 |");
    }

    [Fact]
    public async Task GetFinancialStatement_Q4DoesNotSubtractAnUnverifiedNoninterestComponent()
    {
        AddFacts(
            "PARTS",
            """
            0000000001-13-000001 10-Q 2013-04-24 2013-01-01 2013-03-31 2013 Q1 NII=12975 NONII=298
            0000000001-13-000002 10-Q 2013-07-25 2013-04-01 2013-06-30 2013 Q2 NII=13155 NONII=253
            0000000001-13-000003 10-Q 2013-10-24 2013-07-01 2013-09-30 2013 Q3 NII=13676 NONII=290
            0000000001-13-000003 10-Q 2013-10-24 2013-01-01 2013-09-30 2013 Q3 NII=39806 NONII=841
            0000000001-14-000001 10-K 2014-02-27 2013-01-01 2013-12-31 2013 FY NII=55385 NONII=1183 ALT=37554 GROSS=67071 IE=11686 AFTER=59795 PROV2=-4410 COST=68265 NI=17574 TAX=11510
            0000000001-14-000001 10-K 2014-02-27 2013-10-01 2013-12-31 2013 FY NII=15579 NI=5114
            """
        );
        await Save();

        var statement = await Statements().GetFinancialStatement("PARTS", "income", 2013, "Q4");
        statement.Should().Contain("$15,579,000").And.NotContain("| Revenue | $15,921,000 |");
    }

    [Fact]
    public async Task GetFinancialFact_RefusedQuarterCannotReturnAsACumulativeRemainder()
    {
        AddFacts(
            "PARTS",
            """
            0000000001-11-000001 10-Q 2011-07-29 2010-01-01 2010-06-30 2010 Q2 NII=30614 NONII=471 ALT=17489 GROSS=46420 IE=15806 AFTER=18655 PROV2=-11959 COST=28884 NI=4600 TAX=-874 NETIMPAIRMENT=-1786
            0000000001-11-000002 10-Q 2011-11-01 2010-01-01 2010-09-30 2010 Q3 NII=45841 NONII=691 ALT=24417 GROSS=68955 IE=23114 AFTER=25877 PROV2=19964 COST=42842 NI=5013 TAX=-653 NETIMPAIRMENT=-1786
            0000000001-11-000002 10-Q 2011-11-01 2010-07-01 2010-09-30 2010 Q3 NII=15264 NONII=183 ALT=6891 GROSS=22572 IE=7308 AFTER=7259 PROV2=8005 COST=13958 NI=413 TAX=-221
            """
        );
        await Save();

        (await Facts().GetFinancialFact("PARTS", "revenue")).Should().NotContain("$15,447,000");
        (await Statements().GetFinancialStatement("PARTS", "income", 2010, "Q3"))
            .Should()
            .NotContain("| Revenue | $15,447,000 |");
        (await Facts().CompareFinancialFact(["PARTS"], "revenue", 2010, "Q3"))
            .Should()
            .NotContain("$15,447,000");
    }

    [Fact]
    public async Task GetFinancialFact_AReportedAnnualComparativeDoesNotValidateItsNoninterestComponent()
    {
        AddFacts(
            "PARTS",
            "0000000001-13-000001 10-Q 2013-04-24 2012-01-01 2012-12-31 2012 FY "
                + "NII=13432 NONII=361 ALT=9183 GROSS=17612 IE=4180 PROV2=-2137 AFTER=15569 COST=15016 NI=6657 TAX=3079"
        );
        await Save();

        (await Facts().GetFinancialFact("PARTS", "revenue", form: "10-Q"))
            .Should()
            .NotContain("$13,793,000");
        (await Facts().GetFinancialFact("PARTS", "noninterest-income", form: "10-Q"))
            .Should()
            .Contain("$361,000");
    }

    [Fact]
    public async Task GetFinancialStatement_Q4DoesNotSubtractAnAnnualRevenueFee()
    {
        AddFacts(
            "FEES",
            """
            0000000002-23-000001 10-Q 2023-05-12 2023-01-01 2023-03-31 2023 Q1 NII=21091 NONII=1003 FEE=590
            0000000002-23-000002 10-Q 2023-08-11 2023-04-01 2023-06-30 2023 Q2 NII=19271 NONII=810 FEE=535
            0000000002-23-000003 10-Q 2023-11-13 2023-07-01 2023-09-30 2023 Q3 NII=18578 NONII=963 FEE=514
            0000000002-23-000003 10-Q 2023-11-13 2023-01-01 2023-09-30 2023 Q3 NII=58940 NONII=2777 FEE=1639
            0000000002-24-000001 10-K 2024-03-20 2023-01-01 2023-12-31 2023 FY NII=75947 NONII=3638 FEE=2149
            """
        );
        await Save();

        (await Statements().GetFinancialStatement("FEES", "income", 2023, "Q4"))
            .Should()
            .NotContain("| Revenue | $510,000 |");
    }

    // Even when the bank's own fourth quarter is unavailable or only interim fee operands sit inside noninterest
    // income, UsesFeeRemainder still leaves the fourth-quarter revenue line empty.
    [Theory]
    [InlineData("restated bank year")]
    [InlineData("annual fee above noninterest")]
    [InlineData("missing bank quarter")]
    [InlineData("refused gross quarter")]
    [InlineData("other quarter dates")]
    [InlineData("before split corroboration")]
    public async Task GetFinancialStatement_Q4FeeRemainderIsEmptyWheneverAnOperandIsProvenAFee(
        string scenario
    )
    {
        var (year, knownOn, rows) = scenario switch
        {
            "before split corroboration" => (
                2011,
                "2013-03-12",
                """
                0000000001-11-000010 10-Q 2011-05-09 2011-01-01 2011-03-31 2011 Q1 NII=13500 NONII=3500 FEE=1000
                0000000001-11-000001 10-Q 2011-08-08 2011-04-01 2011-06-30 2011 Q2 FEE=1000
                0000000001-11-000012 10-Q 2011-11-08 2011-07-01 2011-09-30 2011 Q3 NII=13900 NONII=3600 FEE=1000
                0000000001-12-000001 10-K 2012-03-12 2011-01-01 2011-12-31 2011 FY NII=55000 NONII=14000 FEE=4200
                """
                    + "\n"
                    + RecordedBankQuarters.SplitQuarter
            ),
            _ => (
                2022,
                (string)null,
                scenario switch
                {
                    "annual fee above noninterest" => """
                    0000000003-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 NII=24298 NONII=9309 FEE=7370
                    0000000003-22-000002 10-Q 2022-08-03 2022-04-01 2022-06-30 2022 Q2 NII=26519 NONII=8961 FEE=7485
                    0000000003-22-000003 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=29910 NONII=8823 FEE=7384
                    0000000003-23-000001 10-K 2023-03-14 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=35321 FEE=120000
                    0000000003-25-000001 10-K 2025-03-11 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=34647
                    """,
                    "missing bank quarter" => """
                    0000000003-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 NII=24298 NONII=9309 FEE=7370
                    0000000003-22-000002 10-Q 2022-08-03 2022-04-01 2022-06-30 2022 Q2 NII=26519 NONII=8961 FEE=7485
                    0000000003-22-000003 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=29910 FEE=7384
                    0000000003-23-000001 10-K 2023-03-14 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=35321 FEE=29364
                    0000000003-25-000001 10-K 2025-03-11 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=34647
                    """,
                    "refused gross quarter" => """
                    0000000003-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 NII=24298 NONII=9309 FEE=7370
                    0000000003-22-000002 10-Q 2022-08-03 2022-04-01 2022-06-30 2022 Q2 NII=26519 IE=2519 PROV=1000 AFTER=23000 FEE=7485
                    0000000003-22-000003 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=29910 NONII=8823 FEE=7384
                    0000000003-23-000001 10-K 2023-03-14 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=35321 FEE=29364
                    0000000003-25-000001 10-K 2025-03-11 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=34647
                    """,
                    "other quarter dates" => """
                    0000000003-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 NII=24298 NONII=9309 FEE=7370
                    0000000003-22-000002 10-Q 2022-08-03 2021-04-01 2021-06-30 2022 Q2 NII=26519 NONII=8961
                    0000000003-23-000002 10-Q 2023-05-05 2021-04-01 2021-06-30 2022 Q2 NII=27519
                    0000000003-22-000002 10-Q 2022-08-03 2022-04-01 2022-06-30 2022 Q2 FEE=7485
                    0000000003-22-000003 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=29910 NONII=8823 FEE=7384
                    0000000003-23-000001 10-K 2023-03-14 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=35321 FEE=29364
                    0000000003-25-000001 10-K 2025-03-11 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=34647
                    """,
                    _ => """
                    0000000003-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 NII=24298 NONII=9309 FEE=7370
                    0000000003-22-000002 10-Q 2022-08-03 2022-04-01 2022-06-30 2022 Q2 NII=26519 NONII=8961 FEE=7485
                    0000000003-22-000003 10-Q 2022-11-04 2022-07-01 2022-09-30 2022 Q3 NII=29910 NONII=8823 FEE=7384
                    0000000003-23-000001 10-K 2023-03-14 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=35321 FEE=29364
                    0000000003-23-000001 10-K 2023-03-14 2022-10-01 2022-12-31 2023 Q1 FEE=7125
                    0000000003-25-000001 10-K 2025-03-11 2022-01-01 2022-12-31 2022 FY NII=113681 NONII=34647
                    """,
                }
            ),
        };
        AddFacts("FEES", rows);
        await Save();

        (await Statements().GetFinancialStatement("FEES", "income", year, "Q4", knownOn))
            .Should()
            .NotContain("| Revenue |");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevenueReaders_AStandardRevenueTagForAReceivableDoesNotFillAnUnprovedQuarter(
        bool original
    )
    {
        var issuer = AddFacts(
            "PARTS",
            """
            0000000001-19-000001 10-Q 2019-05-01 2019-01-01 2019-03-31 2019 Q1 NII=33914 NONII=1101 ALT=15429 GROSS=40576 IE=6662 AFTER=34177 PROV2=-263 COST=31860 OPINC=17746 NI=14369 TAX=3377 FEE=13378 REV=90
            0000000001-19-000002 10-Q 2019-08-01 2019-01-01 2019-06-30 2019 Q2 NII=69963 NONII=1603 ALT=30718 GROSS=84197 IE=14234 AFTER=69600 PROV2=363 COST=70736 OPINC=29582 NI=23967 TAX=5615 FEE=27278 REV=183
            0000000001-19-000003 10-Q 2019-10-30 2019-01-01 2019-09-30 2019 Q3 NII=105717 NONII=2113 ALT=47111 GROSS=127806 IE=22089 AFTER=104349 PROV2=1368 COST=103729 OPINC=47731 NI=38835 TAX=8896 FEE=41625 REV=324
            0000000001-20-000001 10-K 2020-03-03 2019-01-01 2019-12-31 2019 FY NII=140838 NONII=2565 ALT=64274 GROSS=170095 IE=29257 AFTER=138334 PROV2=2504 COST=137250 OPINC=65358 NI=53695 TAX=11663 FEE=56285 REV=404
            0000000001-20-000002 10-Q 2020-05-06 2019-01-01 2019-03-31 2019 Q1 NII=33914 NONII=1101 ALT=15429 GROSS=40576 IE=6662 AFTER=34177 PROV2=-263 COST=31860 OPINC=17746 NI=14369 TAX=3377 FEE=13378
            """
        );
        AddStatement(
            issuer,
            RecordedBankStatements.Read(
                """
                0000000001-20-000002 10-Q 2020-05-06 2020-03-31 : 2019-03-31/3
                0T us-gaap:InterestAndDividendIncomeOperating | Total interest income | 40576
                0T us-gaap:InterestExpense | Total interest expense | 6662
                0T us-gaap:InterestIncomeExpenseNet | Net interest income | 33914
                0- us-gaap:ProvisionForLoanLeaseAndOtherLosses | Recovery of provision for loan losses | -263
                0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision for loan losses | 34177
                0A us-gaap:NoninterestIncomeOtherAbstract | Non-interest income: |
                1- us-gaap:NoninterestIncome | Other non-interest income | 1101
                0T us-gaap:OtherIncome | Total non-interest income | 15429
                0T us-gaap:NoninterestExpense | Total non-interest expense | 31860
                0- us-gaap:OperatingIncomeLoss | Income before income taxes | 17746
                """
            ),
            hasScope: false
        );
        await Save();

        var repository = new StatementFactRepository(Reads).KnownOn(new(2020, 12, 29));
        var concepts = new FinancialConceptRepository(Reads);
        var single = await BankRevenueSeries.Read(
            repository,
            await BankTopLineFacts.Load(repository, concepts, issuer.Id),
            await concepts.Resolve(
                [FactTaxonomy.UsGaap],
                ["Revenues", "RevenueFromContractWithCustomerExcludingAssessedTax"]
            ),
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            yearsFromReports: issuer.FiscalYearsFromReports,
            asOriginallyReported: original
        );
        single.Should().BeEmpty();
        (await Statements().GetFinancialStatement("PARTS", "income", 2019, "Q4", "2020-12-29"))
            .Should()
            .NotContain("| Revenue | $80,000 |");
        var rawRevenue = await concepts.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        var originalTag = await repository
            .GetConsolidatedByIssuerId(issuer.Id, rawRevenue)
            .SingleAsync(f => f.AccessionNumber == "0000000001-19-000001");
        originalTag.Value.Should().Be(90_000m);
    }

    [Fact]
    public async Task RevenueReaders_AStandardTagIsAComponentOfThePrintedTotal_ReadTheFullRevenue()
    {
        const string known = "2020-03-03";
        var issuer = AddFacts(
            "TOTAL",
            """
            0000000001-19-000001 10-K 2019-03-01 2018-01-01 2018-12-31 2018 FY NII=129612 NONII=2655 ALT=56754 GROSS=151264 IE=21652 AFTER=124164 PROV2=5448 COST=125977 OPINC=54941 NI=46255 TAX=8686 FEE=50252 REV=207
            0000000001-20-000001 10-K 2020-03-03 2018-01-01 2018-12-31 2018 FY NII=129612 NONII=2655 ALT=56754 GROSS=151264 IE=21652 AFTER=124164 PROV2=5448 COST=125977 OPINC=54941 NI=46255 TAX=8686 FEE=50252
            0000000001-20-000002 8-K 2020-03-03 2018-01-01 2018-12-31 2018 FY NII=128000 NONII=2500
            0000000001-20-000003 10-Q 2020-05-01 2020-01-01 2020-03-31 2020 Q1 NII=33914 NONII=1101 ALT=15429 GROSS=40576 IE=6662 AFTER=34177 PROV2=-263 COST=31860 OPINC=17746 NI=14369 TAX=3377 FEE=13378 REV=90
            0000000001-21-000001 10-K 2021-03-01 2018-01-01 2018-12-31 2018 FY NII=-129612 NONII=2655 ALT=56754 GROSS=151264 IE=21652 AFTER=124164 PROV2=5448 COST=125977 OPINC=54941 NI=46255 TAX=8686
            """
        );
        AddStatement(issuer, ComponentStatement("0000000001-20-000001", known, 129612));
        AddStatement(issuer, ComponentStatement("0000000001-21-000001", "2021-03-01", -129612));
        await Save();

        (await Facts().GetFinancialFact("TOTAL", "revenue"))
            .Should()
            .Contain("| $186,366,000 | USD | 10-K | 2020-03-03 | 0000000001-20-000001 |");
        (await Facts().GetFinancialFact("TOTAL", "revenue", asOriginallyReported: true))
            .Should()
            .Contain("| $186,366,000 | USD | 10-K | 2020-03-03 | 0000000001-20-000001 |");
        (await Facts().CompareFinancialFact(["TOTAL"], "revenue", 2018, "FY"))
            .Should()
            .Contain("$186,366,000");
        (await Statements().GetFinancialStatement("TOTAL", "income", 2018, "FY", known))
            .Should()
            .Contain("| Revenue | $186,366,000 |");
        (await Statements().GetFinancialStatement("TOTAL", "income", 2018, "FY", "2020-03-02"))
            .Split('\n')
            .Where(line => line.StartsWith("| Revenue |"))
            .Should()
            .NotContain(line => line.Contains('$'));
        (await Facts().GetFinancialFact("TOTAL", "noninterest-income"))
            .Should()
            .Contain("$2,655,000");
        var repository = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var revenue = await concepts.Resolve(
            [FactTaxonomy.UsGaap],
            ["Revenues", "RevenueFromContractWithCustomerExcludingAssessedTax"]
        );
        async Task<List<FinancialFact>> Read(DateOnly day, bool original)
        {
            var known = repository.KnownOn(day);
            var bank = await BankTopLineFacts.Load(known, concepts, issuer.Id);
            return await BankRevenueSeries.Read(
                known,
                bank,
                revenue,
                ComparableRevenueTotals.None,
                issuer.Id,
                firstFiled: null,
                yearsFromReports: issuer.FiscalYearsFromReports,
                asOriginallyReported: original
            );
        }

        foreach (var original in new[] { false, true })
        {
            (await Read(new(2020, 3, 2), original)).Should().BeEmpty();
            (await Read(new(2020, 12, 29), original))
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<FinancialFact>(f =>
                    f.Value == 186_366_000m
                    && f.FiledDate == new DateOnly(2020, 3, 3)
                    && f.AccessionNumber == "0000000001-20-000001"
                    && f.DocumentId != null
                );
        }
    }

    private static RecordedBankStatements.Statement ComponentStatement(
        string accession,
        string filed,
        int signedNet
    ) =>
        RecordedBankStatements.Read(
            $"""
            {accession} 10-K {filed} {int.Parse(filed[..4]) - 1}-12-31 : 2018-12-31/12
            0T us-gaap:InterestAndDividendIncomeOperating | Total interest income | 151264
            0T us-gaap:InterestExpense | Total interest expense | 21652
            0T us-gaap:InterestIncomeExpenseNet | Net interest income | {signedNet}
            0- us-gaap:ProvisionForLoanLeaseAndOtherLosses | Provision for loan losses | 5448
            0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision for loan losses | 124164
            0A us-gaap:NoninterestIncomeOtherAbstract | Non-interest income: |
            1- us-gaap:InsuranceCommissionsAndFees | Insurance income | 14812
            1- us-gaap:NoninterestIncome | Other non-interest income (a) | 2655
            0T us-gaap:OtherIncome | Total non-interest income | 56754
            0T us-gaap:NoninterestExpense | Total non-interest expense | 125977
            0- us-gaap:OperatingIncomeLoss | Income before income taxes | 54941
            0- us-gaap:IncomeTaxExpenseBenefit | Income tax expense | 8686
            0T us-gaap:NetIncomeLoss | Net income | 46255
            """
        );

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevenueReaders_AReportedGrossYearDoesNotEraseTheEstablishedNetSeries(
        bool tagsQuarterExpense
    )
    {
        const string history = """
            0000000002-23-000001 10-Q 2023-05-12 2022-01-01 2022-03-31 2022 Q1 NII=15197 NONII=1162
            0000000002-23-000002 10-K 2023-03-23 2022-01-01 2022-12-31 2022 FY NII=70009 NONII=4834 FEE=2420
            0000000002-24-000001 10-K 2024-03-20 2023-01-01 2023-12-31 2023 FY NII=75947 NONII=3638 FEE=2149
            0000000002-25-000004 10-K 2025-03-14 2022-01-01 2022-12-31 2022 FY NII=70649 NONII=4661 GROSS=84018 IEO=13369 REV=88679
            0000000002-25-000002 10-Q 2025-05-09 2025-01-01 2025-03-31 2025 Q1 NII=16510 NONII=939 GROSS=32963 IEO=16453 REV=33902
            0000000002-25-000003 10-Q 2025-08-08 2025-04-01 2025-06-30 2025 Q2 NII=18790 NONII=1066 GROSS=34286 IEO=15496 REV=35352
            0000000002-25-000001 10-Q 2025-11-07 2025-07-01 2025-09-30 2025 Q3 NII=17102 NONII=1122 GROSS=32464 IEO=15362 REV=33586
            0000000002-25-000001 10-Q 2025-11-07 2025-01-01 2025-09-30 2025 Q3 NII=52403 NONII=3126 GROSS=99713 IEO=47310 REV=102839
            0000000002-26-000001 10-K 2026-03-13 2025-01-01 2025-12-31 2025 FY NII=69545 NONII=4027 GROSS=131588 IEO=62043 REV=135615
            0000000002-26-000002 10-Q 2026-05-08 2026-01-01 2026-03-31 2026 Q1 NII=17494 NONII=407
            0000000002-26-000003 10-Q 2026-08-07 2026-04-01 2026-06-30 2026 Q2 NII=18232 NONII=894
            0000000002-26-000004 10-Q 2026-11-09 2026-07-01 2026-09-30 2026 Q3 NII=18776 NONII=671
            """;
        var filings = tagsQuarterExpense
            ? history
            : history.Replace(" IEO=16453", "", StringComparison.Ordinal);
        var issuer = AddFacts("BASIS", filings);
        var peer = AddFacts("PEER", filings);
        peer.FiscalYearEndMonth = 12;
        peer.FiscalYearEndDay = 31;
        peer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        await Save();

        var series = await Facts().GetFinancialFact("BASIS", "revenue");
        series.Should().Contain("| 2022 | Q1 | $16,359,000 |");
        var repository = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var revenueTags = await concepts.Resolve([FactTaxonomy.UsGaap], ["Revenues"]);
        (
            await repository
                .GetConsolidatedByIssuerId(issuer.Id, revenueTags)
                .AnyAsync(row =>
                    row.FiscalYear == 2025
                    && row.FiscalPeriod == SecFiscalPeriod.FullYear
                    && row.Value == 135_615_000m
                )
        )
            .Should()
            .BeTrue();
        if (!tagsQuarterExpense)
        {
            series
                .Should()
                .Contain("| 2025 | FY | $135,615,000 |")
                .And.Contain("| 2025 | Q1 | $33,902,000 |")
                .And.Contain("| 2025 | Q2 | $35,352,000 |")
                .And.Contain("| 2025 | Q3 | $33,586,000 |");
            (await Facts().CompareFinancialFact(["BASIS"], "revenue", 2025, "FY"))
                .Should()
                .Contain("$135,615,000");
            return;
        }
        series.Should().Contain("| 2025 | FY | $73,572,000 |");
        (await Facts().CompareFinancialFact(["BASIS"], "revenue", 2025, "FY"))
            .Should()
            .Contain("$73,572,000");
        var single = await Count(() =>
            Facts().CompareFinancialFact(["BASIS"], "revenue", 2025, "FY")
        );
        var batch = await Count(async () =>
        {
            var answer = await Facts()
                .CompareFinancialFact(["BASIS", "PEER"], "revenue", 2025, "FY");
            answer.Split('\n').Count(row => row.Contains("| $73,572,000 |")).Should().Be(2);
            return answer;
        });
        batch.Should().Be(single);
        var calendar = await Facts()
            .CompareFinancialFact(["BASIS", "PEER"], "revenue", 2025, basis: "calendar");
        calendar.Split('\n').Count(row => row.Contains("| $73,572,000 |")).Should().Be(2);

        (await Statements().GetFinancialStatement("BASIS", "income", 2025, "Q4"))
            .Should()
            .Contain("| Revenue | $18,043,000 |");

        var rows = await BankRevenueSeries.Read(
            repository,
            await BankTopLineFacts.Load(repository, concepts, issuer.Id),
            revenueTags,
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        var trailing = rows.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear)
            .OrderByDescending(f => f.PeriodEnd)
            .Take(4)
            .ToList();
        trailing
            .Should()
            .HaveCount(4)
            .And.OnlyContain(f => f.FinancialConceptId == BankTopLine.ConceptId);
        trailing.Sum(f => f.Value).Should().Be(74_517_000m);
    }

    [Theory]
    [InlineData(-129612)]
    [InlineData(129612)]
    public async Task CompareFinancialFact_AnInterestSignDoesNotMakeARevenueComponentATotal(
        int netInterest
    )
    {
        var filing =
            "0000000001-21-000001 10-K 2021-03-01 2018-01-01 2018-12-31 2018 FY "
            + $"NII={netInterest} NONII=2655 ALT=56754 GROSS=151264 IE=21652 AFTER=124164 PROV2=5448 COST=125977 OPINC=54941 NI=46255 TAX=8686 REV=207";
        var issuer = AddFacts("PARTS", filing);
        AddFacts("PEER", filing);
        await Save();

        (await Facts().GetFinancialFact("PARTS", "revenue")).Should().NotContain("$207,000");
        (await Statements().GetFinancialStatement("PARTS", "income", 2018, "FY"))
            .Should()
            .NotContain("| Revenue | $207,000 |");
        var oneIssuer = await Count(async () =>
        {
            var answer = await Facts().CompareFinancialFact(["PARTS"], "revenue", 2018, "FY");
            answer.Should().NotContain("$207,000");
            return answer;
        });
        var twoIssuers = await Count(async () =>
        {
            var answer = await Facts()
                .CompareFinancialFact(["PARTS", "PEER"], "revenue", 2018, "FY");
            answer.Should().NotContain("$207,000");
            return answer;
        });
        twoIssuers.Should().Be(oneIssuer);
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var before = (StatementFactRepository)
            new StatementFactRepository(Reads).KnownOn(new(2021, 2, 28));
        var comparison = await new FinancialFactComparisonReader(
            before,
            new FinancialConceptRepository(Reads)
        ).Compare(refs, [issuer], 2018, SecFiscalPeriod.FullYear, calendar: false);
        comparison?.BestByIssuer.GetValueOrDefault(issuer.Id).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFinancialFact_AStatedAnnualTotalLeavesOnlyIndependentlyFiledFourthQuarters(
        bool reportedFourth
    )
    {
        var issuer = AddFacts(
            "BANK",
            """
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=117661 NONII=24272
            0000000001-21-000002 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 NII=127554 NONII=22336
            0000000001-21-000003 10-Q 2021-11-04 2021-07-01 2021-09-30 2021 Q3 NII=130146 NONII=25334
            0000000001-23-000002 8-K 2023-02-21 2021-01-01 2021-12-31 2021 FY NII=375361 NONII=98639
            """
                + "\n"
                + RecordedBankStatements.YearFacts
                + (
                    reportedFourth
                        ? "\n0000000001-23-000001 10-K 2023-02-21 2021-10-01 2021-12-31 2021 Q4 NII=20000 NONII=4000"
                        : ""
                )
        );
        await Save();
        var release = Rows(await Series());
        AddStatement(issuer, RecordedBankStatements.Year());
        await Save();

        var periodic = Rows(await Series());
        var quarters = Rows(await Facts().GetFinancialFact("BANK", "revenue", fiscalPeriod: "Q4"));
        var scoped = Rows(
            await Facts()
                .GetFinancialFact(
                    "BANK",
                    "revenue",
                    fromDate: "2021-12-31",
                    toDate: "2021-12-31",
                    fiscalPeriod: "Q4"
                )
        );
        var statement = await StatementRevenue(2021, "Q4");
        periodic.Should().Contain(row => row.Contains("| 2021 | FY | $447,303,000 |"));
        if (reportedFourth)
        {
            periodic
                .Should()
                .ContainSingle(row => row.Contains("| 2021 | Q4 |"))
                .Which.Should()
                .Contain("| $24,000,000 | USD | 10-K | 2023-02-21 | 0000000001-23-000001 |");
            quarters.Should().ContainSingle().Which.Should().Contain("| 2021 | Q4 | $24,000,000 |");
            scoped.Should().ContainSingle().Which.Should().Contain("| 2021 | Q4 | $24,000,000 |");
            statement.Should().Contain("| Revenue | $24,000,000 |");
        }
        else
        {
            release.Should().Contain(row => row.Contains("| 2021 | Q4 | $26,697,000 (derived) |"));
            periodic.Should().NotContain(row => row.Contains("| 2021 | Q4 |"));
            quarters.Should().BeEmpty();
            scoped.Should().BeEmpty();
            statement.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Statement_StatedTotalReplacesTheInputOfAComparativeYearFourth(
        bool yearsFromReports,
        bool reportedFourth
    )
    {
        // Banner's recorded amounts, with the 8-K year made a comparative and the third quarter split
        // across two filings before both parts reappear under the next year's label.
        var issuer = AddFacts(
            "BANK",
            """
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=117661 NONII=24272
            0000000001-21-000002 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 NII=127554 NONII=22336
            0000000001-21-000003 10-Q 2021-11-04 2021-07-01 2021-09-30 2021 Q3 NII=130146
            0000000001-21-000004 10-Q 2021-11-20 2021-07-01 2021-09-30 2021 Q3 NONII=25334
            0000000001-22-000003 10-Q 2022-11-03 2021-07-01 2021-09-30 2022 Q3 NII=130146 NONII=25334
            0000000001-23-000002 8-K 2023-02-21 2021-01-01 2021-12-31 2021 FY NII=375361 NONII=98639
            0000000001-23-000002 8-K 2023-02-21 2022-01-01 2022-12-31 2022 FY NII=394108 NONII=62185
            """
                + "\n"
                + RecordedBankStatements.YearFacts
                + (
                    reportedFourth
                        ? "\n0000000001-23-000001 10-K 2023-02-21 2021-10-01 2021-12-31 2021 Q4 NII=20000 NONII=4000"
                        : ""
                )
        );
        issuer.FiscalYearEndMonth = 12;
        issuer.FiscalYearEndDay = 31;
        issuer.FiscalYearLabelOffset = 0;
        if (yearsFromReports)
            issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        await Save();

        const string obsolete = "$26,697,000";
        var before = Rows(await Series());
        before.Should().Contain(row => row.Contains("| 2021 | FY | $474,000,000 |"));
        if (reportedFourth)
            before.Should().Contain(row => row.Contains("| 2021 | Q4 | $24,000,000 |"));
        else if (yearsFromReports)
            before.Should().NotContain(row => row.Contains("| 2021 | Q4 |"));
        else
            before.Should().Contain(row => row.Contains($"| 2021 | Q4 | {obsolete} (derived) |"));
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
            (await StatementRevenue(2021, "Q4", option: option))
                .Should()
                .Contain(reportedFourth ? "$24,000,000" : obsolete);

        AddStatement(issuer, RecordedBankStatements.Year());
        await Save();

        Rows(await Series()).Should().Contain(row => row.Contains("| 2021 | FY | $447,303,000 |"));
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
        {
            var reads = await Count(async () =>
            {
                var actual = await StatementRevenue(2021, "Q4", option: option);
                if (reportedFourth)
                    actual.Should().Contain("$24,000,000");
                else
                    actual.Should().BeNull();
                return actual;
            });
            reads.Statements.Should().Be(reportedFourth ? 0 : 1);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task AnnualRevenue_ChangeCaptureRefusesOnlyMixedBankBases(
        bool original,
        bool reverse,
        bool earningsRelease
    )
    {
        var netForm = earningsRelease ? "8-K" : "10-K";
        var latestAccession = earningsRelease ? "0000000001-26-000002" : "0000000001-26-000001";
        var netTag = earningsRelease ? "" : " REV=91697";
        var filings = reverse
            ? $"""
                0000000001-21-000001 10-K 2021-03-29 2020-01-01 2020-12-31 2020 FY NII=44510 NONII=56824 IE=9950 REV=111284
                0000000001-24-000001 10-K 2024-03-15 2022-01-01 2022-12-31 2022 FY NII=104567 NONII=48092 IE=17085 REV=152659
                0000000001-26-000001 10-K 2026-03-12 2024-01-01 2024-12-31 2024 FY NII=78661 NONII=13573 IE=81659 REV=92234
                {latestAccession} {netForm} 2026-03-12 2025-01-01 2025-12-31 2025 FY NII=78861 NONII=12836 IE=58912{netTag}
                """
            : $"""
                0000000001-23-000001 {netForm} 2023-03-06 2020-01-01 2020-12-31 2020 FY NII=104749 NONII=29795 IE=18219
                0000000001-24-000001 10-K 2024-03-04 2021-01-01 2021-12-31 2021 FY NII=118205 NONII=32850 REV=151055
                0000000001-25-000001 10-K 2025-02-28 2022-01-01 2022-12-31 2022 FY NII=141407 NONII=27281 IEO=16133 REV=184821
                0000000001-26-000001 10-K 2026-02-27 2024-01-01 2024-12-31 2024 FY NII=157307 NONII=28954 IEO=126809 REV=313070
                0000000001-26-000001 10-K 2026-02-27 2025-01-01 2025-12-31 2025 FY NII=195576 NONII=31270 IEO=130611 REV=357457
                """;
        AddFacts("BANK", filings);
        await Save();

        using var capture = McpResultCapture.Begin();
        var history = await Facts()
            .GetFinancialFact(
                "BANK",
                "revenue",
                fiscalPeriod: "FY",
                asOriginallyReported: original
            );
        var rows = capture
            .Get<FinancialFactHistoryCapture>()
            .Rows.ToDictionary(row => row.FiscalYear);
        rows[2020].Value.Should().Be(reverse ? 111_284_000m : 134_544_000m);
        rows[2022].Value.Should().Be(reverse ? 152_659_000m : 184_821_000m);
        rows[2025].Value.Should().Be(reverse ? 91_697_000m : 357_457_000m);
        rows[reverse ? 2025 : 2020].Form.Should().Be(netForm);
        rows[2025].FiveYearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        rows[2025].YearChangeRefusal.Should().BeNull();
        history.Should().Contain("annual revenue before and after interest expense");
        if (!reverse)
            rows[2022].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
    }

    [Theory]
    [InlineData(true, 40573, "2022-05-09", "0000000001-22-000001")]
    [InlineData(false, 39490, "2023-05-09", "0000000001-23-000001")]
    public async Task PeriodRevenue_AFiledNetQuarterCanBeReadBesideTheGrossSeries(
        bool original,
        int thousands,
        string filed,
        string accession
    )
    {
        var issuer = AddFacts(
            "BASIS",
            """
            0000000001-22-000001 10-Q 2022-05-09 2022-01-01 2022-03-31 2022 Q1 NII=31355 NONII=9218 GROSS=33499 IE=2144 AFTER=29463 PROV2=1892 COST=24137 FEE2=2877
            0000000001-23-000002 10-K 2023-03-06 2022-01-01 2022-12-31 2022 FY NII=141407 NONII=27420
            0000000001-23-000001 10-Q 2023-05-09 2022-01-01 2022-03-31 2022 Q1 NII=31355 NONII=8135 GROSS=33499 IE=2144 AFTER=28638 PROV2=2717 COST=22229 FEE2=1794
            0000000001-25-000001 10-K 2025-02-28 2022-01-01 2022-12-31 2022 FY NII=141407 NONII=27281 GROSS=157540 IEO=16133 AFTER=133765 PROV2=7642 COST=92970 REV=184821
            """
        );
        AddSignedFiling(
            issuer,
            "0000000001-25-000001",
            new(2025, 2, 28),
            reportEnd: new(2024, 12, 31)
        );
        await Save();
        var concepts = new FinancialConceptRepository(Reads);
        var refs = await concepts.Resolve(
            [FactTaxonomy.UsGaap],
            ["Revenues", "RevenueFromContractWithCustomerIncludingAssessedTax"]
        );
        var (_, before) = await ReadAsOf(new(2025, 2, 27));
        var fallback = before.Single(row => row.FiscalPeriod == SecFiscalPeriod.FullYear);
        (fallback.Value, fallback.FiledDate).Should().Be((168_827_000m, new DateOnly(2023, 3, 6)));
        var (parts, rows) = await ReadAsOf(new(2025, 2, 28));
        rows.Should().ContainSingle().Which.Value.Should().Be(184_821_000m);
        var separate = parts
            .ReadQuartersOnAnotherBasis(rows, original)
            .Should()
            .ContainSingle()
            .Which;
        separate.Revenue.Value.Should().Be(thousands * 1_000m);
        separate.Revenue.FiledDate.Should().Be(DateOnly.Parse(filed));
        separate.Revenue.AccessionNumber.Should().Be(accession);
        separate.Revenue.PeriodEnd.Should().Be(new DateOnly(2022, 3, 31));
        separate.NetInterestIncome.AccessionNumber.Should().Be(accession);
        separate.NoninterestIncome.AccessionNumber.Should().Be(accession);
        separate.NetInterestIncome.Value.Should().Be(31_355_000m);
        separate
            .NetInterestIncome.Value.Should()
            .Be(separate.Revenue.Value - separate.NoninterestIncome.Value);
        separate.AnnualRevenue.Value.Should().Be(184_821_000m);

        foreach (var bounded in new[] { false, true })
        {
            using var capture = McpResultCapture.Begin();
            var history = await Facts()
                .GetFinancialFact(
                    "BASIS",
                    "revenue",
                    fromDate: bounded ? "2022-01-01" : null,
                    toDate: bounded ? "2022-12-31" : null,
                    asOriginallyReported: original
                );
            var annual = capture
                .Get<FinancialFactHistoryCapture>()
                .Rows.Should()
                .ContainSingle()
                .Which;
            (annual.Value, annual.Filed)
                .Should()
                .Be((184_821_000m, (DateOnly?)new DateOnly(2025, 2, 28)));
            history.Should().Contain("reported on different bases");
            if (original)
                history.Should().Contain("later report (period ended 2024-12-31)");
        }
        var firstQuarter = await Facts()
            .GetFinancialFact(
                "BASIS",
                "revenue",
                fromDate: "2022-01-01",
                toDate: "2022-12-31",
                fiscalPeriod: "Q1",
                asOriginallyReported: original
            );
        firstQuarter
            .Should()
            .Contain("reported on different bases")
            .And.NotContain("$40,573,000")
            .And.NotContain("$39,490,000");

        async Task<(BankTopLineFacts.Components Parts, List<FinancialFact> Rows)> ReadAsOf(
            DateOnly date
        )
        {
            var known = new StatementFactRepository(Reads).KnownOn(date);
            var components = await BankTopLineFacts.Load(known, concepts, issuer.Id);
            return (
                components,
                await BankRevenueSeries.Read(
                    known,
                    components,
                    refs,
                    ComparableRevenueTotals.None,
                    issuer.Id,
                    firstFiled: null,
                    yearsFromReports: issuer.FiscalYearsFromReports,
                    asOriginallyReported: original
                )
            );
        }
    }

    [Theory]
    [InlineData(true, 162_028)]
    [InlineData(true, 163_028)]
    [InlineData(false, 162_028)]
    [InlineData(false, 163_028)]
    public async Task Tools_AStatementTotalAndAQuarterFirstFiled_UseTheStatementTotalFirst(
        bool printed,
        int firstFiled
    )
    {
        await SeedRestatedQuarter(printed, firstFiled);
        var own = await Reads
            .Set<Document>()
            .SingleOrDefaultAsync(d => d.AccessionNumber == QuarterReport);
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
        {
            using var captured = McpResultCapture.Begin();
            await Facts(option).GetFinancialFact("BANK", "revenue");
            var history = captured
                .Get<FinancialFactHistoryCapture>()
                .Rows.SingleOrDefault(r => r.FiscalYear == 2023 && r.Period == SecFiscalPeriod.Q4);
            await Statements(option).GetFinancialStatement("BANK", "income", 2023, "Q4");
            var line = captured
                .Get<FinancialStatementCapture>()
                ?.Lines.SingleOrDefault(r => r.Concept == "revenue");
            if (printed)
            {
                foreach (var fact in new[] { history, line?.Fact })
                {
                    fact.Should().NotBeNull();
                    (fact.Value, fact.Filed, fact.DocumentId, fact.AsFirstFiled)
                        .Should()
                        .Be(
                            (
                                162_028_000m,
                                (DateOnly?)new DateOnly(2024, 2, 14),
                                (Guid?)own.Id,
                                false
                            )
                        );
                }
            }
            else if (option != null)
            {
                history.Should().NotBeNull("the fact history shows the quarter as first filed");
                line.Should().NotBeNull("the statement shows the quarter as first filed");
                foreach (var fact in new[] { history, line.Fact })
                    (fact.Value, fact.AsFirstFiled).Should().Be((firstFiled * 1_000m, true));
            }
            else
            {
                history.Should().BeNull();
                line.Should().BeNull();
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetFinancialFact_TheCompletedReadingDecidesWhichNotedFigureFills(bool printed)
    {
        await SeedRestatedQuarter(printed, 163_028);
        var noted = new NotedFourthQuarter();
        var off = Facts(noted: noted);
        var on = Facts(new AsFirstFiledRevenueQuarterOptIn(), noted);
        var current = await off.GetFinancialFact("BANK", "revenue");
        var asked = await on.GetFinancialFact("BANK", "revenue");
        foreach (var table in new[] { current, asked })
        {
            var quarter = Rows(table).Single(row => row.Contains("| 2023 | Q4 |"));
            quarter.Should().Contain(printed ? "$162,028,000" : "$77,000,000");
            table.Should().Contain("| 2022 | Q3 | $162,028,000 |");
        }
        var empty = await off.GetFinancialFact("BANK", "revenue", form: "20-F");
        empty.Should().StartWith("No 'revenue' data found").And.Contain("to 2023-12-31");
        (await on.GetFinancialFact("BANK", "revenue", form: "20-F")).Should().Be(empty);
        var statement = await Statements(new AsFirstFiledRevenueQuarterOptIn(), noted: noted)
            .GetFinancialStatement("BANK", "income", 2023, "Q4");
        statement
            .Should()
            .Contain(printed ? "| Revenue | $162,028,000 |" : "| Revenue | $77,000,000 |");
    }

    [Fact]
    public async Task Tools_AHostReplacesTheAnnualReading_KeepThePrintedQuarter()
    {
        var issuer = await SeedRestatedQuarter(true, 163_028);
        var host = new FakeAnnualFactsReader().States(
            issuer.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2023, 601_000_000m) with
            {
                FinancialConceptId = BankTopLine.ConceptId,
            }
        );
        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
        {
            var series = await Facts(option, annual: host).GetFinancialFact("BANK", "revenue");
            Rows(series)
                .Should()
                .ContainSingle(row => row.Contains("| 2023 | Q4 | $162,028,000 |"));
            (await Statements(option, host).GetFinancialStatement("BANK", "income", 2023, "Q4"))
                .Should()
                .Contain("| Revenue | $162,028,000 |");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetFinancialStatement_ADerivedQuarterFirstFiledFillsTheLine_ClearsTheComponentNote(
        bool standardTag
    )
    {
        var component = standardTag
            ? "REV=11449 NONII=1000 ALT=15585 GROSS=150000 IE=3557"
            : "FEE2=11449";
        var rows = $"""
            0000000001-23-000001 10-Q 2023-05-10 2023-01-01 2023-03-31 2023 Q1 REV=20000
            0000000001-23-000002 10-Q 2023-08-10 2023-04-01 2023-06-30 2023 Q2 REV=25000
            0000000001-23-000003 10-Q 2023-11-10 2023-07-01 2023-09-30 2023 Q3 REV=25000
            {QuarterReport} 10-K 2024-02-14 2023-01-01 2023-12-31 2023 FY REV=100013
            0000000001-25-000001 10-K 2025-02-14 2023-01-01 2023-12-31 2023 FY REV=90000
            0000000001-25-000001 10-K 2025-02-14 2024-01-01 2024-12-31 2024 FY REV=110000
            {FourthQuarterFacts} {component}
            """;
        var issuer = await Seed(rows);
        await SaveRelease(issuer, 30_013, 100_013);
        const string feeNote = "Revenue is left out although the filing tags some";
        (await Statements().GetFinancialStatement("BANK", "income", 2023, "Q4"))
            .Should()
            .Contain(feeNote);
        (
            await Statements(new AsFirstFiledRevenueQuarterOptIn())
                .GetFinancialStatement("BANK", "income", 2023, "Q4")
        )
            .Should()
            .Contain("| Revenue | $30,013,000 |")
            .And.Contain("Derived quarter (as first filed)")
            .And.NotContain(feeNote);
    }

    [Theory]
    [InlineData("Q4")]
    [InlineData("H2")]
    public async Task History_ReplacingTheReleaseYearRemovesItsRequestedRemainder(string period)
    {
        var releaseYear =
            "0000000001-23-000002 8-K 2023-02-21 2021-01-01 2021-12-31 2021 FY NII=375361 NONII=98639";
        var inputs =
            period == "Q4"
                ? """
                    0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=117661 NONII=24272
                    0000000001-21-000002 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 NII=127554 NONII=22336
                    0000000001-21-000003 10-Q 2021-11-04 2021-07-01 2021-09-30 2021 Q3 NII=130146 NONII=25334
                    """
                : """
                    0000000001-21-000002 6-K 2021-08-05 2020-01-01 2020-06-30 2020 Q2 NII=238838 NONII=46885 NI=40000
                    0000000001-21-000002 6-K 2021-08-05 2021-01-01 2021-06-30 2021 Q2 NII=245215 NONII=46608 NI=42000
                    """;
        var year = RecordedBankStatements
            .YearFacts.Split('\n')
            .Single(row => row.Contains(" 2021 FY "));
        var issuer = AddFacts("BANK", inputs + "\n" + releaseYear + "\n" + year);
        await Save();
        Task<string> Scoped(AsFirstFiledRevenueQuarterOptIn option) =>
            Facts(option)
                .GetFinancialFact(
                    "BANK",
                    "revenue",
                    fromDate: "2021-12-31",
                    toDate: "2021-12-31",
                    fiscalPeriod: period
                );
        Rows(await Scoped(null))
            .Should()
            .ContainSingle(row => row.Contains($"| 2021 | {period} |"));
        AddStatement(issuer, RecordedBankStatements.Year());
        await Save();

        var option = new AsFirstFiledRevenueQuarterOptIn(true);
        var reported = await Scoped(null);
        Rows(reported).Should().BeEmpty();
        reported.Should().NotContain("$447,303,000");
        (await Scoped(option)).Should().Be(reported);
        if (period == "Q4")
        {
            var repository = new StatementFactRepository(Reads);
            var concepts = new FinancialConceptRepository(Reads);
            var series = await BankRevenueSeries.LoadWithReplacedYears(
                repository,
                await BankTopLineFacts.Load(repository, concepts, issuer.Id),
                [],
                ComparableRevenueTotals.None,
                issuer.Id,
                FirstFiledReleaseChecks.ToLookUp,
                statements: repository.GetReportedStatements(),
                AnnualFactRows.Empty,
                row => row.FiscalYear == 2021 && row.FiscalPeriod == SecFiscalPeriod.Q4,
                yearsFromReports: issuer.FiscalYearsFromReports
            );
            series.ReplacedYears.Should().Contain(2021);
            series.Today.Should().NotContain(row => row.FiscalPeriod == SecFiscalPeriod.Q4);
            series
                .WithFirstFiled.Should()
                .NotContain(row => row.FiscalPeriod == SecFiscalPeriod.Q4);
            foreach (var reading in new[] { null, option })
                (await Statements(reading).GetFinancialStatement("BANK", "income", 2021, "Q4"))
                    .Should()
                    .NotContain("| Revenue |");
        }
    }

    [Fact]
    public async Task Tools_AReleaseThatSuppressesANoteLeavesTheIndependentlyProvenQuarter()
    {
        var issuer = await SeedRestatedQuarter(false, 163_028);
        var doc = FactDocumentSeed.Filing(issuer, DocumentType.EightK, "Earnings release");
        doc.ReportingDate = new DateOnly(2024, 2, 1);
        doc.AccessionNumber = "0000000001-24-000009";
        var read = new ReleaseStatementRead
        {
            Document = doc,
            EquityIssuerId = issuer.Id,
            MatcherVersion = ReleaseStatementRead.CurrentMatcherVersion,
            FigureCount = 1,
        };
        DbContext.Add(read);
        DbContext.Add(
            new ReleaseStatementFigure
            {
                Read = read,
                DocumentId = doc.Id,
                EquityIssuerId = issuer.Id,
                FinancialConcept = Concept("Revenues"),
                PeriodStart = new DateOnly(2023, 10, 2),
                PeriodEnd = new DateOnly(2024, 1, 1),
                FiscalYear = 2023,
                FiscalPeriod = SecFiscalPeriod.Q4,
                FiledDate = doc.ReportingDate,
                Unit = "USD",
                Value = 163_028_000m,
                SourceLine = 10,
                SourceLabel = "Revenue",
            }
        );
        await Save();
        var noted = new NotedFourthQuarter(shifted: true);
        var option = new AsFirstFiledRevenueQuarterOptIn();
        var off = await Facts(noted: noted, preliminary: true).GetFinancialFact("BANK", "revenue");
        var on = await Facts(option, noted, preliminary: true).GetFinancialFact("BANK", "revenue");
        const string preliminaryHeading = "**Preliminary, from the earnings release:";
        const string quarter = "| 2023 | Q4 |";
        off.Should().Contain(preliminaryHeading).And.NotContain("$77,000,000");
        // The preliminary table repeats the fiscal label for the release's own dates.
        var sections = on.Split(preliminaryHeading, StringSplitOptions.None);
        sections.Should().HaveCount(2);
        Rows(sections[0])
            .Should()
            .ContainSingle(row => row.Contains(quarter))
            .Which.Should()
            .Contain("| 2023-10-01 | 2023-12-31 | 2023 | Q4 | $163,028,000")
            .And.Contain("(derived, as first filed)");
        Rows(sections[1])
            .Should()
            .ContainSingle(row => row.Contains(quarter))
            .Which.Should()
            .Contain("| 2023-10-02 | 2024-01-01 | 2023 | Q4 | $163,028,000 | USD |")
            .And.Contain($"| Revenue (line 10) | 2024-02-01 | {doc.Id} |");
        on.Should().NotContain("$77,000,000");
        var statement = await Statements(option, noted: noted, preliminary: true)
            .GetFinancialStatement("BANK", "income", 2023, "Q4");
        var statementSections = statement.Split(preliminaryHeading, StringSplitOptions.None);
        statementSections.Should().HaveCount(2);
        statementSections[0]
            .Split('\n')
            .Should()
            .ContainSingle(row => row.StartsWith("| Revenue |"))
            .Which.Should()
            .Contain("| Revenue | $163,028,000 |")
            .And.Contain("Derived quarter (as first filed)");
        statementSections[1]
            .Split('\n')
            .Should()
            .ContainSingle(row => row.StartsWith("| Revenue |"))
            .Which.Should()
            .Contain($"| Revenue (line 10) | 2024-02-01 | {doc.Id} |");
        var excluded = await Facts(option, noted, preliminary: true)
            .GetFinancialFact("BANK", "revenue", form: "20-F");
        excluded
            .Should()
            .StartWith("No 'revenue' data found")
            .And.NotContain("Preliminary, from the earnings release");
    }

    [Fact]
    public async Task Tools_AQuarterAsFirstFiledKeepsTheDerivedBasisOfOtherQuarters()
    {
        await SeedRestatedQuarter(
            false,
            163_028,
            """
            0000000001-17-000001 10-Q 2017-05-10 2017-01-01 2017-03-31 2017 Q1 NII=12000 NONII=3000
            0000000001-17-000002 10-Q 2017-08-10 2017-04-01 2017-06-30 2017 Q2 NII=12500 NONII=3200
            0000000001-17-000003 10-Q 2017-11-10 2017-07-01 2017-09-30 2017 Q3 NII=13000 NONII=3400
            0000000001-18-000009 10-K 2018-02-14 2017-01-01 2017-12-31 2017 FY NII=52000 NONII=14000
            0000000001-18-000001 10-Q 2018-05-10 2018-01-01 2018-03-31 2018 Q1 NII=13000 NONII=3300
            0000000001-18-000002 10-Q 2018-08-10 2018-04-01 2018-06-30 2018 Q2 NII=13400 NONII=3500
            0000000001-18-000003 10-Q 2018-11-10 2018-07-01 2018-09-30 2018 Q3 NII=14000 NONII=3600
            0000000001-19-000009 10-K 2019-02-14 2018-01-01 2018-12-31 2018 FY NII=55000 NONII=14400
            """
        );
        var option = new AsFirstFiledRevenueQuarterOptIn();
        var current = await CapturedQuarters(null);
        var withFirstFiled = await CapturedQuarters(option);
        current.Should().NotContain(row => row.FiscalYear == 2023);
        var added = withFirstFiled.Should().ContainSingle(row => row.AsFirstFiled).Which;
        (added.FiscalYear, added.Period, added.Value, added.Derived)
            .Should()
            .Be((2023, SecFiscalPeriod.Q4, 163_028_000m, true));

        foreach (var (year, value) in new[] { (2017, 18_900_000m), (2018, 18_600_000m) })
        {
            var baseline = current.Single(row => row.FiscalYear == year);
            (baseline.Value, baseline.Derived, baseline.AsFirstFiled, baseline.Filed)
                .Should()
                .Be((value, true, false, (DateOnly?)new DateOnly(year + 1, 2, 14)));
            var kept = withFirstFiled.Single(row => row.FiscalYear == year);
            kept.Derived.Should().BeTrue("the first-filed option keeps ordinary quarters derived");
            kept.Should().Be(baseline);

            var statement = await CapturedRevenue(null, year);
            statement.Basis.Should().Be("Derived quarter");
            (await CapturedRevenue(option, year)).Should().Be(statement);
        }

        async Task<FinancialFactCaptureRow[]> CapturedQuarters(
            AsFirstFiledRevenueQuarterOptIn reading
        )
        {
            using var capture = McpResultCapture.Begin();
            await Facts(reading).GetFinancialFact("BANK", "revenue");
            return capture
                .Get<FinancialFactHistoryCapture>()
                .Rows.Where(row => row.Period == SecFiscalPeriod.Q4)
                .ToArray();
        }

        async Task<FinancialStatementCaptureLine> CapturedRevenue(
            AsFirstFiledRevenueQuarterOptIn reading,
            int year
        )
        {
            using var capture = McpResultCapture.Begin();
            await Statements(reading).GetFinancialStatement("BANK", "income", year, "Q4");
            return capture
                .Get<FinancialStatementCapture>()
                .Lines.Single(row => row.Concept == "revenue");
        }
    }

    [Fact]
    public async Task Tools_TheFirstFiledOptionLeavesOriginalAndKnowledgeDateReadingsAlone()
    {
        await SeedRestatedQuarter(false, 162_028);
        var option = new AsFirstFiledRevenueQuarterOptIn();
        var original = await Facts()
            .GetFinancialFact("BANK", "revenue", asOriginallyReported: true);
        (await Facts(option).GetFinancialFact("BANK", "revenue", asOriginallyReported: true))
            .Should()
            .Be(original);
        var known = await Statements()
            .GetFinancialStatement("BANK", "income", 2023, "Q4", "2025-02-14");
        (await Statements(option).GetFinancialStatement("BANK", "income", 2023, "Q4", "2025-02-14"))
            .Should()
            .Be(known);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_RecoveredCalendarKeepsTheNoteWhenAnEarlierQuarterIsReadAsFirstFiled(
        bool yearsFromReports
    )
    {
        // The Banner comparative from the replacement test, dated in a separate year so it
        // does not supply the first-filed inputs for the recorded 2023 case.
        await SeedRestatedQuarter(
            false,
            163_028,
            """
            0000000001-17-000001 10-Q 2017-05-05 2017-01-01 2017-03-31 2017 Q1 NII=117661 NONII=24272
            0000000001-17-000002 10-Q 2017-08-05 2017-04-01 2017-06-30 2017 Q2 NII=127554 NONII=22336
            0000000001-17-000003 10-Q 2017-11-04 2017-07-01 2017-09-30 2017 Q3 NII=130146
            0000000001-17-000004 10-Q 2017-11-20 2017-07-01 2017-09-30 2017 Q3 NONII=25334
            0000000001-18-000003 10-Q 2018-11-03 2017-07-01 2017-09-30 2018 Q3 NII=130146 NONII=25334
            0000000001-19-000002 10-K 2019-02-21 2017-01-01 2017-12-31 2017 FY NII=375361 NONII=98639
            0000000001-19-000002 10-K 2019-02-21 2018-01-01 2018-12-31 2018 FY NII=394108 NONII=62185
            """,
            yearsFromReports: yearsFromReports
        );
        var noted = new NotedFourthQuarter(year: 2017);
        var option = new AsFirstFiledRevenueQuarterOptIn();
        var off = await Facts(noted: noted).GetFinancialFact("BANK", "revenue", maxResults: 200);
        var on = await Facts(option, noted).GetFinancialFact("BANK", "revenue", maxResults: 200);
        Rows(off).Should().NotContain(row => row.Contains("| 2023 | Q4 |"));
        Rows(on)
            .Should()
            .Contain(row => row.Contains("| 2023 | Q4 | $163,028,000 (derived, as first filed) |"));
        foreach (var answer in new[] { off, on })
            Rows(answer)
                .Should()
                .ContainSingle(row => row.Contains("| 2017 | Q4 |"))
                .Which.Should()
                .Contain(yearsFromReports ? "$77,000,000" : "$26,697,000 (derived)");

        var filtered = await Facts(option, noted).GetFinancialFact("BANK", "revenue", form: "10-Q");
        Rows(filtered).Should().NotContain(row => row.Contains("(derived"));
        var original = await Facts(option, noted)
            .GetFinancialFact("BANK", "revenue", asOriginallyReported: true);
        Rows(original).Should().NotContain(row => row.Contains("(derived"));
    }

    private const string QuarterReport = "0000000001-24-000001";

    private const string FourthQuarterFacts =
        QuarterReport
        + " 10-K 2024-02-14 2023-10-01 2023-12-31 2023 Q4 "
        + "NII=146443 OPINC=15585 AFTER=140356 COST=95034 PROV2=6087 DOMESTIC=60907";

    private async Task<EquityIssuer> SeedRestatedQuarter(
        bool printed,
        int firstFiled,
        string more = "",
        bool yearsFromReports = false
    )
    {
        var initialInterest = 270_000 + firstFiled;
        var rows = $"""
            0000000001-23-000001 10-Q 2023-05-10 2023-01-01 2023-03-31 2023 Q1 NII=100000 NONII=40000
            0000000001-23-000002 10-Q 2023-08-10 2023-04-01 2023-06-30 2023 Q2 NII=100000 NONII=40000
            0000000001-23-000003 10-Q 2023-11-10 2023-07-01 2023-09-30 2023 Q3 NII=100000 NONII=40000
            {QuarterReport} 10-K 2024-02-14 2023-01-01 2023-12-31 2023 FY NII={initialInterest} NONII=150000
            0000000001-25-000001 10-K 2025-02-14 2023-01-01 2023-12-31 2023 FY NII=500000 NONII=160000
            {FourthQuarterFacts}
            """;
        var issuer = await Seed(
            rows + "\n" + more,
            yearsFromReports,
            filed: printed ? [PrintedFourth()] : []
        );
        await SaveRelease(issuer, firstFiled, 420_000 + firstFiled);
        return issuer;
    }

    private async Task SaveRelease(EquityIssuer issuer, int quarter, int year)
    {
        DbContext.Add(
            new ReleaseStatedRevenue
            {
                EquityIssuerId = issuer.Id,
                PeriodEnd = new DateOnly(2023, 12, 31),
                Version = ReleaseStatedRevenue.CurrentVersion,
                TextsFingerprint = "prior-year-release",
                Unit = "USD",
                Quarter = quarter * 1_000m,
                Year = year * 1_000m,
            }
        );
        await Save();
    }

    private static RecordedBankStatements.Statement PrintedFourth()
    {
        var payload = RecordedBankStatements.Read()[^1].Payload;
        payload.Columns.RemoveRange(1, payload.Columns.Count - 1);
        payload.Columns[0].PeriodEnd = new DateOnly(2023, 12, 31);
        foreach (var row in payload.Rows)
            row.Values.RemoveRange(1, row.Values.Count - 1);
        return new(QuarterReport, DocumentType.TenK, new(2024, 2, 14), new(2023, 12, 31), payload);
    }

    private sealed class NotedFourthQuarter(bool shifted = false, int year = 2023)
        : INotedFigureSource
    {
        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult<IReadOnlyCollection<NotedFigure>>([
                new()
                {
                    Concept = new(FactTaxonomy.UsGaap, "Revenues"),
                    PeriodStart = new DateOnly(year, 10, shifted ? 2 : 1),
                    PeriodEnd = shifted ? new DateOnly(year + 1, 1, 1) : new DateOnly(year, 12, 31),
                    FiscalYear = year,
                    FiscalPeriod = SecFiscalPeriod.Q4,
                    Value = 77_000_000m,
                    Unit = "USD",
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(year + 1, 2, 14),
                    AccessionNumber = "noted",
                    Note = "The host supplies this quarter.",
                    Basis = "Noted",
                    Marker = "(note)",
                },
            ]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Tools_AContradictedPairLeavesRoomOnlyForAnUncontradictedStatementTotal(
        bool contradicted,
        bool yearsFromReports
    )
    {
        const string own = "0000000001-12-000001";
        // The fees' own annual and three quarters leave a $1.2m remainder. The bank's filings identify the
        // fees as a part, while the separate statement column can prove the quarter's revenue.
        var rows =
            """
                0000000001-11-000010 10-Q 2011-05-09 2011-01-01 2011-03-31 2011 Q1 NII=13500 NONII=3500 FEE2=1000
                0000000001-11-000001 10-Q 2011-08-08 2011-04-01 2011-06-30 2011 Q2 FEE2=1000
                0000000001-11-000012 10-Q 2011-11-08 2011-07-01 2011-09-30 2011 Q3 NII=13900 NONII=3600 FEE2=1000
                0000000001-12-000001 10-K 2012-02-14 2011-01-01 2011-12-31 2011 FY NII=170000 NONII=47000 FEE2=4200
                0000000001-12-000001 10-K 2012-02-14 2011-10-01 2011-12-31 2011 Q4 NII=146443 OPINC=15585 AFTER=140356 COST=95034 PROV2=6087 DOMESTIC=60907
                0000000001-12-000019 10-Q 2012-05-09 2011-01-01 2011-03-31 2011 Q1 NII=13500 AFTER=13000 COST=8000
                0000000001-12-000020 10-Q 2012-11-08 2011-07-01 2011-09-30 2011 Q3 NII=14900 AFTER=14500 COST=10000
                0000000001-13-000001 10-K 2013-02-14 2011-01-01 2011-12-31 2011 FY NII=170000 AFTER=160000 COST=130000
                """
            + "\n"
            + RecordedBankQuarters.SplitQuarter;
        if (contradicted)
            rows +=
                "\n0000000001-13-000004 10-K 2013-02-14 2011-10-01 2011-12-31 2011 Q4 NONII=14999";
        var payload = PrintedFourth().Payload;
        payload.Columns[0].PeriodEnd = new DateOnly(2011, 12, 31);
        var issuer = await Seed(
            rows,
            yearsFromReports,
            filed:
            [
                new RecordedBankStatements.Statement(
                    own,
                    DocumentType.TenK,
                    new(2012, 2, 14),
                    new(2011, 12, 31),
                    payload
                ),
            ]
        );

        var repository = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var bank = await BankTopLineFacts.Load(repository, concepts, issuer.Id);
        var without = await BankRevenueSeries.LoadWithReplacedYears(
            repository,
            bank,
            [],
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            statements: null,
            AnnualFactRows.Empty,
            _ => false,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        var with = await BankRevenueSeries.LoadWithReplacedYears(
            repository,
            bank,
            [],
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            statements: null,
            AnnualFactRows.Empty,
            row => row.FiscalYear == 2011 && row.FiscalPeriod == SecFiscalPeriod.Q4,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        without
            .Today.Should()
            .ContainSingle(row => row.FiscalYear == 2011 && row.FiscalPeriod == SecFiscalPeriod.Q2)
            .Which.FiledDate.Should()
            .Be(new DateOnly(2013, 3, 13));
        without.WithheldYears.Should().Contain(row => row.FiscalYear == 2011);
        with.WithheldYears.Select(row => row.FiscalYear)
            .Should()
            .Equal(without.WithheldYears.Select(row => row.FiscalYear));
        with.ReplacedYears.Should().BeEquivalentTo(without.ReplacedYears);
        with.Today.Any(row => row.FiscalYear == 2011 && row.FiscalPeriod == SecFiscalPeriod.Q4)
            .Should()
            .Be(!contradicted);
        (await Statements().GetFinancialStatement("BANK", "income", 2011, "Q4", asOf: "2012-02-13"))
            .Should()
            .NotContain("$162,028,000");
        (await StatementRevenue(2011, "Q4", "2012-02-14"))
            .Should()
            .Contain("| Revenue | $182,784,000 | USD | Derived quarter |");
        var afterQuarterEvidence = await StatementRevenue(2011, "Q4", "2013-03-13");
        if (contradicted)
            afterQuarterEvidence.Should().BeNull();
        else
            afterQuarterEvidence.Should().Contain("| Revenue | $162,028,000 |");

        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
        {
            var series = await Facts(option).GetFinancialFact("BANK", "revenue");
            var statement = await Statements(option)
                .GetFinancialStatement("BANK", "income", 2011, "Q4");
            if (contradicted)
            {
                Rows(series).Should().NotContain(row => row.Contains("| 2011 | Q4 |"));
                statement.Should().NotContain("| Revenue |");
            }
            else
            {
                Rows(series)
                    .Should()
                    .ContainSingle(row => row.Contains("| 2011 | Q4 | $162,028,000 |"));
                statement.Should().Contain("| Revenue | $162,028,000 |");
            }
        }
    }

    // A directly verified negative bank quarter beside a smaller fee tag and a restated positive bank year
    // stays protected like a stated total and shows as on main under both first-filed settings.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_ADirectlyVerifiedNegativeBankQuarterBesideASmallerTag_ShowsAsOnMain(
        bool yearsFromReports
    )
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 NII=43592 NONII=4526 FEE2=1600
            0000000001-24-000002 10-Q 2024-08-05 2024-04-01 2024-06-30 2024 Q2 NII=43592 NONII=4526 FEE2=1500
            0000000001-24-000003 10-Q 2024-11-05 2024-07-01 2024-09-30 2024 Q3 NII=43592 NONII=4525 FEE2=1667
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-57445 FEE2=6947
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}
            0000000001-26-000001 10-K 2026-03-06 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-58000 FEE2=6947
            """
        );
        if (yearsFromReports)
            PlaceYearsFromReports(issuer);
        AddSignedFiling(issuer);
        await Save();
        (await Statements().GetFinancialStatement("BANK", "income", 2024, "Q4", asOf: "2025-03-10"))
            .Should()
            .NotContain("-$19,787,000");
        (await StatementRevenue(2024, "Q4", "2025-03-11")).Should().Contain("-$19,787,000");

        var repository = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var bank = await BankTopLineFacts.Load(repository, concepts, issuer.Id);
        var without = await BankRevenueSeries.LoadWithReplacedYears(
            repository,
            bank,
            [],
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            statements: null,
            AnnualFactRows.Empty,
            _ => false,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        var with = await BankRevenueSeries.LoadWithReplacedYears(
            repository,
            bank,
            [],
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            statements: null,
            AnnualFactRows.Empty,
            row => row.FiscalYear == 2024 && row.FiscalPeriod == SecFiscalPeriod.Q4,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        without.WithheldYears.Should().Contain(row => row.FiscalYear == 2024);
        with.WithheldYears.Select(row => row.FiscalYear)
            .Should()
            .Equal(without.WithheldYears.Select(row => row.FiscalYear));
        var quarter = with
            .Today.Should()
            .ContainSingle(row => row.FiscalYear == 2024 && row.FiscalPeriod == SecFiscalPeriod.Q4)
            .Which;
        quarter.Value.Should().Be(-19_787_000m);
        BankSumProof.IsVerifiedNegativeRevenue(quarter).Should().BeTrue();

        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn(true) })
        {
            var series = await Facts(option).GetFinancialFact("BANK", "revenue");
            var statement = await Statements(option)
                .GetFinancialStatement("BANK", "income", 2024, "Q4");
            Rows(series)
                .Should()
                .ContainSingle(row =>
                    row.Contains(
                        $"| 2024 | Q4 | -$19,787,000 | USD | 10-K | 2025-03-11 | {SignedAccession} |"
                    )
                );
            statement
                .Should()
                .Contain("| Revenue | -$19,787,000 | USD | Reported | 2024-10-01 | 2024-12-31 |")
                .And.NotContain("$2,180,000");
        }
    }

    private Task<string> Series(bool original = false) =>
        Facts()
            .GetFinancialFact("BANK", "revenue", maxResults: 200, asOriginallyReported: original);

    private static List<string> Rows(string table) =>
        [.. table.Split('\n').Where(line => line.StartsWith("| 20"))];

    private async Task<string> StatementRevenue(
        int year,
        string period,
        string knownOn = null,
        AsFirstFiledRevenueQuarterOptIn option = null
    ) =>
        (await Statements(option).GetFinancialStatement("BANK", "income", year, period, knownOn))
            .Split('\n')
            .SingleOrDefault(line => line.StartsWith("| Revenue |"));

    private async Task<(int All, int Statements)> Count(Func<Task<string>> read)
    {
        _commands.Texts.Clear();
        await read();
        return (
            _commands.Texts.Count,
            _commands.Texts.Count(StatementCommands.LoadsStatements)
        );
    }

    private async Task<EquityIssuer> Seed(
        string more = "",
        bool yearsFromReports = false,
        params RecordedBankStatements.Statement[] filed
    )
    {
        var issuer = AddFacts("BANK", RecordedBankStatements.Facts + "\n" + more);
        if (yearsFromReports)
            PlaceYearsFromReports(issuer);
        foreach (var own in RecordedBankStatements.Read().Concat(filed))
            AddStatement(issuer, own);
        await Save();
        return issuer;
    }

    private static void PlaceYearsFromReports(EquityIssuer issuer)
    {
        issuer.FiscalYearEndMonth = 12;
        issuer.FiscalYearEndDay = 31;
        issuer.FiscalYearLabelOffset = 0;
        issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        issuer.FiscalYearsFromReports.Should().BeTrue();
    }

    private ReportedFinancialStatement AddStatement(
        EquityIssuer issuer,
        RecordedBankStatements.Statement own,
        bool hasScope = true
    )
    {
        var document = FactDocumentSeed.Filing(issuer, own.Form, "Statements of operations");
        document.AccessionNumber = own.Accession;
        document.ReportingDate = own.Filed;
        document.ReportingForDate = own.PeriodEnd;
        DbContext.Add(document);
        var statement = new ReportedFinancialStatement
        {
            EquityIssuerId = issuer.Id,
            Document = document,
            AccessionNumber = own.Accession,
            Kind = ReportedStatementKind.Income,
            RoleUri = "http://bank.example/role/Operations",
            RoleShortName = hasScope ? RecordedBankStatements.Statement.Title : "",
            FiscalYear = own.PeriodEnd.Year,
            FiscalPeriod = (SecFiscalPeriod)(own.PeriodEnd.Month / 3 % 4),
            PrimaryPeriodEnd = own.PeriodEnd,
            Form = own.Form,
            FiledDate = own.Filed,
            Currency = hasScope ? RecordedBankStatements.Statement.Currency : null,
            Scale = RecordedBankStatements.Statement.Scale,
            Payload = JsonSerializer.Serialize(own.Payload),
        };
        DbContext.Add(statement);
        return statement;
    }

    private async Task SeedOrdinaryBank()
    {
        AddFacts(
            "PLAIN",
            "0000000002-22-000001 10-Q 2022-11-03 2022-07-01 2022-09-30 2022 Q3 "
                + "NII=146443 NONII=15585 AFTER=140356 COST=95034 PROV2=6087 DOMESTIC=60907"
        );
        await Save();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task RevenueReaders_AFullyReconciledNegativeQuarterKeepsItsFiling(
        bool feeRemainder,
        bool matchingDocument
    )
    {
        const string accession = "0000000001-25-000001";
        const string fees = """

            0000000001-24-000001 10-Q 2024-11-05 2024-01-01 2024-09-30 2024 Q3 NII=130776 NONII=13577 FEE2=4767
            0000000001-25-000001 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-57445 FEE2=6947
            0000000001-26-000001 10-K 2026-03-06 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-57445 FEE2=6947
            """;
        var issuer = AddFacts(
            "BANK",
            $"{accession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 "
                + "GROSS=120040 IE=68805 NII=51235 NONII=-71022 PROV3=6440 COST=45630 PRETAX2=-71857 TAX=-22612 NI=-49245"
                + (feeRemainder ? fees : "")
        );
        var document = FactDocumentSeed.Filing(issuer, DocumentType.TenK, "Income statement");
        document.AccessionNumber = accession;
        document.ReportingDate = matchingDocument
            ? new DateOnly(2025, 3, 11)
            : new DateOnly(2025, 3, 12);
        document.ReportingForDate = new DateOnly(2024, 12, 31);
        DbContext.Add(document);
        foreach (
            var fact in DbContext
                .Set<FinancialFact>()
                .Local.Where(f => f.EquityIssuerId == issuer.Id && f.AccessionNumber == accession)
        )
            fact.Document = document;
        await Save();

        var statement = await Statements().GetFinancialStatement("BANK", "income", 2024, "Q4");
        if (!matchingDocument)
        {
            statement.Should().NotContain("| Revenue | -$19,787,000 |");
            (await Series()).Should().NotContain("-$19,787,000");
            return;
        }
        statement
            .Should()
            .Contain(
                $"| Revenue | -$19,787,000 | USD | Reported | 2024-10-01 | 2024-12-31 | 10-K | 2025-03-11 | {document.Id} |"
            );
        statement.Should().NotContain("$2,180,000");
        (await Series())
            .Should()
            .Contain($"| 2024 | Q4 | -$19,787,000 | USD | 10-K | 2025-03-11 | {accession} |");
        (await Series(original: true))
            .Should()
            .Contain($"| 2024 | Q4 | -$19,787,000 | USD | 10-K | 2025-03-11 | {accession} |");
        (await StatementRevenue(2024, "Q4", "2025-03-10")).Should().BeNull();
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2024, "Q4"))
            .Should()
            .Contain("| -$19,787,000 | USD | 2024-12-31 | 10-K | 2025-03-11 |");
    }

    private const string SignedLines =
        "GROSS=120040 IE=68805 NII=51235 NONII=-71022 PROV3=6440 COST=45630 PRETAX2=-71857 TAX=-22612 NI=-49245";
    private const string SignedAccession = "0000000001-25-000001";

    [Fact]
    public async Task SignedRevenue_FiledFeesDoNotCoverTheProvedYearOrQuarter()
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 FEE2=1600
            0000000001-24-000002 10-Q 2024-08-05 2024-04-01 2024-06-30 2024 Q2 FEE2=1500
            0000000001-24-000003 10-Q 2024-11-05 2024-07-01 2024-09-30 2024 Q3 FEE2=1667
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY GROSS=360120 IE=206415 NII=153705 NONII=-213066 PROV3=19320 COST=136890 PRETAX2=-215571 TAX=-67836 NI=-147735 FEE2=6947
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}
            """
        );
        AddSignedFiling(issuer);
        await Save();
        var series = await Series();
        series
            .Should()
            .Contain("| 2024 | FY | -$59,361,000 |")
            .And.Contain("| 2024 | Q4 | -$19,787,000 |")
            .And.Contain("| 2024 | Q1 | $1,600,000 |")
            .And.NotContain("$2,180,000");
        (await StatementRevenue(2024, "FY")).Should().StartWith("| Revenue | -$59,361,000 |");
        (await StatementRevenue(2024, "Q4")).Should().StartWith("| Revenue | -$19,787,000 |");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2024, "FY"))
            .Should()
            .Contain("| -$59,361,000 |");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2024, "Q4"))
            .Should()
            .Contain("| -$19,787,000 |");
    }

    [Theory]
    [InlineData("none", false, true)]
    [InlineData("empty", false, true)]
    [InlineData("bank", false, true)]
    [InlineData("fee", false, true)]
    [InlineData("other", false, false)]
    [InlineData("unknown", false, false)]
    [InlineData("none", true, false)]
    [InlineData("empty", true, true)]
    [InlineData("bank", true, true)]
    public async Task SignedRevenue_StatementAndHistoryUseTheDisplayedAnnualBasis(
        string basis,
        bool hasNativeYear,
        bool showsLoss
    )
    {
        // The signed filing and fee remainder are the same columns as the recorded negative-quarter case.
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-11-05 2024-01-01 2024-09-30 2024 Q3 NII=130776 NONII=13577 FEE2=4767
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-57445 FEE2=6947
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}
            0000000001-26-000001 10-K 2026-03-06 2024-01-01 2024-12-31 2024 FY NII=182011 NONII=-57445 FEE2=6947
            """
                + (
                    hasNativeYear
                        ? "\n0000000001-26-000002 10-K 2026-03-06 2024-01-01 2024-12-31 2024 FY REV=200000"
                        : ""
                )
        );
        AddSignedFiling(issuer);
        var concept = basis switch
        {
            "bank" => BankTopLine.ConceptId,
            "fee" => Concept(RecordedBankQuarters.Tags["FEE2"]).Id,
            "other" => Concept("Revenues").Id,
            _ => (Guid?)null,
        };
        await Save();

        var host = basis switch
        {
            "none" => null,
            "empty" => new FakeAnnualFactsReader().States(issuer.Id, AnnualFactsMetric.Revenue),
            _ => new FakeAnnualFactsReader().States(
                issuer.Id,
                AnnualFactsMetric.Revenue,
                FakeAnnualFactsReader.Figure(2024, 125_000_000m) with
                {
                    FinancialConceptId = concept,
                }
            ),
        };
        var facts = await Facts(annual: host).GetFinancialFact("BANK", "revenue");
        var statement = await Statements(annual: host)
            .GetFinancialStatement("BANK", "income", 2024, "Q4");

        if (showsLoss)
        {
            facts.Should().Contain("| 2024 | Q4 | -$19,787,000 |");
            statement.Should().Contain("| Revenue | -$19,787,000 |").And.NotContain("$2,180,000");
        }
        else
        {
            facts.Should().NotContain("-$19,787,000");
            statement.Should().NotContain("-$19,787,000");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedRevenue_AQuarterRequestCannotRestoreTheProvedLossYearsFeeRemainder(
        bool yearsFromReports
    )
    {
        // Keep the recorded year and its fees. There is deliberately no filed Q4 revenue.
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 FEE2=1600 NI=-19000
            0000000001-24-000002 10-Q 2024-08-05 2024-04-01 2024-06-30 2024 Q2 FEE2=1500 NI=-19000
            0000000001-24-000003 10-Q 2024-11-05 2024-07-01 2024-09-30 2024 Q3 FEE2=1667 NI=-19000
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY GROSS=360120 IE=206415 NII=153705 NONII=-213066 PROV3=19320 COST=136890 PRETAX2=-215571 TAX=-67836 NI=-147735 FEE2=6947
            """
        );
        if (yearsFromReports)
        {
            issuer.FiscalYearEndMonth = 12;
            issuer.FiscalYearEndDay = 31;
            issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        }
        await Save();
        (await Series()).Should().Contain("| 2024 | Q4 | $2,180,000 (derived) |");
        AddSignedFiling(issuer);
        await Save();
        (await Series())
            .Should()
            .Contain("| 2024 | FY | -$59,361,000 |")
            .And.NotContain("$2,180,000");

        var empty = new FakeAnnualFactsReader().States(issuer.Id, AnnualFactsMetric.Revenue);
        (await Facts(annual: empty).GetFinancialFact("BANK", "revenue", fiscalPeriod: "FY"))
            .Should()
            .NotContain("-$59,361,000");
        (await Statements(annual: empty).GetFinancialStatement("BANK", "income", 2024, "FY"))
            .Should()
            .NotContain("-$59,361,000");

        foreach (var option in new[] { null, new AsFirstFiledRevenueQuarterOptIn() })
        {
            var scoped = await Facts(option)
                .GetFinancialFact(
                    "BANK",
                    "revenue",
                    fromDate: "2024-10-01",
                    toDate: "2024-12-31",
                    fiscalPeriod: "Q4"
                );
            scoped.Should().NotContain("$2,180,000").And.NotContain("-$59,361,000");
            (await StatementRevenue(2024, "Q4", option: option)).Should().BeNull();
        }
    }

    [Fact]
    public async Task SignedRevenue_AQuarterRequestCannotRestoreTheProvedLossYearsFeeRemainderWhenAQuarterIsFiled()
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY GROSS=360120 IE=206415 NII=153705 NONII=-213066 PROV3=19320 COST=136890 PRETAX2=-215571 TAX=-67836 NI=-147735
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 NII=51000 NONII=4000
            """
        );
        await Save();
        (await Series()).Should().Contain("| 2024 | Q4 | $55,000,000 |");
        AddSignedFiling(issuer);
        await Save();

        (await Series())
            .Should()
            .Contain("| 2024 | FY | -$59,361,000 |")
            .And.Contain("| 2024 | Q4 | $55,000,000 |");
        (await Facts().GetFinancialFact("BANK", "revenue", fiscalPeriod: "Q4"))
            .Should()
            .Contain("| 2024 | Q4 | $55,000,000 |")
            .And.NotContain("-$59,361,000");
        (await StatementRevenue(2024, "Q4")).Should().StartWith("| Revenue | $55,000,000 |");
    }

    [Fact]
    public async Task SignedRevenue_AQuarterRequestCannotRestoreTheProvedLossYearsFeeRemainderAcrossVintages()
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 FEE2=1600 NI=-19000
            0000000001-24-000002 10-Q 2024-08-05 2024-04-01 2024-06-30 2024 Q2 FEE2=1500 NI=-19000
            0000000001-24-000003 10-Q 2024-11-05 2024-07-01 2024-09-30 2024 Q3 FEE2=1667 NI=-19000
            0000000001-25-000002 10-K 2025-03-01 2024-01-01 2024-12-31 2024 FY FEE2=6947 NI=-147735
            {SignedAccession} 10-K 2025-03-11 2024-01-01 2024-12-31 2024 FY GROSS=360120 IE=206415 NII=153705 NONII=-213066 PROV3=19320 COST=136890 PRETAX2=-215571 TAX=-67836 NI=-147735 FEE2=7947
            """
        );
        DbContext.Add(
            new ReleaseStatedRevenue
            {
                EquityIssuerId = issuer.Id,
                PeriodEnd = new DateOnly(2024, 12, 31),
                Version = ReleaseStatedRevenue.CurrentVersion,
                TextsFingerprint = "fee-remainder-as-first-filed",
                Unit = "USD",
                Quarter = 2_180_000m,
                Year = 6_947_000m,
            }
        );
        await Save();
        var option = new AsFirstFiledRevenueQuarterOptIn();
        (await Facts().GetFinancialFact("BANK", "revenue", fiscalPeriod: "Q4"))
            .Should()
            .NotContain("(derived, as first filed)");
        (await Facts(option).GetFinancialFact("BANK", "revenue", fiscalPeriod: "Q4"))
            .Should()
            .Contain("$2,180,000 (derived, as first filed)");

        AddSignedFiling(issuer);
        await Save();

        (await Facts(option).GetFinancialFact("BANK", "revenue", fiscalPeriod: "Q4"))
            .Should()
            .NotContain("$2,180,000")
            .And.NotContain("-$59,361,000");
        (await StatementRevenue(2024, "Q4", option: option)).Should().BeNull();
    }

    [Fact]
    public async Task SignedRevenue_AProvedLossReplacesTheInputOfAPrivateFourth()
    {
        // The recorded loss and fee columns are dated in a later 10-K, which expressly
        // identifies FY2024 as a comparative. Its third quarter carries the next year's label.
        const string comparative = "0000000001-26-000001";
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 FEE2=1600
            0000000001-24-000002 10-Q 2024-08-05 2024-04-01 2024-06-30 2024 Q2 FEE2=1500
            0000000001-25-000003 10-Q 2025-11-05 2024-07-01 2024-09-30 2025 Q3 FEE2=1667
            {comparative} 10-K 2026-03-11 2024-01-01 2024-12-31 2024 FY GROSS=360120 IE=206415 NII=153705 NONII=-213066 PROV3=19320 COST=136890 PRETAX2=-215571 TAX=-67836 NI=-147735 FEE2=6947
            {comparative} 10-K 2026-03-11 2025-01-01 2025-12-31 2025 FY NII=180000 FEE2=9000
            """
        );
        issuer.FiscalYearEndMonth = 12;
        issuer.FiscalYearEndDay = 31;
        await Save();
        (await Series()).Should().Contain("| 2024 | Q4 | $2,180,000 (derived) |");
        issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        await Save();
        Reads.ChangeTracker.Clear();
        (await Series()).Should().NotContain("| 2024 | Q4 |");
        AddSignedFiling(issuer, comparative, new(2026, 3, 11), reportEnd: new(2025, 12, 31));
        await Save();
        (await Series()).Should().Contain("| 2024 | FY | -$59,361,000 |");

        var repository = new StatementFactRepository(Reads);
        var concepts = new FinancialConceptRepository(Reads);
        var rows = await BankRevenueSeries.LoadWithReplacedYears(
            repository,
            await BankTopLineFacts.Load(repository, concepts, issuer.Id),
            await concepts.Resolve([FactTaxonomy.UsGaap], [RecordedBankQuarters.Tags["FEE2"]]),
            ComparableRevenueTotals.None,
            issuer.Id,
            FirstFiledReleaseChecks.NoStore,
            statements: repository.GetReportedStatements(),
            AnnualFactRows.Empty,
            row => row.FiscalYear == 2024 && row.FiscalPeriod == SecFiscalPeriod.Q4,
            yearsFromReports: issuer.FiscalYearsFromReports
        );
        rows.ReplacedYears.Should().Contain(2024);
        rows.Today.Should().NotContain(row => row.FiscalYear == 2024);
        rows.WithFirstFiled.Should().NotContain(row => row.FiscalYear == 2024);
    }

    [Fact]
    public async Task SignedRevenue_ComparisonKeepsTheVerifiedLossForBothFiscalYearSources()
    {
        const string ordinaryAccession = "0000000002-25-000001";
        var recovered = AddFacts(
            "BANK",
            $"{SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}"
        );
        recovered.FiscalYearEndMonth = 12;
        recovered.FiscalYearEndDay = 31;
        recovered.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        var ordinary = AddFacts(
            "PLAIN",
            $"{ordinaryAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}"
        );
        AddSignedFiling(recovered);
        AddSignedFiling(ordinary, ordinaryAccession);
        await Save();

        var id = recovered.Presentation.Listing.Id.ToString();
        var comparison = await Facts()
            .CompareFinancialFact([id, "BANK", "PLAIN"], "revenue", 2024, "Q4");
        comparison.Should().Contain($"BANK (same company as {id})");
        comparison
            .Split('\n')
            .Where(line => line.Contains("| -$19,787,000 |"))
            .Should()
            .HaveCount(2)
            .And.Contain(line => line.StartsWith($"| {id} (BANK) |"))
            .And.Contain(line => line.StartsWith("| PLAIN |"));
        (await Facts().GetFinancialFact(id, "revenue")).Should().Contain("-$19,787,000");
    }

    [Fact]
    public async Task SignedRevenue_AnEarlierContraryPairDoesNotBecomeTheLaterReportsLoss()
    {
        const string firstAccession = "0000000001-25-000002";
        var issuer = AddFacts(
            "BANK",
            $"""
            {firstAccession} 10-K 2025-03-01 2024-10-01 2024-12-31 2024 Q4 NII=51235 NONII=-51235
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}
            """
        );
        AddSignedFiling(issuer, firstAccession, new(2025, 3, 1));
        AddSignedFiling(issuer);
        await Save();

        (await Series()).Should().Contain("-$19,787,000");
        (await Series(original: true)).Should().NotContain("-$19,787,000");
        (await StatementRevenue(2024, "Q4", "2025-03-10")).Should().BeNull();
    }

    [Fact]
    public async Task SignedRevenue_CaptureWithholdsOneAndFiveYearChangesAtEitherEndOfALoss()
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            0000000001-20-000001 10-K 2020-03-11 2019-10-01 2019-12-31 2019 Q4 NII=51000 NONII=4000 NI=10000
            0000000001-24-000001 10-K 2024-03-11 2023-10-01 2023-12-31 2023 Q4 NII=51000 NONII=5000 NI=10000
            {SignedAccession} 10-K 2025-03-11 2024-10-01 2024-12-31 2024 Q4 {SignedLines}
            0000000001-26-000001 10-K 2026-03-11 2025-10-01 2025-12-31 2025 Q4 NII=52000 NONII=6000 NI=10000
            0000000001-30-000001 10-K 2030-03-11 2029-10-01 2029-12-31 2029 Q4 NII=53000 NONII=8000 NI=10000
            """
        );
        AddSignedFiling(issuer);
        await Save();

        var revenue = await Capture("revenue");
        revenue[2024].YearChangeRefusal.Should().Be(ChangeRefusal.VerifiedNegativeBankRevenue);
        revenue[2024].FiveYearChangeRefusal.Should().Be(ChangeRefusal.VerifiedNegativeBankRevenue);
        revenue[2025].YearChangeRefusal.Should().Be(ChangeRefusal.VerifiedNegativeBankRevenue);
        revenue[2029].FiveYearChangeRefusal.Should().Be(ChangeRefusal.VerifiedNegativeBankRevenue);
        revenue[2023].YearChangeRefusal.Should().BeNull();
        var income = await Capture("net-income");
        income[2024].YearChangeRefusal.Should().BeNull();
        income[2024].FiveYearChangeRefusal.Should().BeNull();

        async Task<Dictionary<int, FinancialFactCaptureRow>> Capture(string alias)
        {
            using var capture = McpResultCapture.Begin();
            await Facts().GetFinancialFact("BANK", alias, fiscalPeriod: "Q4");
            return capture
                .Get<FinancialFactHistoryCapture>()
                .Rows.ToDictionary(row => row.FiscalYear);
        }
    }

    [Fact]
    public async Task SignedRevenue_AComparativeCannotBorrowTheReportsQuarterLabel()
    {
        var issuer = AddFacts(
            "BANK",
            $"""
            {SignedAccession} 10-Q 2025-11-10 2024-07-01 2024-09-30 2025 Q1 {SignedLines}
            {SignedAccession} 10-Q 2025-11-10 2025-07-01 2025-09-30 2025 Q1 NII=52000
            """
        );
        AddSignedFiling(
            issuer,
            filed: new(2025, 11, 10),
            form: DocumentType.TenQ,
            reportEnd: new(2025, 9, 30)
        );
        await Save();

        (await Series()).Should().NotContain("-$19,787,000");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2025, "Q1"))
            .Should()
            .NotContain("-$19,787,000");
    }

    private void AddSignedFiling(
        EquityIssuer issuer,
        string accession = SignedAccession,
        DateOnly? filed = null,
        DocumentType form = null,
        DateOnly? reportEnd = null
    )
    {
        var document = FactDocumentSeed.Filing(
            issuer,
            form ?? DocumentType.TenK,
            "Income statement"
        );
        document.AccessionNumber = accession;
        document.ReportingDate = filed ?? new(2025, 3, 11);
        document.ReportingForDate = reportEnd ?? new(2024, 12, 31);
        DbContext.Add(document);
        foreach (
            var fact in DbContext
                .Set<FinancialFact>()
                .Local.Where(f => f.EquityIssuerId == issuer.Id && f.AccessionNumber == accession)
        )
            fact.Document = document;
    }

    private EquityIssuer AddFacts(string ticker, string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Bancorp"
        );
        DbContext.Add(issuer);
        foreach (var (tag, fact) in RecordedBankQuarters.Read(rows))
        {
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = Concept(tag);
            DbContext.Add(fact);
        }
        Concept("Revenues");
        return issuer;
    }

    private FinancialConcept Concept(string tag)
    {
        var concept = DbContext.Set<FinancialConcept>().Local.SingleOrDefault(c => c.Tag == tag);
        if (concept == null)
            DbContext.Add(
                concept = new()
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        return concept;
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        // Without statistics on a freshly filled table the readers' plans can run past the command timeout.
        await DbContext.Database.ExecuteSqlRawAsync("ANALYZE");
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
