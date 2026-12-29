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
public class FinancialFactsToolsBankStatedTotalsTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private readonly CommandLog _commands = new();
    private EquiblesFinancialDbContext _reads;

    // The tools read through their own context, whose commands are kept.
    private EquiblesFinancialDbContext Reads =>
        _reads ??= Fixture.CreateDbContext(options => options.AddInterceptors(_commands));

    private FinancialFactsTools Facts(
        AsFirstFiledRevenueQuarterOptIn option = null,
        INotedFigureSource noted = null,
        IAnnualFinancialFactsReader annual = null
    ) =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            new DocumentRepository(Reads),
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
        INotedFigureSource noted = null
    ) =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(Reads),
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
    [InlineData(2021, "Q2", "$149,890,000")]
    [InlineData(2021, "Q3", "$155,480,000")]
    [InlineData(2022, "Q2", "$156,184,000")]
    [InlineData(2022, "Q3", "$162,028,000")]
    public async Task Tools_OnlyFeesCarryARevenueTag_AllShowTheTotalTheStatementPrints(
        int year,
        string period,
        string revenue
    )
    {
        await Seed();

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
        await Seed(RecordedBankStatements.YearFacts, RecordedBankStatements.Year());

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
    [Fact]
    public async Task Tools_OnlyABankWithoutTheLine_ReadStatements()
    {
        await Seed("0000000001-23-000001 10-K 2023-02-21 2022-10-01 2022-12-31 2022 Q4 NI=47000");
        await SeedOrdinaryBank();
        var ordinary = await Count(() => Facts().GetFinancialFact("PLAIN", "revenue"));
        var printed = await Count(() => Facts().GetFinancialFact("BANK", "revenue"));

        ordinary.Statements.Should().Be(0);
        printed.Statements.Should().Be(1);
        // Beside the three reads, the shown rows' documents are looked up.
        printed.All.Should().Be(ordinary.All + 4);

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
    }

    [Fact]
    public async Task GetFinancialFact_OperatingIncome_StaysAsTagged()
    {
        await Seed();

        (await Facts().GetFinancialFact("BANK", "operating-income"))
            .Should()
            .Contain("| 2022 | Q3 | $15,585,000 |");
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

    [Fact]
    public async Task GetFinancialStatement_ADerivedQuarterFirstFiledFillsTheLine_ClearsTheFeeNote()
    {
        var rows = $"""
            0000000001-23-000001 10-Q 2023-05-10 2023-01-01 2023-03-31 2023 Q1 REV=20000
            0000000001-23-000002 10-Q 2023-08-10 2023-04-01 2023-06-30 2023 Q2 REV=25000
            0000000001-23-000003 10-Q 2023-11-10 2023-07-01 2023-09-30 2023 Q3 REV=25000
            {QuarterReport} 10-K 2024-02-14 2023-01-01 2023-12-31 2023 FY REV=100013
            0000000001-25-000001 10-K 2025-02-14 2023-01-01 2023-12-31 2023 FY REV=90000
            0000000001-25-000001 10-K 2025-02-14 2024-01-01 2024-12-31 2024 FY REV=110000
            {FourthQuarterFacts} FEE2=11449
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

    private const string QuarterReport = "0000000001-24-000001";

    private const string FourthQuarterFacts =
        QuarterReport
        + " 10-K 2024-02-14 2023-10-01 2023-12-31 2023 Q4 "
        + "NII=146443 OPINC=15585 AFTER=140356 COST=95034 PROV2=6087 DOMESTIC=60907";

    private async Task<EquityIssuer> SeedRestatedQuarter(bool printed, int firstFiled)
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
        var issuer = await Seed(rows, printed ? [PrintedFourth()] : []);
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

    private sealed class NotedFourthQuarter : INotedFigureSource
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
                    PeriodStart = new DateOnly(2023, 10, 1),
                    PeriodEnd = new DateOnly(2023, 12, 31),
                    FiscalYear = 2023,
                    FiscalPeriod = SecFiscalPeriod.Q4,
                    Value = 77_000_000m,
                    Unit = "USD",
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(2024, 2, 14),
                    AccessionNumber = "noted",
                    Note = "The host supplies this quarter.",
                    Basis = "Noted",
                    Marker = "(note)",
                },
            ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tools_AContradictedPairLeavesRoomOnlyForAnUncontradictedStatementTotal(
        bool contradicted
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
            new RecordedBankStatements.Statement(
                own,
                DocumentType.TenK,
                new(2012, 2, 14),
                new(2011, 12, 31),
                payload
            )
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
            _ => false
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
            row => row.FiscalYear == 2011 && row.FiscalPeriod == SecFiscalPeriod.Q4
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

    private Task<string> Series(bool original = false) =>
        Facts()
            .GetFinancialFact("BANK", "revenue", maxResults: 200, asOriginallyReported: original);

    private static List<string> Rows(string table) =>
        [.. table.Split('\n').Where(line => line.StartsWith("| 20"))];

    private async Task<string> StatementRevenue(int year, string period, string knownOn = null) =>
        (await Statements().GetFinancialStatement("BANK", "income", year, period, knownOn))
            .Split('\n')
            .SingleOrDefault(line => line.StartsWith("| Revenue |"));

    private async Task<(int All, int Statements)> Count(Func<Task<string>> read)
    {
        _commands.Texts.Clear();
        await read();
        return (
            _commands.Texts.Count,
            _commands.Texts.Count(text => text.Contains("\"ReportedFinancialStatement\""))
        );
    }

    private async Task<EquityIssuer> Seed(
        string more = "",
        params RecordedBankStatements.Statement[] filed
    )
    {
        var issuer = AddFacts("BANK", RecordedBankStatements.Facts + "\n" + more);
        foreach (var own in RecordedBankStatements.Read().Concat(filed))
        {
            var document = FactDocumentSeed.Filing(issuer, own.Form, "Statements of operations");
            document.AccessionNumber = own.Accession;
            document.ReportingDate = own.Filed;
            document.ReportingForDate = own.PeriodEnd;
            DbContext.Add(document);
            DbContext.Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = document,
                    AccessionNumber = own.Accession,
                    Kind = ReportedStatementKind.Income,
                    RoleUri = "http://bank.example/role/Operations",
                    RoleShortName = RecordedBankStatements.Statement.Title,
                    FiscalYear = own.PeriodEnd.Year,
                    FiscalPeriod = (SecFiscalPeriod)(own.PeriodEnd.Month / 3 % 4),
                    PrimaryPeriodEnd = own.PeriodEnd,
                    Form = own.Form,
                    FiledDate = own.Filed,
                    Currency = RecordedBankStatements.Statement.Currency,
                    Scale = RecordedBankStatements.Statement.Scale,
                    Payload = JsonSerializer.Serialize(own.Payload),
                }
            );
        }
        await Save();
        return issuer;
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
