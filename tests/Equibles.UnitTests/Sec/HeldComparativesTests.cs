using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

// Figures and SEC's fiscal labels as filed.
public class HeldComparativesTests
{
    private const SecFiscalPeriod Q1 = SecFiscalPeriod.Q1;
    private const SecFiscalPeriod Q2 = SecFiscalPeriod.Q2;
    private const SecFiscalPeriod Q3 = SecFiscalPeriod.Q3;
    private const SecFiscalPeriod Q4 = SecFiscalPeriod.Q4;
    private const string Income = "NetIncomeLoss";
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
            IsPeriodicReport: true,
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
                2013
            ),
            Figure(later, "2017-03-21", "SalesRevenueNet", "2015-01-01", "2015-12-31", 2016),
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
    [InlineData(10, false)]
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
    // size limit catches. Its net loss is no per-share figure and takes its own year.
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
            Year(later, "2017-02-28", "NetIncomeLoss", 2014, -11_155_000m, 2016),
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

    // Maxim's 10-K for 2017 moves its fiscal 2015 income between quarters: the first turns from $100.0
    // million into a loss of $72.1 million and the second the other way. The third and fourth move by
    // 76% and 6% on the same shift, so they stay with that report too. The year, unmoved, takes its own.
    [Fact]
    public void Find_OneQuarterChangesSign_HoldsTheFilingsWholeLineForThatYear()
    {
        var first = new Report("0000743316-14-000043", "2014-10-24", 2015, Q1);
        var second = new Report("0000743316-15-000006", "2015-02-04", 2015, Q2);
        var third = new Report("0000743316-15-000015", "2015-04-24", 2015, Q3);
        var annual = new Report("0000743316-15-000029", "2015-08-18", 2015);
        var later = new Report("0000743316-17-000028", "2017-08-11", 2017);
        FiledFigure[] figures =
        [
            Span(first, Income, "2014-06-29", "2014-09-27", 99_980_000m),
            Span(second, Income, "2014-09-28", "2014-12-27", -72_034_000m),
            Span(third, Income, "2014-12-28", "2015-03-28", 79_433_000m),
            Span(annual, Income, "2015-03-29", "2015-06-27", 98_659_000m),
            Span(annual, Income, "2014-06-29", "2015-06-27", 206_038_000m),
            Span(later, Income, "2014-06-29", "2014-09-27", -72_143_000m),
            Span(later, Income, "2014-09-28", "2014-12-27", 67_469_000m),
            Span(later, Income, "2014-12-28", "2015-03-28", 139_810_000m),
            Span(later, Income, "2015-03-29", "2015-06-27", 92_339_000m),
            Span(later, Income, "2014-06-29", "2015-06-27", 206_038_000m),
            Span(later, Income, "2016-06-26", "2017-06-24", 571_613_000m),
        ];

        HeldComparatives
            .Find(figures, YearEnd(6, 27))
            .Should()
            .Equal(
                Enumerable
                    .Range(5, 4)
                    .ToDictionary(index => index, _ => (2017, SecFiscalPeriod.FullYear))
            );
    }

    // PDC Energy's 10-K for 2013 turns the operating loss of the last quarter of 2012 into a profit. The
    // second quarter moves with it by 37%, as it does in the 10-Q before, which states no other quarter.
    [Fact]
    public void Find_TrippedQuarter_LeavesOtherYearsAndFilingsAlone()
    {
        const string income = "OperatingIncomeLoss";
        var first = new Report("0000077877-12-000086", "2012-08-02", 2012, Q2);
        var annual = new Report("0000077877-13-000017", "2013-02-27", 2012);
        var following = new Report("0000077877-13-000104", "2013-08-01", 2013, Q2);
        var later = new Report("0000077877-14-000013", "2014-02-21", 2013);
        FiledFigure[] figures =
        [
            Span(first, income, "2012-04-01", "2012-06-30", 28_884_000m),
            Span(annual, income, "2012-10-01", "2012-12-31", -164_107_000m),
            Span(following, income, "2012-04-01", "2012-06-30", 39_444_000m),
            Span(following, income, "2013-04-01", "2013-06-30", 39_379_000m),
            Span(later, income, "2012-04-01", "2012-06-30", 39_444_000m),
            Span(later, income, "2012-10-01", "2012-12-31", 8_318_000m),
            Span(later, income, "2013-04-01", "2013-06-30", 39_379_000m),
            Span(later, income, "2013-01-01", "2013-12-31", 10_159_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Keys.Should().BeEquivalentTo([4, 5]);
    }

    // Spirit AeroSystems' 10-Q for the third quarter of 2011 loses the millions. The next year's states
    // the span in dollars: a true correction, held all the same, as the rule cannot tell which is wrong.
    [Fact]
    public void Find_YearToDateRestatedTenfold_StaysWithItsReport()
    {
        var first = new Report("0000950123-11-095323", "2011-11-04", 2011, Q3);
        var later = new Report("0001104659-12-074220", "2012-11-05", 2012, Q3);
        FiledFigure[] figures =
        [
            Span(first, Income, "2011-01-01", "2011-09-29", 132m),
            Span(later, Income, "2011-01-01", "2011-09-29", 132_000_000m),
            Span(later, Income, "2012-06-29", "2012-09-27", -134_400_000m),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(new Dictionary<int, (int, SecFiscalPeriod)> { [1] = (2012, Q3) });
    }

    // Electro Scientific's 10-Q of September 2014 tags the sales of a year earlier, for the quarter and
    // the half year, to the year before that as well.
    [Theory]
    [InlineData("2012-07-01", "2013-06-30", 80_152_000, 59_647_000)]
    [InlineData("2012-04-01", "2013-03-31", 139_121_000, 105_819_000)]
    public void Find_InterimFigureTaggedToTwoYears_StaysWithItsReport(
        string start,
        string nextStart,
        int stated,
        int repeated
    )
    {
        const string sales = "SalesRevenueNet";
        var first = new Report("0001193125-12-456782", "2012-11-07", 2012, Q2);
        var later = new Report("0000726514-14-000102", "2014-11-03", 2015, Q2);
        FiledFigure[] figures =
        [
            Span(first, sales, start, "2012-09-29", stated),
            Span(later, sales, start, "2012-09-29", repeated),
            Span(later, sales, nextStart, "2013-09-28", repeated),
            Span(later, sales, "2014-06-29", "2014-09-27", 42_856_000m),
        ];

        HeldComparatives
            .Find(figures, YearEnd(3, 31))
            .Should()
            .Equal(new Dictionary<int, (int, SecFiscalPeriod)> { [1] = (2015, Q2) });
    }

    // Taronis' 10-Q of September 2017 follows a one-for-ten reverse split and restates the share count of
    // each span it states. Its net loss is no per-share figure.
    [Theory]
    [InlineData("2016-07-01", 50_361_516, 5_036_152, -0.08, -0.81, -4_067_678)]
    [InlineData("2016-01-01", 47_235_587, 4_723_559, -0.23, -2.29, -10_839_326)]
    public void Find_SpansOwnShareCountRestated_HoldsItsPerShareFigures(
        string start,
        int count,
        int restatedCount,
        double loss,
        double restatedLoss,
        int income
    )
    {
        const string shares = "WeightedAverageNumberOfShareOutstandingBasicAndDiluted";
        const string eps = "EarningsPerShareBasicAndDiluted";
        var first = new Report("0001144204-16-133686", "2016-11-14", 2016, Q3);
        var later = new Report("0001493152-17-013425", "2017-11-16", 2017, Q3);
        FiledFigure[] figures =
        [
            Span(first, shares, start, "2016-09-30", count, "shares"),
            Span(first, eps, start, "2016-09-30", (decimal)loss, "USD/shares"),
            Span(first, Income, start, "2016-09-30", income),
            Span(later, shares, start, "2016-09-30", restatedCount, "shares"),
            Span(later, eps, start, "2016-09-30", (decimal)restatedLoss, "USD/shares"),
            Span(later, Income, start, "2016-09-30", income),
            Span(later, Income, "2017-07-01", "2017-09-30", -3_125_055m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Keys.Should().BeEquivalentTo([3, 4]);
    }

    // PetroQuest's 10-K for 2016 follows a one-for-four reverse split. Its quarterly table states no
    // share count, so the year's decides. The other two cases are made up: where the filing states the
    // quarter's own count, only that one counts.
    [Theory]
    [InlineData(null, true)]
    [InlineData(64_774_000, false)]
    [InlineData(16_194_000, true)]
    public void Find_YearsShareCountRestated_DecidesOnlyWithoutTheQuartersOwn(
        int? quarterly,
        bool held
    )
    {
        const string shares = "WeightedAverageNumberOfDilutedSharesOutstanding";
        const string eps = "EarningsPerShareDiluted";
        var first = new Report("0000872248-15-000047", "2015-05-06", 2015, Q1);
        var annual = new Report("0000872248-16-000132", "2016-03-04", 2015);
        var later = new Report("0000872248-17-000019", "2017-03-09", 2016);
        List<FiledFigure> figures =
        [
            Span(first, shares, "2015-01-01", "2015-03-31", 64_774_000m, "shares"),
            Span(first, eps, "2015-01-01", "2015-03-31", -1.89m, "USD/shares"),
            Span(annual, shares, "2015-01-01", "2015-12-31", 65_022_000m, "shares"),
            Span(later, eps, "2015-01-01", "2015-03-31", -7.55m, "USD/shares"),
            Span(later, shares, "2015-01-01", "2015-12-31", 16_256_000m, "shares"),
            Span(later, shares, "2016-01-01", "2016-12-31", 18_354_000m, "shares"),
        ];
        if (quarterly is { } count)
            figures.Add(Span(later, shares, "2015-01-01", "2015-03-31", count, "shares"));

        HeldComparatives.Find(figures, YearEnd(12, 31)).ContainsKey(3).Should().Be(held);
    }

    // SunLink's 10-Q of December 2012 adds Revenues, which ranks first, beside the SalesRevenueNet its
    // first report states the line with, and restates the latter by 22%. The line stays there as a whole.
    [Theory]
    [InlineData("2011-10-01", 37_038_000, 31_401_000, 29_025_000)]
    [InlineData("2011-07-01", 72_555_000, 60_957_000, 55_202_000)]
    public void Find_InterimFigureUnderAnotherTag_HoldsTheLine(
        string start,
        int stated,
        int added,
        int restated
    )
    {
        var first = new Report("0001193125-12-241628", "2012-05-21", 2012, Q2);
        var later = new Report("0001193125-13-060336", "2013-02-14", 2013, Q2);
        FiledFigure[] figures =
        [
            Span(first, "SalesRevenueNet", start, "2011-12-31", stated),
            Span(later, "Revenues", start, "2011-12-31", added),
            Span(later, "SalesRevenueNet", start, "2011-12-31", restated),
            Span(later, "Revenues", "2012-10-01", "2012-12-31", 30_385_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(6, 30)).Keys.Should().BeEquivalentTo([1, 2]);
    }

    // Severn Bancorp's first tagged report is for June 2011, so no report of the first quarter is on file.
    // What the June report says of that quarter is a comparative like the next year's.
    [Fact]
    public void Find_QuarterWithoutAReportOfItsOwn_IsNotHeldBack()
    {
        const string income = "NetIncomeLossAvailableToCommonStockholdersBasic";
        var june = new Report("0000868271-11-000028", "2011-08-12", 2011, Q2);
        var later = new Report("0000868271-12-000018", "2012-05-09", 2012, Q1);
        FiledFigure[] figures =
        [
            Span(june, income, "2011-01-01", "2011-03-31", -1_276_000m),
            Span(june, income, "2011-01-01", "2011-06-30", -1_259_000m),
            Span(later, income, "2011-01-01", "2011-03-31", 17_000m),
            Span(later, income, "2012-01-01", "2012-03-31", 42_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // Virgin Orbit's first 10-Q is that of the blank-check company it merged with, formed on 11 January
    // 2021. The next year's states the operating company's quarter.
    [Fact]
    public void Find_FirstReportStartsDaysIntoTheQuarter_IsTheQuartersOwn()
    {
        var first = new Report("0001213900-21-029181", "2021-05-26", 2021, Q1);
        var later = new Report("0001843388-22-000008", "2022-05-12", 2022, Q1);
        FiledFigure[] figures =
        [
            Span(first, Income, "2021-01-11", "2021-03-31", -664_970m),
            Span(later, Income, "2021-01-01", "2021-03-31", -32_325_000m),
            Span(later, Income, "2022-01-01", "2022-03-31", -62_570_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Keys.Should().Equal(1);
    }

    // SEC labels Catalent's 10-K for 2016 Q4. Under the full year its earnings a share for the fourth
    // quarter of 2015, stated with the wrong sign, would be read as that quarter's.
    [Fact]
    public void Find_AnnualReportLabelledAsAQuarter_KeepsItsQuartersThere()
    {
        const string eps = "EarningsPerShareDiluted";
        var annual = new Report("0001596783-15-000026", "2015-09-02", 2015);
        var later = new Report("0001596783-16-000114", "2016-08-29", 2016, Q4, IsAnnual: true);
        FiledFigure[] figures =
        [
            Span(annual, eps, "2015-04-01", "2015-06-30", 1.22m, "USD/shares"),
            Span(later, eps, "2015-04-01", "2015-06-30", -1.22m, "USD/shares"),
            Span(later, eps, "2015-07-01", "2016-06-30", 0.89m, "USD/shares"),
        ];

        HeldComparatives
            .Find(figures, YearEnd(6, 30))
            .Should()
            .Equal(new Dictionary<int, (int, SecFiscalPeriod)> { [1] = (2016, Q4) });
    }

    private sealed record Report(
        string Accession,
        string Filed,
        int Year,
        SecFiscalPeriod Period = SecFiscalPeriod.FullYear,
        bool IsAnnual = false
    );

    private static FiledFigure Span(
        Report report,
        string tag,
        string start,
        string end,
        decimal value,
        string unit = "USD"
    )
    {
        var figure = Figure(
            report.Accession,
            report.Filed,
            tag,
            start,
            end,
            report.Year,
            report.Period,
            value,
            unit
        );
        return figure with { IsAnnualReport = figure.IsAnnualReport || report.IsAnnual };
    }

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
