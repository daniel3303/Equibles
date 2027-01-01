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
/// A bank's revenue tag that holds one line of its revenue, a contract or real estate fee. The recorded reports are First
/// Savings Financial's and Atlanticus'.
/// </summary>
public sealed class BankFeeRevenueTests : IDisposable
{
    // One quarter whose lines close on its pre-tax income.
    private const string Bank =
        "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 "
        + "NII=300 NONII=100 GROSS=350 IE=50 AFTER=280 PROV=20 COST=250 PRETAX=130";

    // The newest report totals on a basis nothing explains, so no other year of the bank tells the measure of this one.
    private const string Unexplained =
        "\n0000000001-26-000001 10-K 2026-03-05 2025-01-01 2025-12-31 2025 FY NII=1300 NONII=500 REV=2500";

    private readonly EquiblesFinancialDbContext _db = NewDb();

    public void Dispose() => _db.Dispose();

    // The annual tag less nine months gave 1.234 million for the fourth quarter, and less the quarters 1.256 million. Both
    // were contract fees. Each period reads its own report's sum, though nothing says what the newest years measure.
    [Fact]
    public async Task FirstSavings_ItsFees_GiveWayWhereTheReportProvesTheSum()
    {
        await Seed(RecordedBankQuarters.FirstSavingsFees);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2014 FullYear 28985 2015-12-29",
                "2018 Q1 10959 2019-02-08",
                "2018 Q2 11290 2019-05-10",
                "2018 Q3 12761 2019-08-09",
                "2018 Q4 14107 2020-12-17 derived",
                "2018 FullYear 49117 2020-12-17",
            ]);
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("No revenue is shown for FY2025");
    }

    // The report of March 2019 is the first to tag a fee for 2017 and the first whose other lines prove the sum. The two
    // lines themselves are on record since April 2018, and every reading of a day in between shows them. So the original
    // reading keeps that first report, and the current one the last that proves the sum. The fee of the third quarter of
    // 2018 is above its noninterest income and gives way to a proven sum all the same. 2019 keeps the total it tags.
    [Fact]
    public async Task Atlanticus_TheProvenSums_KeepTheDayTheirLinesWereReported()
    {
        await Seed(RecordedBankQuarters.Atlanticus);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2017 FullYear 93438 2019-03-27",
                "2018 Q3 33902 2019-11-14",
                "2018 FullYear 166642 2020-03-30",
                "2019 FullYear 455200 2021-03-31",
            ]);
        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2017 FullYear 93438 2018-04-02",
                "2018 Q3 33902 2018-11-14",
                "2018 FullYear 166642 2019-03-27",
                "2019 FullYear 455200 2021-03-31",
            ]);
        (await Series(knownOn: new DateOnly(2019, 3, 26)))
            .Should()
            .BeEquivalentTo(["2017 FullYear 93438 2018-04-02", "2018 Q3 33902 2018-11-14"]);
    }

    // Only a fee tag inside its own filing's noninterest income is a part. Its size says nothing, and Revenues below the
    // same line can be a total on another basis.
    [Theory]
    [InlineData("FEE=40", "", "400")]
    [InlineData("FEE2=100", "", "400")]
    [InlineData("ESTATE=40", "", "400")]
    [InlineData("FEE=101", "", "101")]
    [InlineData("REV=40", "", "40")]
    [InlineData("FEE=40", "NII=300|NII=-300", "40")]
    // It is a part, but nothing proves the sum whole.
    [InlineData("FEE=40", " COST=250|", null)]
    [InlineData("FEE=40", "PRETAX=130|PRETAX=131", null)]
    [InlineData("FEE=40", "GROSS=350|GROSS=360", null)]
    [InlineData("FEE=40", "PROV=20|PROV=30", null)]
    public async Task AFeeTag_LeavesOnlyInsideItsOwnLinesAndIsReplacedOnlyByAProvenSum(
        string tagged,
        string change,
        string shown
    )
    {
        await Seed(Changed(Bank, change) + " " + tagged + Unexplained);

        (await Series()).Should().BeEquivalentTo([.. Row(shown), "2025 FullYear 2500 2026-03-05"]);
        if (shown == null)
            (await Facts().GetFinancialFact("BANK", "revenue"))
                .Should()
                .Contain(
                    "No revenue is shown for FY2021 Q1: the filing's tagged figure does not cover"
                );
    }

    // A lender without loan losses states no provision, and its two lines less costs are its pre-tax income. A later report
    // that totals the same dates otherwise, under its own fiscal year, contests the sum from its day on.
    [Theory]
    [InlineData(150, null, "400", "400")]
    [InlineData(149, null, null, null)]
    [InlineData(150, 400, "400", "400")]
    [InlineData(150, 430, null, "400")]
    public async Task AFeeOfALenderWithoutAProvision_GivesWayToASumNothingContests(
        int pretax,
        int? later,
        string shown,
        string first
    )
    {
        await Seed(
            "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 "
                + $"NII=300 NONII=100 GROSS=350 IE=50 COST=250 PRETAX={pretax} ESTATE=40"
                + "\n0000000001-22-000001 10-Q 2022-05-05 2022-01-01 2022-03-31 2022 Q1 REV=460"
                + (
                    later == null
                        ? ""
                        : $"\n0000000001-22-000001 10-Q 2022-05-05 2021-01-01 2021-03-31 2022 Q1 REV={later}"
                )
                + Unexplained
        );
        string[] others = ["2022 Q1 460 2022-05-05", "2025 FullYear 2500 2026-03-05"];

        (await Series()).Should().BeEquivalentTo([.. Row(shown), .. others]);
        (await Series(original: true)).Should().BeEquivalentTo([.. Row(first), .. others]);
    }

    // The proven sum is what the report said. A later one that changes a line takes it away, though 120,000 and 100,000
    // could be one amount rounded to the last hundred thousand, and one that repeats the fee alone does not bring the fee
    // back.
    [Theory]
    [InlineData("NONII=100 FEE=40", "400")]
    [InlineData("FEE=40", "400")]
    [InlineData("NONII=120 FEE=40", null)]
    public async Task ALaterReport_ChangesOnlyWhatItStates(string later, string shown)
    {
        await Seed(
            $"{Bank} FEE=40\n0000000001-22-000001 10-Q 2022-05-05 2021-01-01 2021-03-31 2021 Q1 {later}{Unexplained}"
        );

        (await Series()).Should().BeEquivalentTo([.. Row(shown), "2025 FullYear 2500 2026-03-05"]);
    }

    // The year has a total before interest expense, so its quarter keeps no net figure beside it.
    [Fact]
    public async Task AYearOnAnotherBasis_TakesNoNetQuarter()
    {
        await Seed(
            $"{Bank} FEE=40\n0000000001-22-000002 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 IE=200 REV=1850{Unexplained}"
        );

        (await Series())
            .Should()
            .BeEquivalentTo(["2021 FullYear 1850 2022-03-05", "2025 FullYear 2500 2026-03-05"]);
    }

    // The contract revenue tag of the year holds the whole revenue before interest expense, 1,250 + 200 + 400, as the
    // year's own lines prove. Another period's fee under the same tag does not make a fee of it, also where the report
    // proves the net sum too.
    [Theory]
    [InlineData("")]
    [InlineData(" GROSS=1450 AFTER=1170 PROV=80 COST=1000 PRETAX=570")]
    public async Task AYearsTotalUnderAFeeTag_StandsBesideAQuartersFee(string closing)
    {
        await Seed(
            $"{Bank} FEE=40\n0000000001-22-000002 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 IE=200 FEE=1850{closing}{Unexplained}"
        );

        string[] shown = ["2021 FullYear 1850 2022-03-05", "2025 FullYear 2500 2026-03-05"];
        (await Series()).Should().BeEquivalentTo(shown);
        (await Series(original: true)).Should().BeEquivalentTo(shown);
    }

    // First Savings' 10-K for 2018 dates the third quarter of 2016 a month late, over its fourth. The quarter its other
    // reports state adjoins both of its neighbours, and keeps its place.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstSavings_AQuarterDatedAMonthLate_GivesWayToTheOneItsNeighboursAdjoin(
        bool original
    )
    {
        await Seed(RecordedBankQuarters.FirstSavingsMisdatedQuarter);

        (await Spans(original))
            .Should()
            .BeEquivalentTo([
                "2016 Q2 2016-01-01 2016-03-31 7381",
                "2016 Q3 2016-04-01 2016-06-30 3731",
                "2016 Q4 2016-07-01 2016-09-30 9947",
            ]);
    }

    // Two reports date one quarter a month apart and nothing else tells which is right, so neither shows.
    [Fact]
    public async Task OverlappingQuartersNothingSettles_StayEmpty()
    {
        const string moved =
            "0000000001-22-000001 10-Q 2022-05-05 2021-02-01 2021-04-30 2021 Q1 "
            + "NII=300 NONII=100 GROSS=350 IE=50 AFTER=280 PROV=20 COST=250 PRETAX=130";
        await Seed($"{Bank} FEE=40\n{moved} FEE=40{Unexplained}");

        (await Series()).Should().BeEquivalentTo(["2025 FullYear 2500 2026-03-05"]);
    }

    // The report stamps the year before into its own. Nothing proves a sum for the year whose fee is left out, and the
    // year before is no answer for it.
    [Theory]
    [InlineData("REV", false)]
    [InlineData("REV", true)]
    [InlineData("FEE", false)]
    public async Task AnOlderComparative_NeverTakesTheLabelOfAFee(string tag, bool original)
    {
        await Seed(
            $"""
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 FEE=40
            0000000001-22-000001 10-K 2022-03-05 2020-01-01 2020-12-31 2021 FY {tag}=1500{Unexplained}
            """
        );

        (await Series(original)).Should().BeEquivalentTo(["2025 FullYear 2500 2026-03-05"]);
    }

    // A form filter cuts rows and changes no reason. 2020 is a proven net sum, so the quarter its quarterly report states
    // is on the year's own basis, and the annual reports say nothing of it. 2021 is before interest expense, so its
    // quarter is on another basis in every answer that holds the quarter's form.
    [Fact]
    public async Task AFormFilter_KeepsTheReasonOfTheWholeAnswer()
    {
        const string lines =
            "NII=300 NONII=100 GROSS=350 IE=50 AFTER=280 PROV=20 COST=250 PRETAX=130 FEE=40";
        await Seed(
            $"""
            0000000001-20-000001 10-Q 2020-05-05 2020-01-01 2020-03-31 2020 Q1 {lines}
            0000000001-21-000009 10-K 2021-03-05 2020-01-01 2020-12-31 2020 FY NII=1250 NONII=400 GROSS=1450 IE=200 AFTER=1170 PROV=80 COST=1000 PRETAX=570 FEE=160
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 {lines}
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NII=1250 NONII=400 IE=200 REV=1850{Unexplained}
            """
        );
        const string onAnotherBasis =
            "No revenue is shown for FY2021 Q1: the year and this quarter are reported on different bases.";

        foreach (var original in new[] { false, true })
        {
            (await Answer(null))
                .Should()
                .Contain("| 2020 | Q1 | $400,000 |")
                .And.Contain(onAnotherBasis);
            (await Answer("10-Q"))
                .Should()
                .Contain("| 2020 | Q1 | $400,000 |")
                .And.Contain(onAnotherBasis)
                .And.NotContain("does not cover");
            (await Answer("10-K"))
                .Should()
                .Contain("| 2020 | FY | $1,650,000 |")
                .And.NotContain("No revenue is shown");

            Task<string> Answer(string form) =>
                Facts()
                    .GetFinancialFact(
                        "BANK",
                        "revenue",
                        form: form,
                        asOriginallyReported: original
                    );
        }
    }

    // The tag's own concept, and the stored fact, stay as filed.
    [Fact]
    public async Task TheStoredFacts_StayAsFiled()
    {
        await Seed(RecordedBankQuarters.FirstSavingsFees);
        await Series();

        (
            await _db.Set<FinancialFact>()
                .Where(f => f.FinancialConcept.Tag == "RealEstateRevenueNet")
                .Select(f => f.Value)
                .ToListAsync()
        )
            .Should()
            .Equal(568_000m, 568_000m);
    }

    private static string Changed(string rows, string change) =>
        change.Split('|') is [var from, var to] ? rows.Replace(from, to) : rows;

    private static string[] Row(string shown) =>
        shown == null ? [] : [$"2021 Q1 {shown} 2021-05-05"];

    // Every row of the series: its label, amount in thousands and filing day.
    private async Task<List<string>> Series(bool original = false, DateOnly? knownOn = null) =>
        (await Rows(original, knownOn)).ConvertAll(row =>
            $"{row.FiscalYear} {row.FiscalPeriod} {row.Value / 1_000m:0} {row.FiledDate:yyyy-MM-dd}"
            + (StatementQuarterDerivation.IsDerived(row) ? " derived" : "")
        );

    // Every row of the series: its label, dates and amount in thousands.
    private async Task<List<string>> Spans(bool original) =>
        (await Rows(original, null)).ConvertAll(row =>
            $"{row.FiscalYear} {row.FiscalPeriod} {row.PeriodStart:yyyy-MM-dd} {row.PeriodEnd:yyyy-MM-dd} {row.Value / 1_000m:0}"
        );

    private async Task<List<FinancialFact>> Rows(bool original, DateOnly? knownOn)
    {
        FinancialFactRepository facts = new(_db);
        if (knownOn is { } day)
            facts = facts.KnownOn(day);
        var concepts = new FinancialConceptRepository(_db);
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        return await BankRevenueSeries.Read(
            facts,
            await BankTopLineFacts.Load(facts, concepts, issuer.Id),
            await concepts.Resolve(
                refs.Select(r => r.Taxonomy).Distinct().ToList(),
                refs.Select(r => r.Tag).Distinct().ToList()
            ),
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            yearsFromReports: issuer.FiscalYearsFromReports,
            asOriginallyReported: original
        );
    }

    private async Task Seed(
        string rows,
        Action<List<(string Tag, FinancialFact Fact)>> change = null
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BANK",
            Name: "Bank Bancorp",
            Cik: "0000936528"
        );
        _db.Add(issuer);
        var recorded = RecordedBankQuarters.Read(rows);
        change?.Invoke(recorded);
        foreach (var line in recorded.GroupBy(f => f.Tag))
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
