using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

// Figures and SEC's fiscal labels as filed.
public class RetaggedComparativesTests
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
        SecFiscalPeriod filingPeriod = SecFiscalPeriod.FullYear
    ) =>
        new(
            FactTaxonomy.UsGaap,
            tag,
            "USD",
            Day(start),
            Day(end),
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

        RetaggedComparatives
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

        RetaggedComparatives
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

        RetaggedComparatives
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

        RetaggedComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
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

        RetaggedComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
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

        RetaggedComparatives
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

        RetaggedComparatives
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

        RetaggedComparatives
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

        RetaggedComparatives
            .Find(figures, calendar)
            .Should()
            .Equal(
                new Dictionary<int, (int, SecFiscalPeriod)>
                {
                    [1] = (2017, SecFiscalPeriod.FullYear),
                }
            );
    }
}
