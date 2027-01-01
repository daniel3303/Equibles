using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A bank's revenue tag filed at zero beside net interest income and noninterest income that add up to more than
/// nothing. The recorded reports are Univest's, First Savings Financial's and Flagstar's.
/// </summary>
public sealed class BankFiledZeroRevenueTests : IDisposable
{
    private const string Quarter =
        "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1";

    private readonly EquiblesFinancialDbContext _db = NewDb();

    public void Dispose() => _db.Dispose();

    // No report states the fourth quarter of 2021 alone: it was zero less three zeros.
    [Fact]
    public async Task Univest_CurrentReading_ShowsTheSumsOfTheSamePeriods()
    {
        await Seed(RecordedBankQuarters.Univest);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2021 Q1 68664 2022-05-03",
                "2021 Q2 66987 2021-08-02",
                "2021 Q3 69239 2021-11-02",
                "2021 Q4 66717 2023-02-24 derived",
                "2021 FullYear 271607 2023-02-24",
                "2022 Q1 67130 2022-05-03",
                "2022 FullYear 296182 2025-02-24",
            ]);
    }

    [Fact]
    public async Task Univest_OriginalReading_DatesEachSumByTheFirstReport()
    {
        await Seed(RecordedBankQuarters.Univest);

        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2021 Q1 68664 2021-05-03",
                "2021 Q2 66987 2021-08-02",
                "2021 Q3 69239 2021-11-02",
                "2021 FullYear 271607 2022-02-25",
                "2022 Q1 67130 2022-05-03",
                "2022 FullYear 296182 2025-02-24",
            ]);
    }

    // The day before the annual report, neither the year nor its fourth quarter is known.
    [Fact]
    public async Task Univest_AsOfADay_ShowsOnlyWhatWasFiledByThen()
    {
        await Seed(RecordedBankQuarters.Univest);

        (await Series(knownOn: new DateOnly(2022, 2, 24)))
            .Should()
            .BeEquivalentTo([
                "2021 Q1 68664 2021-05-03",
                "2021 Q2 66987 2021-08-02",
                "2021 Q3 69239 2021-11-02",
            ]);
    }

    [Theory]
    [InlineData("10-K", false)]
    [InlineData("10-Q", false)]
    [InlineData("10-K", true)]
    [InlineData("10-Q", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task Univest_TheFactTool_ShowsNoZeroUnderAnyFilter(string form, bool original)
    {
        await Seed(RecordedBankQuarters.Univest);

        var answer = await Facts()
            .GetFinancialFact("BANK", "revenue", form: form, asOriginallyReported: original);

        answer.Should().NotContain("| $0 |").And.NotContain("No revenue is shown");
        if (form != "10-Q")
            answer.Should().Contain("| 2021-01-01 | 2021-12-31 | 2021 | FY | $271,607,000 |");
        if (form != "10-K")
            answer.Should().Contain("| 2021-07-01 | 2021-09-30 | 2021 | Q3 | $69,239,000 |");
    }

    [Theory]
    [InlineData(2021, "FY", "$271,607,000")]
    [InlineData(2021, "Q1", "$68,664,000")]
    [InlineData(2021, "Q4", "$66,717,000")]
    [InlineData(2022, "Q1", "$67,130,000")]
    public async Task Univest_TheStatement_ShowsTheFigureOfTheSeries(
        int year,
        string period,
        string shown
    )
    {
        await Seed(RecordedBankQuarters.Univest);

        (await Statements().GetFinancialStatement("BANK", "income", year, period))
            .Should()
            .Contain($"| Revenue | {shown} |");
    }

    [Theory]
    [InlineData("FY", "$271,607,000")]
    [InlineData("Q3", "$69,239,000")]
    public async Task Univest_TheComparison_ShowsTheFigureOfTheSeries(string period, string shown)
    {
        await Seed(RecordedBankQuarters.Univest);

        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, period))
            .Should()
            .Contain(shown);
    }

    // The bank tags no other revenue for 2012, so the year reads its sums. The fees tagged for 2017 keep that year on
    // their own basis, where the net sum of a quarter would not add up: the quarter without a figure stays empty.
    [Fact]
    public async Task FirstSavings_ItsZeros_GiveWayOnlyWhereTheYearHasNoOtherFigure()
    {
        await Seed(RecordedBankQuarters.FirstSavings);

        var rows = await Series();

        rows.Should()
            .Contain([
                "2012 Q1 5790 2013-02-14",
                "2012 Q2 5730 2013-05-15",
                "2012 Q3 6480 2013-08-14",
                "2012 Q4 6741 2013-12-30",
                "2012 FullYear 24741 2013-12-30",
            ])
            .And.NotContain(row => row.Contains(" 0 "));
        rows.Where(row => row.StartsWith("2017")).Should().Equal("2017 FullYear 3222 2019-12-16");
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain(
                "No revenue is shown for FY2017 Q1: the year and this quarter are reported on different bases."
            );
    }

    // The zeros of 2022 stand beside the comparatives that repeat 2021, the evidence for its fourth quarter. Leaving the
    // zeros out takes none of that evidence away.
    [Fact]
    public async Task Flagstar_TheZerosOfALaterYear_LeaveTheEarlierFourthQuarter()
    {
        await Seed(RecordedBankQuarters.Flagstar);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2021 Q1 513000 2021-05-07",
                "2021 Q2 435000 2021-08-06",
                "2021 Q3 461000 2021-11-05",
                "2021 Q4 382000 2022-03-01 derived",
                "2021 FullYear 1791000 2022-03-01",
                "2022 Q1 325000 2022-05-10",
                "2022 Q2 324000 2022-08-09",
                "2022 Q3 333000 2022-11-08",
            ]);
    }

    // Fiscal years placed by the bank's own annual reports change no label here, so the zeros stay out as well.
    [Theory]
    [InlineData(RecordedBankQuarters.Univest, false)]
    [InlineData(RecordedBankQuarters.Univest, true)]
    [InlineData(RecordedBankQuarters.Flagstar, false)]
    [InlineData(RecordedBankQuarters.Flagstar, true)]
    public async Task YearsFromReports_ReadNoRevenueFromTheZerosEither(string rows, bool original)
    {
        await Seed(rows);

        var series = await Series(original, yearsFromReports: true);

        series.Should().NotBeEmpty().And.NotContain(row => row.Contains(" 0 "));
        series.Should().BeEquivalentTo(await Series(original));
    }

    // A company whose reports place its years keeps a quarterly comparative under the label of its filing. The zeros
    // leave the sums of 2021 and its fourth quarter in place there too; the comparative of 2021 under 2022's label
    // leaves the quarter of 2022 unproven beside that year's own total.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Univest_AComparativeUnderItsFilingsLabel_LeavesTheSumsOfItsOwnYear(
        bool original,
        bool yearsFromReports
    )
    {
        const string comparative = "0000102212-22-000021 10-Q 2022-05-03 2021-01-01 2021-03-31 ";
        await Seed(
            RecordedBankQuarters.Univest.Replace($"{comparative}2021 Q1", $"{comparative}2022 Q1")
        );

        List<string> expected =
        [
            "2021 Q1 68664 2021-05-03",
            "2021 Q2 66987 2021-08-02",
            "2021 Q3 69239 2021-11-02",
            $"2021 FullYear 271607 {(original ? "2022-02-25" : "2023-02-24")}",
            "2022 FullYear 296182 2025-02-24",
        ];
        if (!original)
            expected.Add("2021 Q4 66717 2023-02-24 derived");
        (await Series(original, yearsFromReports: yearsFromReports))
            .Should()
            .BeEquivalentTo(expected);
    }

    // Without both lines in its own filing nothing shows that the bank earned anything.
    [Theory]
    [InlineData("NII=300 NONII=-300")]
    [InlineData("NII=300 NONII=-350")]
    [InlineData("NII=300")]
    public async Task AGenuineZero_IsStillShown(string lines)
    {
        await Seed($"{Quarter} {lines} REV=0");

        (await Series()).Should().Equal("2021 Q1 0 2021-05-05");
    }

    // The newest report states revenue before interest expense. A zero in a later amendment used to hand the whole
    // history to the net sums.
    [Fact]
    public async Task AZeroInTheNewestReport_DoesNotSettleTheBasisOfTheHistory()
    {
        const string gross = """
            0000000001-20-000001 10-Q 2020-05-05 2020-01-01 2020-03-31 2020 Q1 NII=250 NONII=90 IE=60 REV=400
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 IE=50 REV=450
            0000000001-21-000009 10-Q/A 2021-08-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 IE=50 REV=0
            """;
        await Seed(gross);

        (await Series())
            .Should()
            .BeEquivalentTo(["2020 Q1 400 2020-05-05", "2021 Q1 450 2021-05-05"]);
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "Q1"))
            .Should()
            .Contain("$450,000");
    }

    // The nine months tag a zero, so the year is no fourth quarter.
    [Fact]
    public async Task ANineMonthsZero_IsNoOperandOfTheFourthQuarter()
    {
        await Seed(
            """
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 REV=0
            0000000001-21-000002 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 NII=300 NONII=110 REV=0
            0000000001-21-000003 10-Q 2021-11-05 2021-01-01 2021-09-30 2021 Q3 NII=920 NONII=320 REV=0
            0000000001-21-000003 10-Q 2021-11-05 2021-07-01 2021-09-30 2021 Q3 NII=320 NONII=110 REV=0
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 IE=200 REV=1850
            """
        );

        var rows = await Series();

        rows.Should().Contain("2021 FullYear 1850 2022-03-05");
        rows.Should().NotContain(row => row.Contains("Q4"));
        (await Statements().GetFinancialStatement("BANK", "income", 2021, "Q4"))
            .Should()
            .NotContain("| Revenue | $1,850,000 |")
            .And.NotContain("| Revenue | $0 |");
    }

    // The zero proves no replacement: a later report moves a line, so nothing on record is the quarter's total.
    [Fact]
    public async Task AZeroWhoseSumALaterReportContradicts_LeavesThePeriodEmpty()
    {
        await Seed(
            $"{Quarter} NII=312 NONII=123 REV=0\n0000000001-22-000001 10-Q 2022-05-05 2021-01-01 2021-03-31 2021 Q1 NONII=147"
        );

        (await Series()).Should().BeEmpty();
        (await Series(original: true)).Should().Equal("2021 Q1 435 2021-05-05");
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain(
                "No revenue is shown for FY2021 Q1: the filing's tagged figure does not cover"
            );
        (await Statements().GetFinancialStatement("BANK", "income", 2021, "Q1"))
            .Should()
            .Contain("Revenue is left out although the filing tags some")
            .And.NotContain("| Revenue |");
    }

    // The annual report stamps its comparative into its own year. The zero of that year hid it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOlderComparative_NeverTakesThePlaceOfTheZero(bool original)
    {
        await Seed(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 REV=0
            0000000001-22-000001 10-K 2022-03-05 2020-01-01 2020-12-31 2021 FY REV=1500
            """
        );

        (await Series(original)).Should().Equal("2021 FullYear 1650 2022-03-05");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "FY"))
            .Should()
            .Contain("$1,650,000")
            .And.NotContain("$1,500,000");
    }

    // The year is on a basis of its own, so no net sum fills the first quarter. The year before must not either.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOlderComparative_NeverFillsAnEmptyQuarter(bool original)
    {
        await Seed(
            """
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 IE=50 REV=0
            0000000001-21-000001 10-Q 2021-05-05 2020-01-01 2020-03-31 2021 Q1 REV=390
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 IE=200 REV=1850
            """
        );

        (await Series(original)).Should().Equal("2021 FullYear 1850 2022-03-05");
    }

    // Another tag's total for the same dates is the bank's headline, whatever the zero says.
    [Fact]
    public async Task AHeadlineUnderAnotherTag_Stands()
    {
        await Seed(
            $"{Quarter} NII=300 NONII=100 IE=50 REV=0\n0000000001-22-000001 10-Q 2022-05-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 IE=50 NETREV=450"
        );

        (await Series()).Should().Equal("2021 Q1 450 2022-05-05");
    }

    // A report that states nothing of the two lines leaves its zero as filed, and the tag itself never changes.
    [Fact]
    public async Task TheTagItself_StaysAsFiled()
    {
        await Seed(RecordedBankQuarters.Univest);
        await Series();

        var stored = await _db.Set<FinancialFact>()
            .Where(f => f.FinancialConcept.Tag == "Revenues")
            .Select(f => f.Value)
            .ToListAsync();
        stored.Count(value => value == 0m).Should().Be(8);
        stored.Should().HaveCount(9);
    }

    // Every row of the series: its label, amount in thousands and filing day.
    private async Task<List<string>> Series(
        bool original = false,
        DateOnly? knownOn = null,
        bool yearsFromReports = false
    )
    {
        FinancialFactRepository facts = new(_db);
        if (knownOn is { } day)
            facts = facts.KnownOn(day);
        var concepts = new FinancialConceptRepository(_db);
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var rows = await BankRevenueSeries.Read(
            facts,
            await BankTopLineFacts.Load(facts, concepts, issuer.Id),
            await concepts.Resolve(
                refs.Select(r => r.Taxonomy).Distinct().ToList(),
                refs.Select(r => r.Tag).Distinct().ToList()
            ),
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            yearsFromReports: yearsFromReports,
            asOriginallyReported: original
        );
        return rows.ConvertAll(row =>
            $"{row.FiscalYear} {row.FiscalPeriod} {row.Value / 1_000m:0} {row.FiledDate:yyyy-MM-dd}"
            + (StatementQuarterDerivation.IsDerived(row) ? " derived" : "")
        );
    }

    private async Task Seed(string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BANK",
            Name: "Bank Bancorp",
            Cik: "0000102212"
        );
        _db.Add(issuer);
        foreach (var line in RecordedBankQuarters.Read(rows).GroupBy(f => f.Tag))
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = line.Key,
                Label = line.Key,
            };
            _db.Add(concept);
            foreach (var (_, fact) in line)
            {
                fact.EquityIssuerId = issuer.Id;
                fact.FinancialConceptId = concept.Id;
                _db.Add(fact);
            }
        }
        await _db.SaveChangesAsync();
    }

    private FinancialFactsTools Facts() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance
        );

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
        );

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new ReportedStatementsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}
