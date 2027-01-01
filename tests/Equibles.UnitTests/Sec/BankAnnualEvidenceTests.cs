using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Mcp;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// What a bank's annual reports prove of its annual revenue: which measure a total is, what may be compared with it, and
/// the year they state only as two lines. The recorded reports are First BanCorp's, QCR's, WSFS's and C&amp;F Financial's.
/// </summary>
public sealed class BankAnnualEvidenceTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _db = NewDb();

    public void Dispose() => _db.Dispose();

    // The report for 2015 repeats 630.299 million without the line that says it is before interest expense.
    [Fact]
    public async Task FirstBanCorp_ARepeatedTotal_KeepsItsFilingAndTakesTheMeasureEarlierReportsProve()
    {
        await Seed(RecordedBankQuarters.FirstBanCorp);

        var rows = await Years();

        (rows[2013].Value, rows[2013].Filed)
            .Should()
            .Be((630_299_000m, (DateOnly?)new DateOnly(2016, 3, 14)));
        rows[2012].Value.Should().Be(511_096_000m);
        rows[2014].Value.Should().Be(579_421_000m);
        rows[2013].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        rows[2014].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        rows[2015].YearChangeRefusal.Should().BeNull();
    }

    // The same reports with 1 thousand more of interest expense come near the total and do not add up to it. Each still
    // reads its own total as before interest expense, but lends that to no other report.
    [Fact]
    public async Task FirstBanCorp_ReportsThatOnlyComeNearTheTotal_LendNoMeasure()
    {
        await Seed(RecordedBankQuarters.FirstBanCorp.Replace("IE=130843", "IE=130844"));

        var rows = await Years();

        rows[2013].Value.Should().Be(630_299_000m);
        rows[2013].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        rows[2014].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
    }

    // 94,516,777, 31,036,875 and 11,950,958 make 137,504,610, not the 137,502,624 the later report states.
    [Fact]
    public async Task Qcr_AChangedTotalBesideUnchangedLines_KeepsTheRevisedFigureUnconfirmed()
    {
        await Seed(RecordedBankQuarters.Qcr);

        var rows = await Years();

        rows[2016].Value.Should().Be(137_502_624m);
        rows[2016].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        rows[2016].FiveYearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        rows[2017].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        (await Text())
            .Should()
            .Contain("do not confirm that both years state revenue on one basis");
    }

    // The first report of 2012 leaves out noninterest income, and the original reading may not learn it from a later one.
    // The year after it is a net sum, and the bank's first total for 2020 is before interest expense.
    [Fact]
    public async Task CandF_TheOriginalReading_RefusesAnUnprovenYearInAHistoryOfBothMeasures()
    {
        await Seed(RecordedBankQuarters.CandF);

        var rows = await Years(original: true);

        (rows[2012].Value, rows[2013].Value).Should().Be((110_466_000m, 93_809_000m));
        rows[2013].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        rows[2014].Value.Should().Be(97_541_000m);
        rows[2014].YearChangeRefusal.Should().BeNull();
        // Two proven ends of opposite measures, each by its own first report.
        (rows[2015].Value, rows[2020].Value)
            .Should()
            .Be((99_069_000m, 152_331_000m));
        rows[2020].FiveYearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        var current = await Years();
        (current[2012].Value, current[2013].Value).Should().Be((97_586_000m, 93_257_000m));
        current[2013].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
    }

    [Fact]
    public async Task CandF_BeforeAnyReportProvesASecondMeasure_TheChangeIsUnquestioned()
    {
        await Seed(
            string.Join(
                '\n',
                RecordedBankQuarters
                    .CandF.Split('\n')
                    .Where(row => string.CompareOrdinal(row.Split(' ')[2], "2015") < 0)
            )
        );

        (await Years(original: true))[2013].YearChangeRefusal.Should().BeNull();
    }

    // Three annual reports state 725.103 and 289.871 million. The first two quarters tag revenue, the year does not.
    [Fact]
    public async Task Wsfs_AYearStatedOnlyAsTwoLines_FillsTheYearAndNoQuarter()
    {
        await Seed(RecordedBankQuarters.Wsfs);

        var current = await Rows();
        var year = current.Single(r =>
            (r.FiscalYear, r.Period) == (2023, SecFiscalPeriod.FullYear)
        );
        (year.Value, year.Filed).Should().Be((1_014_974_000m, (DateOnly?)new DateOnly(2026, 3, 2)));
        year.YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        current
            .Where(r => r.FiscalYear == 2023 && r.Period != SecFiscalPeriod.FullYear)
            .Select(r => (r.Period, r.Value))
            .Should()
            .BeEquivalentTo([
                (SecFiscalPeriod.Q1, 289_510_000m),
                (SecFiscalPeriod.Q2, 348_486_000m),
            ]);

        var original = (await Rows(original: true)).Single(r =>
            (r.FiscalYear, r.Period) == (2023, SecFiscalPeriod.FullYear)
        );
        (original.Value, original.Filed)
            .Should()
            .Be((1_014_974_000m, (DateOnly?)new DateOnly(2024, 2, 29)));
    }

    [Theory]
    [InlineData("0000000009-25-000001 10-K 2025-03-01 2023-01-01 2023-12-31 2023 FY REV=1100000")]
    [InlineData(
        "0000000009-26-000001 10-K 2026-03-03 2023-01-01 2023-12-31 2023 FY NII=700000 NII=725103"
    )]
    [InlineData("0000000009-26-000001 10-K 2026-03-03 2023-01-01 2023-12-31 2023 FY NONII=250000")]
    [InlineData(
        "0000000009-24-000001 10-K 2024-03-01 2023-02-01 2024-01-31 2023 FY NII=726000 NONII=290000"
    )]
    public async Task AYear_WithATotalOrADispute_TakesNoSumOverIt(string more)
    {
        await Seed(RecordedBankQuarters.Wsfs + "\n" + more);

        (await Rows())
            .Where(r => r.FiscalYear == 2023 && r.Period == SecFiscalPeriod.FullYear)
            .Should()
            .NotContain(r => r.Value == 1_014_974_000m);
    }

    // Two lines of two reports are no report's sum.
    [Fact]
    public async Task AYear_WhoseLinesAreInTwoReports_StaysEmpty()
    {
        await Seed(
            """
            0000000001-24-000001 10-Q 2024-05-05 2024-01-01 2024-03-31 2024 Q1 REV=500 NII=300 NONII=100
            0000000001-25-000001 10-K 2025-03-05 2024-01-01 2024-12-31 2024 FY NII=1200
            0000000001-25-000002 10-K/A 2025-04-05 2024-01-01 2024-12-31 2024 FY NONII=400
            """
        );

        (await Rows()).Should().NotContain(r => r.Period == SecFiscalPeriod.FullYear);
    }

    private const string Proven =
        "0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100\n";

    private const string Repeat =
        "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200";

    [Fact]
    public void ARepeat_WithoutALine_CarriesTheMeasureAlone()
    {
        var (measures, selected) = Measures(Proven + Repeat);

        measures.BasisOf(selected).Should().Be(BankRevenueBasis.BeforeInterest);
        measures.IsContradicted(selected).Should().BeFalse();
        selected.AccessionNumber.Should().Be("0000000001-24-000001");
    }

    [Fact]
    public void ARepeat_AsOriginallyReported_CarriesNothing()
    {
        var (measures, selected) = Measures(Proven + Repeat, original: true);

        measures.BasisOf(selected).Should().BeNull();
    }

    [Theory]
    // Another amount, even by a thousand, another tag, other dates, a later witness, an earnings release.
    [InlineData(
        "0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1701 NII=1200 NONII=401 IE=100\n"
    )]
    [InlineData(
        "0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NETREV=1600 NII=1200 NONII=400 IE=100\n"
    )]
    [InlineData(
        "0000000001-22-000001 10-K 2022-03-05 2021-01-02 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100\n"
    )]
    [InlineData(
        "0000000001-25-000001 10-K 2025-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100\n"
    )]
    [InlineData(
        "0000000001-22-000001 8-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100\n"
    )]
    // A line changed, or the total changed and changed back, since the witness.
    [InlineData(
        Proven + "0000000001-23-000001 10-K 2023-03-05 2021-01-01 2021-12-31 2021 FY NONII=390\n"
    )]
    [InlineData(
        Proven + "0000000001-23-000001 10-K 2023-03-05 2021-01-01 2021-12-31 2021 FY REV=1690\n"
    )]
    [InlineData(
        Proven + "0000000001-25-000001 10-K 2025-03-05 2021-01-01 2021-12-31 2021 FY IE=90\n"
    )]
    // Two reports prove two measures of one amount.
    [InlineData(
        Proven
            + "0000000001-21-000001 10-K 2022-02-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1250 NONII=450 IE=90\n"
    )]
    public void ARepeat_WithoutOneUndisputedWitness_StaysUnproven(string others)
    {
        var (measures, selected) = Measures(others + Repeat);

        measures.BasisOf(selected).Should().BeNull();
    }

    // 1,200,000 and 400,000 make 1,600,000. The total's trailing zeros are no precision, so 1,590,000 lends no measure, and
    // the report's own reading of it stays what it was.
    [Fact]
    public void ARepeat_OfATotalReadOnlyByItsTrailingZeros_StaysUnproven()
    {
        var (measures, revenue) = Measures(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1590 NII=1200 NONII=400 IE=100
            0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=1590 NII=1200
            """,
            out _
        );

        measures.BasisOf(revenue[0]).Should().Be(BankRevenueBasis.Net);
        measures.BasisOf(revenue[1]).Should().BeNull();
    }

    // A tag that names net revenue cannot hold the amount before interest expense, whatever adds up.
    [Theory]
    [InlineData(1700, null)]
    [InlineData(1600, BankRevenueBasis.Net)]
    public void ARepeat_UnderATagThatNamesNetRevenue_CarriesOnlyThatMeasure(
        int total,
        BankRevenueBasis? expected
    )
    {
        var (measures, selected) = Measures(
            $"""
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY NETREV={total} NII=1200 NONII=400 IE=100
            0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY NETREV={total} NII=1200
            """
        );

        measures.BasisOf(selected).Should().Be(expected);
    }

    // Lines in thousands can miss their total by two thousand. Only a stated precision says that they are in thousands.
    [Theory]
    [InlineData("REV=1702111 NII=1200111 NONII=400111 IE=99887", true, null)]
    [InlineData("REV=1702111@-3 NII=1200111@-3 NONII=400111@-3 IE=99887@-3", true, null)]
    [InlineData(
        "REV=1700111@-3 NII=1200111@-3 NONII=400111@-3 IE=99887@-3",
        false,
        BankRevenueBasis.BeforeInterest
    )]
    [InlineData("REV=1700111@-3 NII=1200111@-3 NONII=400111@-3 IE=99887", true, null)]
    public void IsContradicted_TakesOnlyAStatedPrecisionForRounding(
        string lines,
        bool contradicted,
        BankRevenueBasis? expected
    )
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY " + lines
        );

        measures.BasisOf(selected).Should().Be(expected);
        measures.IsContradicted(selected).Should().Be(contradicted);
    }

    // Four amounts in thousands, each up to half a thousand off, can miss their sum by two. The net year makes the history
    // hold both measures.
    private const string RoundedLines = "NII=17285@-3 NONII=10123@-3 IE=5151@-3";

    private static string Rounded(string total) =>
        $"""
            0000000001-20-000001 10-K 2020-04-14 2018-01-01 2018-12-31 2018 FY {total} {RoundedLines} GROSS=22437@-3
            0000000001-21-000001 10-K 2021-03-29 2019-01-01 2019-12-31 2019 FY REV=49684 NII=21368 NONII=18796 IE=9520
            0000000001-24-000001 10-K 2024-03-15 2021-01-01 2021-12-31 2021 FY NII=92481 NONII=86988 IE=11065
            """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATotalWithinTheStatedPrecisionOfItsLines_KeepsItsGrowth(bool original)
    {
        await Seed(Rounded("REV=32561@-3"));

        var rows = await Years(original);

        rows[2018].Value.Should().Be(32_561_000m);
        rows[2018].RevenueMeasure.Should().Be("before interest expense");
        rows[2019].YearChangeRefusal.Should().BeNull();
    }

    [Fact]
    public async Task ATotalOneUnitBeyondTheStatedPrecision_StaysUnconfirmed()
    {
        await Seed(Rounded("REV=32562@-3"));

        var rows = await Years();

        rows[2018].RevenueMeasure.Should().Be("unconfirmed");
        rows[2019].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
    }

    [Theory]
    [InlineData(
        "REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3",
        BankRevenueBasis.BeforeInterest
    )]
    // Any amount that takes part without a stated precision leaves only exact equality.
    [InlineData("REV=32561 NII=17285@-3 NONII=10123@-3 IE=5151@-3", null)]
    [InlineData("REV=32561@-3 NII=17285 NONII=10123@-3 IE=5151@-3", null)]
    [InlineData("REV=32561@-3 NII=17285@-3 NONII=10123 IE=5151@-3", null)]
    [InlineData("REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151", null)]
    // QCR's total for 2016 misses its lines by 1,986 dollars, each stated to the dollar.
    [InlineData("REV=137502.624@0 NII=94516.777@0 NONII=31036.875@0 IE=11950.958@0", null)]
    // Interest expense takes no part in a net total, so its coarse precision allows that one nothing.
    [InlineData("REV=1600522@-3 NII=1200111@-3 NONII=400111@-3 IE=5000000@-6", null)]
    // An interest expense no larger than the allowance fits both measures.
    [InlineData("REV=32561.111@-3 NII=17285.111@-3 NONII=15275.111@-3 IE=0.9@-3", null)]
    // The gap is inside the allowance, and another line of the report says otherwise.
    [InlineData("REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 IE=5152@-3", null)]
    [InlineData("REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 GROSS=22500@-3", null)]
    [InlineData("REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 NETREV=27500@-3", null)]
    [InlineData(
        "REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 GROSS=22437@-3 NETREV=27409@-3",
        BankRevenueBasis.BeforeInterest
    )]
    public void ATotal_IsItsLinesOnlyWithinEachOnesStatedPrecision(
        string lines,
        BankRevenueBasis? expected
    )
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY " + lines
        );

        measures.BasisOf(selected).Should().Be(expected);
    }

    private const string ExactProvisionRepeat = """
        0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=27408@-3 NII=17285@-3 NONII=10123.111@0 IE=5151@-3 AFTER=17284.889 PROV=0.111
        0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=27408
        0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=1600 NII=1200 NONII=400 IE=100
        """;

    // The after-provision lines add up exactly and the net sum is within the stated rounding. The reported provision
    // misses the exact difference, so the tag remains eligible to test what its repeat can inherit.
    [Fact]
    public void ARepeat_OfATotalAfterTheProvision_InheritsNoNetMeasure()
    {
        var (measures, revenue) = Measures(
            ExactProvisionRepeat.Replace("PROV=0.111", "PROV=0.112", StringComparison.Ordinal),
            out _
        );

        measures.BasisOf(revenue[0]).Should().Be(BankRevenueBasis.AfterProvision);
        measures.BasisOf(revenue[1]).Should().BeNull();
        measures.Compare(revenue[2], revenue[1]).Should().Be(BankMeasureComparison.Unconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnnualRevenue_UsesTheFiledNetSumInsteadOfTheAfterProvisionRepeat(
        bool original
    )
    {
        await Seed(ExactProvisionRepeat);

        var rows = await Years(original);

        (rows[2021].Value, rows[2021].Filed, rows[2021].RevenueMeasure)
            .Should()
            .Be((27_408_111m, (DateOnly?)new DateOnly(2022, 3, 5), "after interest expense"));
        rows[2022].YearChangeRefusal.Should().BeNull();
    }

    [Fact]
    public void ARepeat_OfAYearWithoutInterestExpense_IsEitherMeasureToo()
    {
        var (measures, revenue) = Measures(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1600 NII=1200 NONII=400 IE=0
            0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=1600 NII=1200
            """,
            out _
        );

        measures.IsEither(revenue[1]).Should().BeTrue();
    }

    // Each line is within rounding of the lines beside it, and misses the total by three thousand through the measure:
    // 22,435 and 10,123, or 27,407 and 5,151, make 32,558.
    [Theory]
    [InlineData("GROSS=22435@-3")]
    [InlineData("NETREV=27407@-3")]
    public void ALineThatMissesTheTotalThroughTheMeasure_ProvesNothing(string other)
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 "
                + other
        );

        measures.BasisOf(selected).Should().BeNull();
        measures.IsContradicted(selected).Should().BeTrue();
    }

    // The filed expense is zero, so the rounded total is the one before it and the one after it.
    [Fact]
    public void ARoundedYearWithoutInterestExpense_IsEitherMeasure()
    {
        var (measures, _) = Measures(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=27408@-3 NII=17285@-3 NONII=10123.111@0 IE=0@-3
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=1700 NII=1200 NONII=400 IE=100
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY NETREV=1600 NII=1200 NONII=400 IE=100
            """,
            out var years
        );

        measures.IsEither(years[2021]).Should().BeTrue();
        measures.Compare(years[2022], years[2021]).Should().Be(BankMeasureComparison.Same);
        measures.Compare(years[2023], years[2021]).Should().Be(BankMeasureComparison.Same);
    }

    // What the precision check refuses is no reason for the contradiction check to let growth through.
    [Theory]
    // The finer of two precisions of one line allows 501 thousandths, and the net sum misses by 889.
    [InlineData("REV=27409@-3 NII=17285@-3 NII=17285@0 NONII=10123.111@0 IE=5151", false)]
    // An amount worked out from others has no precision of its own.
    [InlineData("REV=1700223@-3 NII=1200111@-3 NONII=400111@-3 IE=99999@-3", true)]
    public void AGapThePrecisionCheckRefuses_IsAContradiction(string lines, bool isComputed)
    {
        var measures = Measures(
            $"""
            0000000001-23-000001 10-K 2023-03-05 2021-01-01 2021-12-31 2021 FY {lines}
            0000000001-24-000001 10-K 2024-03-05 2022-01-01 2022-12-31 2022 FY REV=1600 NII=1200 NONII=400
            """,
            out var years,
            out _,
            false,
            recorded =>
            {
                var at = recorded.FindIndex(f => f.Tag == RecordedBankQuarters.Tags["NII"]);
                var (tag, filed) = recorded[at];
                var copy = filed.RestampedAsComputed(filed.FiscalYear, filed.FiscalPeriod);
                copy.Decimals = filed.Decimals;
                recorded[at] = (tag, isComputed ? copy : filed);
            }
        );

        measures.BasisOf(years[2021]).Should().BeNull();
        measures.IsContradicted(years[2021]).Should().BeTrue();
        measures.Compare(years[2022], years[2021]).Should().Be(BankMeasureComparison.Unconfirmed);
    }

    // The total names no document, its lines are in one and its interest income in another.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Evidence_OfTwoDocuments_ProvesNothing(bool isSplit)
    {
        var (one, other) = (Guid.NewGuid(), Guid.NewGuid());
        var measures = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=32561@-3 NII=17285@-3 NONII=10123@-3 IE=5151@-3 GROSS=22437@-3",
            out var years,
            out _,
            false,
            recorded =>
            {
                foreach (
                    var (tag, fact) in recorded.Where(f =>
                        f.Tag != RecordedBankQuarters.Tags["REV"]
                    )
                )
                    fact.DocumentId =
                        isSplit && tag == RecordedBankQuarters.Tags["GROSS"] ? other : one;
            }
        );

        measures.BasisOf(years[2021]).Should().Be(isSplit ? null : BankRevenueBasis.BeforeInterest);
    }

    // Interest expense takes no part in the net sum, so its coarse precision explains nothing there.
    [Theory]
    [InlineData("IE=5000000@-6", true)]
    [InlineData("IE=5000000@-3", true)]
    public void IsContradicted_CountsOnlyTheLinesOfTheMeasure(string expense, bool contradicted)
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY REV=1600522@-3 NII=1200111@-3 NONII=400111@-3 "
                + expense
        );

        measures.IsContradicted(selected).Should().Be(contradicted);
    }

    // Only the ends of a change count, but every year of a sum.
    [Fact]
    public void Compare_TestsTheEndsOfAChangeAndEveryYearOfASum()
    {
        var (measures, _) = Measures(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=1600 NII=1200 NONII=400 IE=100
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY REV=1700 NII=1200 NONII=400 IE=100
            0000000001-25-000001 10-K 2025-03-05 2024-01-01 2024-12-31 2024 FY REV=1650 NII=1200
            """,
            out var years
        );

        measures.Compare(years[2023], years[2021]).Should().Be(BankMeasureComparison.Same);
        measures.Compare(years[2022], years[2021]).Should().Be(BankMeasureComparison.Changed);
        measures.Compare(years[2024], years[2023]).Should().Be(BankMeasureComparison.Unconfirmed);
        measures
            .Compare([years[2021], years[2022], years[2023]])
            .Should()
            .Be(BankMeasureComparison.Changed);
    }

    // A missing line is no reason for doubt while the bank's history holds one measure.
    [Fact]
    public void Compare_AnIncompleteHistoryOfOneMeasure_IsUnquestioned()
    {
        var (measures, _) = Measures(
            """
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY REV=1700 NII=1200 NONII=400 IE=100
            0000000001-25-000001 10-K 2025-03-05 2024-01-01 2024-12-31 2024 FY REV=1650 NII=1200
            """,
            out var years
        );

        measures.Compare(years[2024], years[2023]).Should().Be(BankMeasureComparison.Unquestioned);
    }

    // Each report states the total before interest expense, the one net of it and the expense: 9,760 and 150 million make
    // 9,910. Noninterest income is no part of that proof.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RaymondJames_ATotalItsReportReconcilesWithItsNetOne_KeepsItsGrowth(
        bool original
    )
    {
        await Seed(RecordedBankQuarters.RaymondJames);

        var rows = await Years(original);

        rows[2022].Value.Should().Be(11_308_000_000m);
        foreach (var year in new[] { 2021, 2022, 2023 })
            rows[year].YearChangeRefusal.Should().BeNull();
        foreach (var year in new[] { 2017, 2022 })
            rows[year].FiveYearChangeRefusal.Should().BeNull();
    }

    // The net total and the expense have to make the total to the unit, one amount each.
    [Theory]
    [InlineData("REV=1700 NETREV=1600 IE=100 NII=1200", BankRevenueBasis.BeforeInterest)]
    [InlineData("REV=1700 NETREV=1600 IEO=100 NII=1200", BankRevenueBasis.BeforeInterest)]
    [InlineData("REV=1701 NETREV=1600 IE=100 NII=1200", null)]
    [InlineData("REV=1700 NETREV=1600 NII=1200", null)]
    [InlineData("REV=1700 NETREV=1600 NETREV=1650 IE=100 NII=1200", null)]
    [InlineData("REV=1700 NETREV=1600 IE=100 IEO=90 NII=1200", null)]
    public void ATotalBesideItsNetOne_IsProvenByTheExpenseBetweenThem(
        string lines,
        BankRevenueBasis? expected
    )
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY " + lines
        );

        measures.BasisOf(selected).Should().Be(expected);
    }

    // The tag names net revenue, and its amount is the two lines and the interest expense added up.
    [Fact]
    public void ATotalUnderATagThatNamesNetRevenue_IsNeverBeforeInterestExpense()
    {
        var (measures, selected) = Measures(
            "0000000001-24-000001 10-K 2024-03-05 2021-01-01 2021-12-31 2021 FY NETREV=1700 NII=1200 NONII=400 IE=100"
        );

        measures.BasisOf(selected).Should().BeNull();
    }

    // Without interest expense the total before it and the one after it are one amount, which goes with either.
    [Theory]
    [InlineData("REV=1600")]
    [InlineData("NETREV=1600")]
    public void AYearWithoutInterestExpense_IsEitherMeasureAndRefusesNothing(string total)
    {
        var (measures, _) = Measures(
            $"""
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=1700 NII=1200 NONII=400 IE=100
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY {total} NII=1200 NONII=400 IE=0
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY NETREV=1600 NII=1200 NONII=400 IE=100
            """,
            out var years
        );

        measures.BasisOf(years[2022]).Should().BeNull();
        measures.Compare(years[2022], years[2021]).Should().Be(BankMeasureComparison.Same);
        measures.Compare(years[2023], years[2022]).Should().Be(BankMeasureComparison.Same);
        measures.Compare(years[2023], years[2021]).Should().Be(BankMeasureComparison.Changed);
    }

    private const string AfterProvision = "after interest expense and loan-loss provision";

    // First Horizon's reports with another provision than their lines make, where they state one at all. Such a report does
    // not settle that its total is the line after the provision, so the total stays as tagged, on a measure of its own.
    private static readonly string UnsettledProvision = Regex.Replace(
        RecordedBankQuarters.FirstHorizon,
        "PROV2=(?=[1-9])",
        "PROV2=9"
    );

    // Totals after the provision are a measure of their own. They compare with each other, and a net one is another
    // measure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstHorizon_TotalsAfterTheProvision_CompareWithEachOtherAlone(bool original)
    {
        await Seed(UnsettledProvision);

        var rows = await Years(original);

        rows[2012].YearChangeRefusal.Should().BeNull();
        rows[2016].FiveYearChangeRefusal.Should().BeNull();
        rows[2023].YearChangeRefusal.Should().BeNull();
        rows[2023].FiveYearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        (await Text())
            .Should()
            .Contain("before interest expense, after it, or after the loan-loss provision as well");
    }

    // The report for 2017 states a provision of zero, so its interest line is one amount before and after it. That year
    // goes with the totals on either side, and its label says why. It makes no others comparable.
    [Fact]
    public async Task FirstHorizon_AYearWithoutAProvision_IsBothMeasuresInItsLabelAndItsGrowth()
    {
        await Seed(UnsettledProvision);

        var rows = await Years();

        rows[2016].RevenueMeasure.Should().Be(AfterProvision);
        rows[2017].RevenueMeasure.Should().Be("after interest expense, no loan-loss provision");
        rows[2018].RevenueMeasure.Should().Be(AfterProvision);
        rows[2022].RevenueMeasure.Should().Be("after interest expense");
        rows[2017].YearChangeRefusal.Should().BeNull();
        rows[2017].FiveYearChangeRefusal.Should().BeNull();
        rows[2018].YearChangeRefusal.Should().BeNull();
        rows[2022].FiveYearChangeRefusal.Should().BeNull();

        var (measures, _) = Measures(UnsettledProvision, out var years);
        measures.Compare([years[2016], years[2017]]).Should().Be(BankMeasureComparison.Same);
        measures.Compare([years[2017], years[2022]]).Should().Be(BankMeasureComparison.Same);
        measures
            .Compare([years[2016], years[2017], years[2022]])
            .Should()
            .Be(BankMeasureComparison.Changed);
    }

    private const string NoInterest = "REV=830 NII=720 NONII=110 IE=0 AFTER=700 PROV=20|";
    private const string NoExpenseLine =
        "REV=810 NII=720 NONII=110 AFTER=700 PROV=21|" + AfterProvision;
    private const string NetYear =
        "REV=800 NII=700 NONII=100 IE=50 AFTER=660 PROV=40|after interest expense";
    private const string AfterYear =
        "REV=760 NII=700 NONII=100 IE=50 AFTER=660 PROV=41|" + AfterProvision;

    // No interest expense says nothing of the provision, and a missing interest expense line leaves a total after the
    // provision what it is. Either way the two years are two measures. The net year after them keeps the tagged totals: a
    // history whose newest total is after the provision shows the sum of the two lines instead. So does a total whose report
    // settles that it is after the provision, and the provisions here miss that by one.
    [Theory]
    [InlineData(AfterYear, NoInterest)]
    [InlineData(NoInterest, AfterYear)]
    [InlineData(NetYear, NoExpenseLine)]
    [InlineData(NoExpenseLine, NetYear)]
    public async Task ATotalAfterTheProvision_BesideAnotherMeasure_IsAChangeOfMeasure(
        string first,
        string second
    )
    {
        var (earlier, later) = (first.Split('|'), second.Split('|'));
        await Seed(
            $"""
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY {earlier[0]}
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY {later[0]}
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY REV=900 NII=780 NONII=120 IE=60 AFTER=770 PROV=10
            """
        );

        var rows = await Years();

        $"REV={rows[2021].Value / 1_000m:0}".Should().Be(earlier[0].Split(' ')[0]);
        $"REV={rows[2022].Value / 1_000m:0}".Should().Be(later[0].Split(' ')[0]);
        rows[2022].YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
        (rows[2021].RevenueMeasure ?? "").Should().Be(earlier[1]);
        (rows[2022].RevenueMeasure ?? "").Should().Be(later[1]);
    }

    // As filed, each total after the provision gives its place to the year's two lines, and every year is on one basis.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstHorizon_ItsTotalsAfterTheProvision_ReadAsTheSumsOfTheSameReports(
        bool original
    )
    {
        await Seed(RecordedBankQuarters.FirstHorizon);

        var rows = await Years(original);

        rows.ToDictionary(row => row.Key, row => row.Value.Value / 1_000m)
            .Should()
            .BeEquivalentTo(
                new Dictionary<int, decimal>
                {
                    [2011] = 1486843,
                    [2012] = 1359996,
                    [2016] = 1281525,
                    [2017] = 1332533,
                    [2018] = 1943105,
                    [2022] = 3207000,
                    [2023] = 3467000,
                }
            );
        rows.Values.Should()
            .OnlyContain(row => row.YearChangeRefusal == null && row.FiveYearChangeRefusal == null);
    }

    // Only the report for 2018 states another provision than its lines make. That year keeps its tag and the measure of
    // its own, beside years that read as net totals. 2017, without a provision, goes with both.
    [Fact]
    public async Task FirstHorizon_AYearWhoseTagStays_ComparesOnlyWithItsLike()
    {
        await Seed(RecordedBankQuarters.FirstHorizon.Replace("PROV2=7000", "PROV2=7001"));

        var rows = await Years();

        (rows[2016].Value, rows[2016].RevenueMeasure)
            .Should()
            .Be((1_281_525_000m, "after interest expense"));
        (rows[2018].Value, rows[2018].RevenueMeasure).Should().Be((1_936_105_000m, AfterProvision));
        rows[2017].YearChangeRefusal.Should().BeNull();
        rows[2018].YearChangeRefusal.Should().BeNull();
        rows[2022].FiveYearChangeRefusal.Should().BeNull();
        rows[2023].FiveYearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisChanged);
    }

    // Its provision misses the lines by one, so the tagged total stays.
    private const string AfterAlone =
        "0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=760 NII=700 NONII=100 IE=50 AFTER=660 PROV=41\n";

    // The history holds no second measure. The other year still proves none, and a total after the provision is one that
    // few banks state, so nothing says that the two go together.
    [Theory]
    [InlineData("2022-01-01 2022-12-31 2022 FY REV=820 NII=700")]
    [InlineData("2020-01-01 2020-12-31 2020 FY REV=820 NII=700")]
    public void Compare_ATotalAfterTheProvisionBesideAnUnprovenOne_IsUnconfirmed(string other)
    {
        var (measures, revenue) = Measures(
            AfterAlone + "0000000001-23-000001 10-K 2023-03-05 " + other,
            out _
        );

        measures.Compare(revenue[0], revenue[1]).Should().Be(BankMeasureComparison.Unconfirmed);
        measures.Compare(revenue[1], revenue[0]).Should().Be(BankMeasureComparison.Unconfirmed);
    }

    [Fact]
    public async Task AnUnprovenYearAfterATotalAfterTheProvision_ShowsNoGrowthAndNamesTheMeasure()
    {
        await Seed(
            AfterAlone
                + "0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=820 NII=700"
        );

        (await Years())[2022]
            .YearChangeRefusal.Should()
            .Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
        (await Text())
            .Should()
            .Contain(
                "on one basis, before interest expense, after it, or after the loan-loss provision as well"
            );
    }

    // 700 + 100 + 50 is before interest expense.
    [Theory]
    [InlineData(
        "REV=760 NII=700 NONII=100 IE=50 AFTER=660 PROV=40",
        "REV=850 NII=700 NONII=100 IE=50 AFTER=660 PROV=40"
    )]
    [InlineData(
        "REV=850 NII=700 NONII=100 IE=50 AFTER=660 PROV=40",
        "REV=760 NII=700 NONII=100 IE=50 AFTER=660 PROV=40"
    )]
    public void Compare_ATotalAfterTheProvisionBesideOneBeforeInterestExpense_IsAChange(
        string first,
        string second
    )
    {
        var (measures, _) = Measures(
            $"""
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY {first}
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY {second}
            """,
            out var years
        );

        measures.Compare(years[2022], years[2021]).Should().Be(BankMeasureComparison.Changed);
    }

    // Equal interest lines before and after the provision say nothing by themselves: one recorded report states no
    // provision beside them, and BOK Financial's for 2014 states 858 thousand under one tag and zero under another. Only an
    // undisputed zero of the same report makes the net total one after the provision too.
    [Theory]
    [InlineData("NII=700 AFTER=700 PROV=0", "after interest expense, no loan-loss provision", true)]
    [InlineData(
        "NII=700 AFTER=700 PROV=0 PROV2=0",
        "after interest expense, no loan-loss provision",
        true
    )]
    [InlineData("NII=700 AFTER=700", "after interest expense", false)]
    [InlineData("NII=700 AFTER=700 PROV=1 PROV2=0", "after interest expense", false)]
    [InlineData("NII=700 AFTER=700 PROV=0 PROV=1", "after interest expense", false)]
    public async Task ANetTotal_IsAfterTheProvisionTooOnlyWhereItsReportStatesAZeroOne(
        string lines,
        string label,
        bool isBoth
    )
    {
        await Seed(
            AfterAlone
                + $"0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=800 NONII=100 IE=50 {lines}"
        );

        var row = (await Years())[2022];

        row.RevenueMeasure.Should().Be(label);
        row.YearChangeRefusal.Should().Be(isBoth ? null : ChangeRefusal.BankRevenueBasisChanged);
    }

    // No net interest line anywhere in the history, and a year whose total is every measure at once.
    [Theory]
    [InlineData("REV=760 AFTER=660 NONII=100", AfterProvision)]
    [InlineData(
        "REV=800 NII=700 NONII=100 IE=0 AFTER=700 PROV=0",
        "after interest expense, no loan-loss provision"
    )]
    [InlineData("REV=800 NII=700 NONII=100 IE=0", null)]
    public async Task AYearlyRow_IsLabelledByWhatItsReportStates(string lines, string label)
    {
        await Seed("0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY " + lines);

        (await Years())[2021].RevenueMeasure.Should().Be(label);
    }

    // One thousand off is no proof of any measure.
    [Fact]
    public async Task ATotalThatOnlyComesNearTheLineAfterTheProvision_StaysUnconfirmed()
    {
        await Seed(RecordedBankQuarters.FirstHorizon.Replace("AFTER=610667", "AFTER=610668"));

        var row = (await Years())[2012];

        row.RevenueMeasure.Should().Be("unconfirmed");
        row.YearChangeRefusal.Should().Be(ChangeRefusal.BankRevenueBasisUnconfirmed);
    }

    // A bank that totals some years after the provision and others before it holds two measures, so a year that proves
    // neither can be either.
    [Fact]
    public void Compare_AnUnprovenYearInAHistoryWithTotalsAfterTheProvision_IsUnconfirmed()
    {
        var (measures, _) = Measures(
            """
            0000000001-22-000001 10-K 2022-03-05 2021-01-01 2021-12-31 2021 FY REV=760 NII=700 NONII=100 IE=50 AFTER=660 PROV=40
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY REV=800 NII=700 NONII=100 IE=50 AFTER=660 PROV=40
            0000000001-24-000001 10-K 2024-03-05 2023-01-01 2023-12-31 2023 FY REV=820 NII=700
            """,
            out var years
        );

        measures.BasisOf(years[2023]).Should().BeNull();
        measures.Compare(years[2023], years[2022]).Should().Be(BankMeasureComparison.Unconfirmed);
    }

    // First BanCorp's 2013 is before interest expense, the years on both sides are not. QCR's 2016 is confirmed as neither.
    public static TheoryData<string, string[]> LabelledYears() =>
        new()
        {
            {
                RecordedBankQuarters.FirstBanCorp,
                [
                    "2012 after interest expense",
                    "2013 before interest expense",
                    "2014 after interest expense",
                ]
            },
            { RecordedBankQuarters.Qcr, ["2016 unconfirmed"] },
            {
                RecordedBankQuarters.FirstHorizon,
                [
                    "2012 after interest expense",
                    "2017 after interest expense, no loan-loss provision",
                    "2018 after interest expense",
                ]
            },
            {
                RecordedBankQuarters.RaymondJames,
                ["2021 before interest expense", "2022 before interest expense"]
            },
        };

    [Theory]
    [MemberData(nameof(LabelledYears))]
    public async Task EachYearlyRow_CarriesItsOwnMeasure(string recorded, string[] labels)
    {
        await Seed(recorded);

        (await Text())
            .Split('\n')
            .Where(line => line.Contains("| FY |"))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Select(cells => $"{cells[3]} {cells[^2]}")
            .Should()
            .Contain(labels);
    }

    private static (BankAnnualMeasures Measures, FinancialFact Selected) Measures(
        string rows,
        bool original = false
    )
    {
        var measures = Measures(rows, out _, out var revenue, original);
        // The alias's first-ranked tag comes first.
        return (measures, revenue.First(f => f.AccessionNumber == "0000000001-24-000001"));
    }

    private static (BankAnnualMeasures Measures, List<FinancialFact> Revenue) Measures(
        string rows,
        out Dictionary<int, FinancialFact> years
    )
    {
        var measures = Measures(rows, out years, out var revenue, false);
        return (measures, revenue);
    }

    private static BankAnnualMeasures Measures(
        string rows,
        out Dictionary<int, FinancialFact> years,
        out List<FinancialFact> revenue,
        bool original,
        Action<List<(string Tag, FinancialFact Fact)>> change = null
    )
    {
        var recorded = RecordedBankQuarters.Read(rows);
        var ids = recorded
            .Select(f => f.Tag)
            .Distinct()
            .ToDictionary(tag => tag, _ => Guid.NewGuid());
        var issuer = Guid.NewGuid();
        foreach (var (tag, fact) in recorded)
            (fact.EquityIssuerId, fact.FinancialConceptId) = (issuer, ids[tag]);
        change?.Invoke(recorded);
        List<FinancialFact> Of(string line) =>
            recorded
                .Where(f => f.Tag == RecordedBankQuarters.Tags[line])
                .Select(f => f.Fact)
                .ToList();
        revenue = [.. Of("REV"), .. Of("NETREV")];
        years = revenue
            .GroupBy(f => f.FiscalYear)
            .ToDictionary(year => year.Key, year => year.MaxBy(f => f.FiledDate));
        return new BankTopLineFacts.Components(Of("NII"), Of("NONII"), [.. Of("IE"), .. Of("IEO")])
            .With(
                new BankTopLineFacts.ProofReading(
                    BankSumProof.None,
                    recorded,
                    [.. recorded.Where(f => BankProvisionLines.Tags.Contains(f.Tag))]
                )
            )
            .ReadAnnualMeasures(
                ids.ToDictionary(
                    pair => pair.Value,
                    pair => new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, pair.Key)
                ),
                revenue,
                [.. years.Values],
                original
            );
    }

    private async Task<List<FinancialFactCaptureRow>> Rows(
        bool original = false,
        string period = null
    )
    {
        using var capture = McpResultCapture.Begin();
        await Facts()
            .GetFinancialFact(
                "BANK",
                "revenue",
                fiscalPeriod: period,
                asOriginallyReported: original
            );
        return [.. capture.Get<FinancialFactHistoryCapture>()?.Rows ?? []];
    }

    private async Task<Dictionary<int, FinancialFactCaptureRow>> Years(bool original = false) =>
        (await Rows(original, "FY")).ToDictionary(row => row.FiscalYear);

    private Task<string> Text() => Facts().GetFinancialFact("BANK", "revenue", fiscalPeriod: "FY");

    private async Task Seed(string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BANK",
            Name: "Bank Bancorp",
            Cik: "0000936528"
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
