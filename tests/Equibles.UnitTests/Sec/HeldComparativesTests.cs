using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

// Figures and SEC's fiscal labels as filed.
public class HeldComparativesTests
{
    private const string Contracts = "RevenueFromContractWithCustomerExcludingAssessedTax";

    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static FiledFigure Figure(
        string accession,
        string filed,
        string tag,
        string start,
        string end,
        int filingYear,
        SecFiscalPeriod filingPeriod = SecFiscalPeriod.FullYear,
        decimal value = 0m,
        string unit = "USD"
    ) =>
        new(
            FactTaxonomy.UsGaap,
            tag,
            unit,
            Day(start),
            Day(end),
            value,
            accession,
            Day(filed),
            filingPeriod == SecFiscalPeriod.FullYear,
            filingYear,
            filingPeriod
        );

    private static HistoricalFiscalCalendar YearEnd(int month, int day) => new([], [], month, day);

    // BNSF's 10-K for 2022 states revenue of $25,888 million as contract revenue. Its 10-K for 2023
    // repeats that and tags $104 million of 2022 as Revenues, which the revenue line ranks first.
    [Fact]
    public void Find_LaterReportAddsAnotherTagOfTheLine_StaysWithThatReport()
    {
        const string own = "0000934612-23-000005";
        const string later = "0000934612-24-000005";
        FiledFigure[] figures =
        [
            Figure(own, "2023-02-27", Contracts, "2022-01-01", "2022-12-31", 2022),
            Figure(later, "2024-02-26", Contracts, "2022-01-01", "2022-12-31", 2023),
            Figure(later, "2024-02-26", "Revenues", "2022-01-01", "2022-12-31", 2023),
            Figure(later, "2024-02-26", "Revenues", "2023-01-01", "2023-12-31", 2023),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [2] = (2023, SecFiscalPeriod.FullYear),
                }
            );
    }

    // PS Business Parks was bought in July 2022, so its next 10-K covers the five months after that
    // and repeats 2021 as its only full year, under another tag.
    [Fact]
    public void Find_ReportOfAShortPeriod_KeepsItsComparativeInItsOwnYear()
    {
        const string later = "0000866368-23-000007";
        FiledFigure[] figures =
        [
            Figure(
                "0000866368-22-000006",
                "2022-02-22",
                "RevenueFromContractWithCustomerIncludingAssessedTax",
                "2021-01-01",
                "2021-12-31",
                2021
            ),
            Figure(later, "2023-02-28", "Revenues", "2021-01-01", "2021-12-31", 2022),
            Figure(later, "2023-02-28", "Revenues", "2022-07-20", "2022-12-31", 2022),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [1] = (2022, SecFiscalPeriod.FullYear),
                }
            );
    }

    // SEC names Airgas's years for the one they start in, so its 10-K for the year ended March 2014
    // carries 2013: the number of the very year the comparative must stay out of.
    [Fact]
    public void Find_FilingNamedForItsStartYear_TakesTheFilingsOwnFiscalYear()
    {
        const string later = "0000804212-14-000014";
        FiledFigure[] figures =
        [
            Figure(
                "0000804212-13-000015",
                "2013-05-22",
                "SalesRevenueNet",
                "2012-04-01",
                "2013-03-31",
                2012
            ),
            Figure(later, "2014-05-29", "Revenues", "2012-04-01", "2013-03-31", 2013),
            Figure(later, "2014-05-29", "SalesRevenueNet", "2013-04-01", "2014-03-31", 2013),
        ];

        HeldComparatives
            .Find(figures, YearEnd(3, 31))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [1] = (2014, SecFiscalPeriod.FullYear),
                }
            );
    }

    // The same tag restated is the restatement a year has to show, and a line the year's own report
    // does not state replaces nothing.
    [Fact]
    public void Find_SameTagOrNewLine_IsNotHeldBack()
    {
        const string later = "0001378706-17-000008";
        FiledFigure[] figures =
        [
            Figure(
                "0001378706-16-000176",
                "2016-03-30",
                "SalesRevenueNet",
                "2015-01-01",
                "2015-12-31",
                2013,
                value: 8_578_000m
            ),
            Figure(
                later,
                "2017-03-21",
                "SalesRevenueNet",
                "2015-01-01",
                "2015-12-31",
                2016,
                value: 7_890_000m
            ),
            Figure(later, "2017-03-21", "NetIncomeLoss", "2015-01-01", "2015-12-31", 2016),
            Figure(later, "2017-03-21", "NetIncomeLoss", "2016-01-01", "2016-12-31", 2016),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // The ODP Corporation's 10-K for 2022 repeats 2020 under the label its own report has, so readers
    // already weigh the two together.
    [Fact]
    public void Find_ComparativeAlreadyLabelledWithItsYear_IsNotHeldBack()
    {
        const string continuing = "NetCashProvidedByUsedInOperatingActivitiesContinuingOperations";
        const string later = "0001564590-23-002902";
        FiledFigure[] figures =
        [
            Figure(
                "0001564590-21-008074",
                "2021-02-24",
                continuing,
                "2019-12-29",
                "2020-12-26",
                2020
            ),
            Figure(
                later,
                "2023-03-01",
                "NetCashProvidedByUsedInOperatingActivities",
                "2019-12-29",
                "2020-12-26",
                2020
            ),
            Figure(later, "2023-03-01", continuing, "2021-12-26", "2022-12-31", 2022),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // EMCORE closed September 2019 with $109.6 million of assets; the lease standard opened the next
    // day with $114.4 million, which is no closing balance of fiscal 2019.
    [Fact]
    public void Find_OpeningBalanceDaysAfterTheYearEnd_StaysWithItsQuarter()
    {
        const string annual = "0000808326-19-000055";
        const string quarterly = "0001558370-20-000645";
        FiledFigure[] figures =
        [
            Figure(annual, "2019-12-10", "NetIncomeLoss", "2018-10-01", "2019-09-30", 2019),
            Figure(annual, "2019-12-10", "Assets", "2019-09-30", "2019-09-30", 2019),
            Figure(
                quarterly,
                "2020-02-10",
                "Assets",
                "2019-09-30",
                "2019-09-30",
                2020,
                SecFiscalPeriod.Q1
            ),
            Figure(
                quarterly,
                "2020-02-10",
                "Assets",
                "2019-10-01",
                "2019-10-01",
                2020,
                SecFiscalPeriod.Q1
            ),
            Figure(
                quarterly,
                "2020-02-10",
                "NetIncomeLoss",
                "2019-10-01",
                "2019-12-31",
                2020,
                SecFiscalPeriod.Q1
            ),
        ];

        HeldComparatives
            .Find(figures, YearEnd(9, 30))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)> { [3] = (2020, SecFiscalPeriod.Q1) }
            );
    }

    // Priveterra's first 10-K, for December 2020, holds no full year. A later 10-Q states the equity
    // of the day its offering closed, twelve days after that year end.
    [Fact]
    public void Find_BalanceDaysAfterAYearEndWithoutAFullYear_StaysWithItsQuarter()
    {
        const string quarterly = "0001193125-21-335381";
        FiledFigure[] figures =
        [
            Figure(
                "0001193125-21-098455",
                "2021-03-29",
                "StockholdersEquity",
                "2020-12-31",
                "2020-12-31",
                2020
            ),
            Figure(
                quarterly,
                "2021-11-19",
                "StockholdersEquity",
                "2021-01-12",
                "2021-01-12",
                2021,
                SecFiscalPeriod.Q3
            ),
            Figure(
                quarterly,
                "2021-11-19",
                "NetIncomeLoss",
                "2021-07-01",
                "2021-09-30",
                2021,
                SecFiscalPeriod.Q3
            ),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)> { [1] = (2021, SecFiscalPeriod.Q3) }
            );
    }

    // Chico's 10-K for the year ended February 2019 opens it with $651 million of equity under the
    // very number the year before resolves to, because SEC names its years for their start.
    [Fact]
    public void Find_OpeningBalanceAlreadyLabelledWithTheYearBefore_StaysWithItsReport()
    {
        const string later = "0000897429-19-000061";
        const string equity = "StockholdersEquity";
        FiledFigure[] figures =
        [
            Figure(
                "0000897429-18-000043",
                "2018-03-13",
                "NetIncomeLoss",
                "2017-01-29",
                "2018-02-03",
                2017
            ),
            Figure(later, "2019-03-19", equity, "2018-02-03", "2018-02-03", 2018),
            Figure(later, "2019-03-19", equity, "2018-02-04", "2018-02-04", 2018),
            Figure(later, "2019-03-19", "NetIncomeLoss", "2018-02-04", "2019-02-02", 2018),
        ];

        HeldComparatives
            .Find(figures, YearEnd(1, 28))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [2] = (2019, SecFiscalPeriod.FullYear),
                }
            );
    }

    // The Container Store moved its year end from February to March, and the balance that ends the
    // five weeks between them belongs to neither year.
    [Fact]
    public void Find_BalanceEndingATransitionPeriod_StaysWithItsReport()
    {
        const string later = "0001047469-17-003752";
        FiledFigure[] figures =
        [
            Figure(later, "2017-06-01", "StockholdersEquity", "2016-02-27", "2016-02-27", 2016),
            Figure(later, "2017-06-01", "StockholdersEquity", "2016-04-02", "2016-04-02", 2016),
            Figure(later, "2017-06-01", "NetIncomeLoss", "2016-04-03", "2017-04-01", 2016),
        ];
        var calendar = new HistoricalFiscalCalendar(
            [],
            [],
            null,
            null,
            eras:
            [
                new FiscalCalendarEra(DateOnly.MinValue, Day("2016-02-27"), 2, 27),
                new FiscalCalendarEra(Day("2016-04-03"), DateOnly.MaxValue, 3, 30),
            ]
        );

        HeldComparatives
            .Find(figures, calendar)
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [1] = (2017, SecFiscalPeriod.FullYear),
                }
            );
    }

    // CYREN's 10-K for 2019 states 2017's closing equity with a digit too many: $471.01 million for
    // the $47.101 million of every report before it, exactly ten times.
    [Fact]
    public void Find_BalanceRestatedExactlyTenfold_StaysWithItsReport()
    {
        const string equity = "StockholdersEquity";
        const string later = "0001213900-20-008016";
        FiledFigure[] figures =
        [
            Year("0001213900-18-005079", "2018-04-27", "NetIncomeLoss", 2017, -15_648_000m, 2017),
            Balance("0001213900-18-005079", "2018-04-27", equity, 2017, 47_101_000m, 2017),
            Balance("0001213900-19-005130", "2019-03-28", equity, 2017, 47_101_000m, 2018),
            Year(later, "2020-03-30", "NetIncomeLoss", 2018, -19_414_000m, 2019),
            Balance(later, "2020-03-30", equity, 2017, 471_010_000m, 2019),
            Year(later, "2020-03-30", "NetIncomeLoss", 2019, -18_018_000m, 2019),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(4, 2019));
    }

    [Theory]
    [InlineData(99, false)]
    [InlineData(100, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(-10, true)]
    [InlineData(0, true)]
    [InlineData(11, false)]
    public void Find_LaterFigureOfTheSameTag_IsHeldOnlyOnATenfoldMoveASignChangeOrZero(
        int restated,
        bool held
    )
    {
        const string later = "0000000001-20-000001";
        FiledFigure[] figures =
        [
            Year("0000000001-19-000001", "2019-02-20", "OperatingIncomeLoss", 2018, 10m, 2018),
            Year(later, "2020-02-20", "OperatingIncomeLoss", 2018, restated, 2019),
            Year(later, "2020-02-20", "OperatingIncomeLoss", 2019, 33m, 2019),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Count.Should().Be(held ? 1 : 0);
    }

    // National Security Group's 10-K for 2016, whose rows SEC labels as a fourth quarter, repeats 2015's
    // earnings per share. That says nothing new: in 2015 it would only give the year a later filing date.
    // Two tenths of a percent apart is one figure in two roundings. Under the usual full-year stamp a
    // repeat takes its own year.
    [Theory]
    [InlineData(1.87, SecFiscalPeriod.Q4, true)]
    [InlineData(1.8735, SecFiscalPeriod.Q4, true)]
    [InlineData(1.88, SecFiscalPeriod.Q4, false)]
    [InlineData(1.87, SecFiscalPeriod.FullYear, false)]
    public void Find_LaterReportRepeatsTheOwnReportsYear_StaysThereOnlyUnderAFourthQuarterStamp(
        double repeated,
        SecFiscalPeriod stamp,
        bool held
    )
    {
        const string perShare = "EarningsPerShareBasic";
        const string later = "0000865058-17-000008";
        FiledFigure[] figures =
        [
            Year("0000865058-16-000073", "2016-03-18", perShare, 2015, 1.87m, 2015, "USD/shares"),
            Year(later, "2017-03-17", perShare, 2015, (decimal)repeated, 2016, "USD/shares") with
            {
                FilingPeriod = stamp,
            },
            Year(later, "2017-03-17", perShare, 2016, 1.22m, 2016, "USD/shares") with
            {
                FilingPeriod = stamp,
            },
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                held
                    ? new Dictionary<int, (int, SecFiscalPeriod)>
                    {
                        [1] = (2016, SecFiscalPeriod.Q4),
                    }
                    : []
            );
    }

    // The amendment is what readers show for the year, so the later comparative that repeats it moves
    // nothing, however far it is from the first report.
    [Fact]
    public void Find_LaterReportRepeatsTheAmendedFigure_IsNotHeldBack()
    {
        const string later = "0000000001-20-000001";
        FiledFigure[] figures =
        [
            Year("0000000001-19-000001", "2019-02-20", "NetIncomeLoss", 2018, 5m, 2018),
            Year("0000000001-19-000002", "2019-06-20", "NetIncomeLoss", 2018, -70m, 2018),
            Year(later, "2020-02-20", "NetIncomeLoss", 2018, -70m, 2019),
            Year(later, "2020-02-20", "NetIncomeLoss", 2019, 33m, 2019),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // Green Giant's 10-K for the year to September 2020 tags $3,702,172 to the year before and to the
    // one before that, which its own report and the next one gave as $5,242,917.
    [Fact]
    public void Find_FigureTaggedToTwoYears_StaysWithItsReport()
    {
        const string later = "0001104659-21-003878";
        FiledFigure Income(string accession, string filed, int year, decimal value, int report) =>
            Figure(
                accession,
                filed,
                "NetIncomeLoss",
                $"{year - 1}-10-01",
                $"{year}-09-30",
                report,
                value: value
            );
        FiledFigure[] figures =
        [
            Income("0001144204-19-001277", "2019-01-10", 2018, 5_242_917m, 2018),
            Income("0001104659-20-003927", "2020-01-14", 2018, 5_242_917m, 2019),
            Income("0001104659-20-003927", "2020-01-14", 2019, 3_702_172m, 2019),
            Income(later, "2021-01-13", 2018, 3_702_172m, 2020),
            Income(later, "2021-01-13", 2019, 3_702_172m, 2020),
            Income(later, "2021-01-13", 2020, 981_438m, 2020),
        ];

        HeldComparatives.Find(figures, YearEnd(9, 30)).Should().Equal(Held(3, 2020));
    }

    // Energen's 10-K for 2014 restates capital expenditure of 2012 and 2013 without its gas utility, and
    // the two restated years differ by 0.13%.
    [Fact]
    public void Find_TwoRestatedYearsNearlyAlike_AreNotHeldBack()
    {
        const string spending = "PaymentsToAcquirePropertyPlantAndEquipment";
        const string later = "0000277595-15-000009";
        FiledFigure[] figures =
        [
            Year("0000277595-13-000012", "2013-02-28", spending, 2012, 1_184_300_000m, 2012),
            Year("0000277595-14-000012", "2014-03-03", spending, 2013, 1_195_402_000m, 2013),
            Year(later, "2015-03-02", spending, 2012, 1_107_911_000m, 2014),
            Year(later, "2015-03-02", spending, 2013, 1_109_365_000m, 2014),
            Year(later, "2015-03-02", "NetIncomeLoss", 2014, 568_032_000m, 2014),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // Limestone Bancorp's 10-K for 2016 follows a one-for-five reverse split: it states 2014's weighted
    // shares as 2,448,178 for 12,240,889 and the loss a share as five times the first one, a move no
    // size limit catches. Its restated net loss is no per-share figure and takes its own year.
    [Fact]
    public void Find_LaterReportRestatesTheShareCount_HoldsEveryPerShareFigureOfThatYearAlone()
    {
        const string own = "0001193125-15-111775";
        const string later = "0001437749-17-003431";
        const string shares = "WeightedAverageNumberOfSharesOutstandingBasic";
        FiledFigure[] figures =
        [
            Year(own, "2015-03-30", shares, 2014, 12_240_889m, 2014, "shares"),
            Year(own, "2015-03-30", "EarningsPerShareBasic", 2014, 1.59m, 2014, "USD/shares"),
            Year(own, "2015-03-30", "EarningsPerShareDiluted", 2014, 1.59m, 2014, "USD/shares"),
            Year(own, "2015-03-30", "NetIncomeLoss", 2014, -11_155_000m, 2014),
            Year(later, "2017-02-28", shares, 2014, 2_448_178m, 2016, "shares"),
            Year(later, "2017-02-28", "EarningsPerShareBasic", 2014, 7.94m, 2016, "USD/shares"),
            Year(later, "2017-02-28", "EarningsPerShareDiluted", 2014, 7.94m, 2016, "USD/shares"),
            Year(later, "2017-02-28", "NetIncomeLoss", 2014, -11_455_000m, 2016),
            Year(later, "2017-02-28", "NetIncomeLoss", 2016, -2_753_000m, 2016),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [4] = (2016, SecFiscalPeriod.FullYear),
                    [5] = (2016, SecFiscalPeriod.FullYear),
                    [6] = (2016, SecFiscalPeriod.FullYear),
                }
            );
    }

    // Accelerate Diagnostics' 10-K for 2023 follows a one-for-ten reverse split. The stored filings
    // already place its 2022 figures in 2022, where readers show them today, so nothing moves.
    [Fact]
    public void Find_ComparativeTheStoredFilingsAlreadyPlace_IsNotHeldBack()
    {
        const string own = "0001628280-23-010221";
        const string later = "0001628280-24-013670";
        const string shares = "WeightedAverageNumberOfDilutedSharesOutstanding";
        FiledFigure[] figures =
        [
            Year(own, "2023-03-31", shares, 2022, 82_161_000m, 2022, "shares"),
            Year(own, "2023-03-31", "EarningsPerShareDiluted", 2022, -0.76m, 2022, "USD/shares"),
            Year(later, "2024-03-29", shares, 2022, 8_216_000m, 2023, "shares"),
            Year(later, "2024-03-29", "EarningsPerShareDiluted", 2022, -7.61m, 2023, "USD/shares"),
            Year(later, "2024-03-29", "EarningsPerShareDiluted", 2023, -4.94m, 2023, "USD/shares"),
        ];
        var stored = new HistoricalFiscalCalendar(
            [(Day("2022-01-01"), Day("2022-12-31")), (Day("2023-01-01"), Day("2023-12-31"))],
            [],
            12,
            31
        );

        HeldComparatives.Find(figures, stored).Should().BeEmpty();
        HeldComparatives.Find(figures, YearEnd(12, 31)).Keys.Should().Equal(2, 3);
    }

    // Nova Vision's first 10-K for 2022 is on file without the figure; its amendment states 0.85 a
    // share, which readers show, and the next 10-K a loss of 0.85.
    [Fact]
    public void Find_OnlyTheAmendmentStatesTheFigure_IsJudgedAgainstTheAmendment()
    {
        const string later = "0001493152-24-008629";
        const string eps = "EarningsPerShareDiluted";
        FiledFigure[] figures =
        [
            Year("0001493152-23-010110", "2023-03-31", "NetIncomeLoss", 2022, -75_807m, 2022),
            Year("0001493152-23-026953", "2023-08-07", eps, 2022, 0.85m, 2022, "USD/shares"),
            Year(later, "2024-03-04", eps, 2022, -0.85m, 2023, "USD/shares"),
            Year(later, "2024-03-04", "NetIncomeLoss", 2023, 146_881m, 2023),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(2, 2023));
    }

    // PDC Energy recast 2012 in an 8-K, whose figure SEC labels with the year. Readers keep the annual
    // report's loss, so a later 10-K that turns it into a profit is judged against that.
    [Fact]
    public void Find_AnEightKRecastTheYearFirst_IsJudgedAgainstTheAnnualReport()
    {
        const string later = "0000077877-14-000013";
        const string income = "OperatingIncomeLoss";
        FiledFigure[] figures =
        [
            Year("0000077877-13-000017", "2013-02-27", income, 2012, -162_059_000m, 2012),
            Year("0000077877-13-000095", "2013-06-28", income, 2012, 37_166_000m, 2012) with
            {
                IsAnnualReport = false,
            },
            Year(later, "2014-02-21", income, 2012, 37_166_000m, 2013),
            Year(later, "2014-02-21", income, 2013, 10_159_000m, 2013),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(2, 2013));
    }

    // Rover Group's first 10-K is that of the blank-check company it merged with, formed in 2020, so it
    // covers no full year. The next one states the operating company's deficit for the same day.
    [Theory]
    [InlineData(SecFiscalPeriod.FullYear)]
    [InlineData(SecFiscalPeriod.Q4)]
    public void Find_FirstReportCoversLessThanAYear_ItsBalancesAreTheYearsOwn(
        SecFiscalPeriod shortPeriod
    )
    {
        const string equity = "StockholdersEquity";
        const string own = "0001213900-21-010315";
        const string later = "0001826018-22-000034";
        FiledFigure[] figures =
        [
            Figure(
                own,
                "2021-02-18",
                "NetIncomeLoss",
                "2020-09-18",
                "2020-12-31",
                2020,
                shortPeriod
            ) with
            {
                IsAnnualReport = true,
            },
            Balance(own, "2021-02-18", equity, 2020, 5_000_002m, 2020),
            Year(later, "2022-03-21", "NetIncomeLoss", 2021, -64_049_000m, 2021),
            Balance(later, "2022-03-21", equity, 2020, -202_112_000m, 2021),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(3, 2021));
    }

    // Aralez's first 10-K, for the shell that became the merged company, states an equity of zero for 2015
    // and no flow at all. The later loss is made up.
    [Fact]
    public void Find_FirstReportStatesBalancesAlone_ItsBalancesAreTheYearsOwn()
    {
        const string equity = "StockholdersEquity";
        const string later = "0001558370-17-001659";
        FiledFigure[] figures =
        [
            Balance("0001140361-16-057746", "2016-03-15", equity, 2015, 0m, 2015),
            Balance(later, "2017-03-13", equity, 2015, 14_783_000m, 2016),
            Year(later, "2017-03-13", "NetIncomeLoss", 2016, -103_000_000m, 2016),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(1, 2016));
    }

    // Without a share count on both sides nothing says the basis moved, so the figure is a restatement.
    [Fact]
    public void Find_PerShareFigureWithoutAShareCount_IsNotHeldBack()
    {
        const string later = "0001437749-17-003431";
        FiledFigure[] figures =
        [
            Year(
                "0001193125-15-111775",
                "2015-03-30",
                "EarningsPerShareDiluted",
                2014,
                1.59m,
                2014,
                "USD/shares"
            ),
            Year(later, "2017-02-28", "EarningsPerShareDiluted", 2014, 7.94m, 2016, "USD/shares"),
            Year(later, "2017-02-28", "NetIncomeLoss", 2016, -2_753_000m, 2016),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // Youngevity's 10-K for 2017 states the 2016 loss to common holders in thousands of the thousands: the
    // same filing's net loss is $398,000 and the year's own report does not state the line.
    [Theory]
    [InlineData(-410_000_000, false, true)]
    [InlineData(-39_800_000, false, true)]
    [InlineData(-39_799_999, false, false)]
    [InlineData(-410_000_000, true, false)]
    public void Find_CommonIncomeAHundredTimesTheFilingsNetIncome_StaysWithItsFiling(
        int stated,
        bool ownReportStatesTheTag,
        bool held
    )
    {
        const string own = "0001654954-17-002776";
        const string later = "0001654954-18-003416";
        FiledFigure[] figures =
        [
            Year(
                own,
                "2017-03-30",
                ownReportStatesTheTag ? CommonIncome : "Revenues",
                2016,
                stated,
                2016
            ),
            Year(own, "2017-03-30", "NetIncomeLoss", 2016, -398_000m, 2016),
            Year(later, "2018-03-30", "NetIncomeLoss", 2016, -398_000m, 2017),
            Year(later, "2018-03-30", CommonIncome, 2016, stated, 2017),
            Year(later, "2018-03-30", "NetIncomeLoss", 2017, -12_677_000m, 2017),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(held ? Held(3, 2017) : []);
    }

    // Tingo's 10-K for 2018 states 2017's share count as its earnings per share. A thousand dollars a share or
    // more is right where the filing's income over its shares says so.
    [Theory]
    [InlineData(7_128_655, 7_128_655, false, true)]
    [InlineData(7_128_655, 7_128_655, true, false)]
    [InlineData(999, 7_128_655, false, false)]
    [InlineData(-8_157, 1_000, false, false)]
    public void Find_PerShareFigureAHundredTimesTheFilingsIncomeAShare_StaysWithItsFiling(
        int stated,
        int shares,
        bool ownReportStatesTheTag,
        bool held
    )
    {
        const string own = "0001213900-18-004398";
        const string later = "0001213900-19-005352";
        const string perShare = "EarningsPerShareBasicAndDiluted";
        FiledFigure[] figures =
        [
            Year(own, "2018-04-13", "NetIncomeLoss", 2017, -8_157_000m, 2017),
            Year(
                own,
                "2018-04-13",
                ownReportStatesTheTag
                    ? perShare
                    : "IncomeLossFromContinuingOperationsPerBasicShare",
                2017,
                stated,
                2017,
                "USD/shares"
            ),
            Year(later, "2019-04-01", "NetIncomeLoss", 2017, -8_157_000m, 2018),
            Year(later, "2019-04-01", BasicShares, 2017, shares, 2018, "shares"),
            Year(later, "2019-04-01", perShare, 2017, stated, 2018, "USD/shares"),
            Year(later, "2019-04-01", "NetIncomeLoss", 2018, -5_000_000m, 2018),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(held ? Held(4, 2018) : []);
    }

    // Novelis's 10-K for the year to March 2024 states $867,273 a share as the income of 2022, $954 million over
    // 1,100 shares; Enservco's for 2012 states -0.09. With one share in issue the two figures are the same.
    [Theory]
    [InlineData(867_273, 954_000_000, 1_100, true)]
    [InlineData(-0.09, -1_967_256, 21_778_866, true)]
    [InlineData(953_000_000, 954_000_000, 1_100, false)]
    [InlineData(954_000_000, 954_000_000, 1, false)]
    public void Find_CommonIncomeThatIsTheIncomeAShare_StaysWithItsFiling(
        double stated,
        int netIncome,
        int shares,
        bool held
    )
    {
        const string later = "0001304280-24-000024";
        FiledFigure[] figures =
        [
            Year("0001304280-23-000027", "2023-05-10", "NetIncomeLoss", 2022, netIncome, 2022),
            Year(later, "2024-05-06", "NetIncomeLoss", 2022, netIncome, 2023),
            Year(later, "2024-05-06", BasicShares, 2022, shares, 2023, "shares"),
            Year(later, "2024-05-06", CommonIncome, 2022, (decimal)stated, 2023),
            Year(later, "2024-05-06", "NetIncomeLoss", 2023, 600_000_000m, 2023),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(held ? Held(3, 2023) : []);
    }

    // Optibase's report for 2011 states 2010's net income as 4,454 dollars and the next one as 4,454,000. One of
    // the two is at the wrong scale, and without 2010's own report nothing says which. Ten or a hundred times is
    // a reverse split, which a later report states rightly.
    [Theory]
    [InlineData(4_454, 4_454_000, true)]
    [InlineData(4_454_000, 4_454, true)]
    [InlineData(4_454, 4_454_000_000, true)]
    [InlineData(4_454, 4_470_000, true)]
    [InlineData(4_454, 4_490_000, false)]
    [InlineData(4_454, 44_540, false)]
    [InlineData(4_454, 445_400, false)]
    [InlineData(4_454, 0, false)]
    public void Find_TwoFilingsAThousandTimesApart_BothStayWithTheirFilings(
        double first,
        double second,
        bool held
    )
    {
        const string earlier = "0001178913-12-001207";
        const string later = "0001178913-13-001086";
        FiledFigure[] figures =
        [
            Year(earlier, "2012-04-27", "ProfitLoss", 2010, (decimal)first, 2011),
            Year(later, "2013-04-29", "ProfitLoss", 2010, (decimal)second, 2012),
            Year(earlier, "2012-04-27", "ProfitLoss", 2011, -3_000_000m, 2011),
            Year(later, "2013-04-29", "ProfitLoss", 2012, -2_000_000m, 2012),
        ];

        var found = HeldComparatives.Find(figures, YearEnd(12, 31));

        (found.ContainsKey(0), found.ContainsKey(1)).Should().Be((held, held));
        if (held)
            (found[0].Year, found[1].Year).Should().Be((2011, 2012));
    }

    // Where the year's own report states the tag, it says which scale is right, and only the other figure is held.
    [Fact]
    public void Find_OwnReportSettlesTheScale_ItsFigureIsNotHeldBack()
    {
        const string later = "0001178913-13-001086";
        FiledFigure[] figures =
        [
            Year("0001178913-11-001100", "2011-04-28", "ProfitLoss", 2010, 4_454_000m, 2010),
            Year("0001178913-12-001207", "2012-04-27", "ProfitLoss", 2010, 4_454m, 2011),
            Year("0001178913-12-001207", "2012-04-27", "ProfitLoss", 2011, -3_000_000m, 2011),
            Year(later, "2013-04-29", "ProfitLoss", 2010, 4_454_000m, 2012),
            Year(later, "2013-04-29", "ProfitLoss", 2012, -2_000_000m, 2012),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(Held(1, 2011));
    }

    // Pernix's 10-K for 2013 states a liability at the end of 2012 a thousand times smaller than its 10-Qs.
    [Fact]
    public void Find_BalanceAThousandTimesApart_BothStayWithTheirFilings()
    {
        const string liability = "BusinessCombinationContingentConsiderationLiability";
        const string quarterly = "0001354488-13-004318";
        const string annual = "0001354488-14-001218";
        FiledFigure[] figures =
        [
            Balance(quarterly, "2013-08-09", liability, 2012, 10_962_000m, 2013) with
            {
                FilingPeriod = SecFiscalPeriod.Q2,
                IsAnnualReport = false,
            },
            Balance(annual, "2014-03-17", liability, 2012, 10_962m, 2013),
            Year(annual, "2014-03-17", "NetIncomeLoss", 2013, -25_000_000m, 2013),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .BeEquivalentTo(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [0] = (2013, SecFiscalPeriod.Q2),
                    [1] = (2013, SecFiscalPeriod.FullYear),
                }
            );
    }

    private const string CommonIncome = "NetIncomeLossAvailableToCommonStockholdersBasic";
    private const string BasicShares = "WeightedAverageNumberOfSharesOutstandingBasic";

    private static FiledFigure Year(
        string accession,
        string filed,
        string tag,
        int year,
        decimal value,
        int filingYear,
        string unit = "USD"
    ) =>
        Figure(
            accession,
            filed,
            tag,
            $"{year}-01-01",
            $"{year}-12-31",
            filingYear,
            value: value,
            unit: unit
        );

    private static FiledFigure Balance(
        string accession,
        string filed,
        string tag,
        int year,
        decimal value,
        int filingYear
    ) => Figure(accession, filed, tag, $"{year}-12-31", $"{year}-12-31", filingYear, value: value);

    private static Dictionary<int, (int, SecFiscalPeriod)> Held(int index, int year) =>
        new() { [index] = (year, SecFiscalPeriod.FullYear) };
}
