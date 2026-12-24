using System.Globalization;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

/// <summary>
/// A named issuer's figures are as filed. A filing after a split restates earlier periods by its ratio, so the
/// same period on both sides of the event tells whether the event changed the per-share unit.
/// </summary>
public class SplitPerShareEvidenceTests
{
    private static readonly Guid Diluted = Guid.NewGuid();

    private static DateOnly Day(string date) => DateOnly.Parse(date, CultureInfo.InvariantCulture);

    private static StockSplit Split(string effective, decimal numerator, decimal denominator) =>
        new()
        {
            Id = Guid.NewGuid(),
            EffectiveDate = Day(effective),
            Numerator = numerator,
            Denominator = denominator,
            EquityListingId = Guid.NewGuid(),
            Source = StockSplitSource.ChartFeed,
        };

    // An issuer files one report a day here, so the filing date names the filing.
    private static PerShareComparative Eps(
        string periodStart,
        string periodEnd,
        string filed,
        decimal value,
        string unit = "USD/shares",
        string shareClass = ""
    ) =>
        new(
            Diluted,
            unit,
            shareClass,
            Day(periodStart),
            Day(periodEnd),
            Day(filed),
            $"filing-{filed}",
            value
        );

    private static SplitPerShareVerdict Judge(
        StockSplit split,
        IReadOnlyCollection<PerShareComparative> figures,
        params StockSplit[] others
    ) => Judge(split, figures, [], others);

    private static SplitPerShareVerdict Judge(
        StockSplit split,
        IReadOnlyCollection<PerShareComparative> figures,
        IReadOnlyCollection<ShareCountObservation> counts,
        params StockSplit[] others
    ) =>
        SplitPerShareEvidence
            .Evaluate([split, .. others], figures, counts)
            .Single(verdict => verdict.Split == split);

    private static ShareCountObservation Count(string asOf, string filed, decimal shares) =>
        new(Day(asOf), Day(filed), shares);

    [Fact]
    public void Evaluate_AstraZenecasReceiptRatioChange_LeftEarningsPerOrdinaryShareAlone()
    {
        // The US line moved from half-share receipts to ordinary shares; EPS was always per ordinary share.
        var split = Split("2026-02-02", 1m, 2m);
        PerShareComparative[] figures =
        [
            Eps("2023-01-01", "2023-12-31", "2025-02-18", 3.81m),
            Eps("2023-01-01", "2023-12-31", "2026-02-24", 3.81m),
            Eps("2024-01-01", "2024-12-31", "2025-02-18", 4.5m),
            Eps("2024-01-01", "2024-12-31", "2026-02-24", 4.5m),
            Eps("2025-01-01", "2025-12-31", "2026-02-24", 6.54m),
            Eps("2025-01-01", "2025-06-30", "2025-07-29", 3.44m),
            Eps("2025-04-01", "2025-06-30", "2025-07-29", 1.57m),
            Eps("2025-01-01", "2025-06-30", "2026-07-27", 3.44m),
            Eps("2025-04-01", "2025-06-30", "2026-07-27", 1.57m),
            Eps("2026-01-01", "2026-06-30", "2026-07-27", 3.58m),
        ];

        var verdict = Judge(split, figures);

        verdict.Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
        verdict.AsOf.Should().Be(new DateOnly(2026, 7, 27));
    }

    [Fact]
    public void Evaluate_SturmRugersSplitThatNeverHappened_IsUnmoved()
    {
        var split = Split("2025-10-24", 374m, 1000m);
        PerShareComparative[] figures =
        [
            Eps("2023-01-01", "2023-12-31", "2025-02-19", 2.71m),
            Eps("2023-01-01", "2023-12-31", "2026-03-02", 2.71m),
            Eps("2024-01-01", "2024-12-31", "2025-02-19", 1.77m),
            Eps("2024-01-01", "2024-12-31", "2026-03-02", 1.77m),
            Eps("2025-04-01", "2025-06-28", "2025-07-30", -1.05m),
            Eps("2025-04-01", "2025-06-28", "2026-03-02", -1.05m),
            Eps("2025-01-01", "2025-12-31", "2026-03-02", -0.27m),
        ];

        Judge(split, figures).Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
    }

    [Fact]
    public void Evaluate_VisionMarinesChangeOfReportingCurrency_IsNoRestatement()
    {
        var split = Split("2025-03-31", 1m, 10m);
        PerShareComparative[] figures =
        [
            Eps("2023-09-01", "2024-08-31", "2024-12-02", -153.62m, "CAD/shares"),
            Eps("2023-09-01", "2023-11-30", "2025-01-13", 11.97m, "CAD/shares"),
            Eps("2024-09-01", "2024-11-30", "2025-01-13", -1.97m, "CAD/shares"),
            // The next annual report is in US dollars, another unit, so the 1:10 stays undecided.
            Eps("2023-09-01", "2024-08-31", "2025-11-28", -1135.64m),
            Eps("2024-09-01", "2025-08-31", "2025-11-28", -24.53m),
        ];

        Judge(split, figures).Evidence.Should().BeNull();
    }

    [Fact]
    public void Evaluate_GeneralElectricsReverseSplit_Moved()
    {
        var split = Split("2021-08-02", 1m, 8m);
        PerShareComparative[] figures =
        [
            Eps("2019-01-01", "2019-12-31", "2021-02-12", -0.62m),
            Eps("2019-01-01", "2019-12-31", "2022-02-11", -4.99m),
            Eps("2020-01-01", "2020-12-31", "2021-02-12", 0.58m),
            Eps("2020-01-01", "2020-12-31", "2022-02-11", 4.63m),
            Eps("2021-04-01", "2021-06-30", "2021-07-27", -0.14m),
            Eps("2021-04-01", "2021-06-30", "2022-02-11", -1.08m),
        ];

        var verdict = Judge(split, figures);

        verdict.Evidence.Should().Be(StockSplitPerShareEvidence.Moved);
        verdict.AsOf.Should().Be(new DateOnly(2022, 2, 11));
    }

    [Fact]
    public void Evaluate_PennsSpinOffFactor_IsUnmoved()
    {
        var split = Split("2013-11-04", 4423m, 1000m);
        PerShareComparative[] figures =
        [
            Eps("2011-01-01", "2011-12-31", "2013-02-22", 2.26m),
            Eps("2011-01-01", "2011-12-31", "2014-02-27", 2.26m),
            Eps("2012-01-01", "2012-12-31", "2013-02-22", 2.04m),
            Eps("2012-01-01", "2012-12-31", "2014-02-27", 2.04m),
            Eps("2013-04-01", "2013-06-30", "2013-08-02", -0.16m),
            Eps("2013-04-01", "2013-06-30", "2014-02-27", -0.16m),
            Eps("2013-01-01", "2013-12-31", "2014-02-27", -10.17m),
        ];

        Judge(split, figures).Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
    }

    [Fact]
    public void Evaluate_OldStatementsFiledAgainDaysAfterTheSplit_DoNotSayItNeverMoved()
    {
        // Tower's prospectus of 10 August 2012 repeats 2009 to 2011 as printed before its 1:15; the
        // next year's statements restate them.
        var split = Split("2012-08-06", 1m, 15m);
        PerShareComparative[] repeated =
        [
            Eps("2009-01-01", "2009-12-31", "2012-04-30", -0.71m),
            Eps("2009-01-01", "2009-12-31", "2012-08-10", -0.71m),
            Eps("2010-01-01", "2010-12-31", "2012-04-30", -0.18m),
            Eps("2010-01-01", "2010-12-31", "2012-08-10", -0.18m),
            Eps("2011-01-01", "2011-12-31", "2012-04-30", -0.06m),
            Eps("2011-01-01", "2011-12-31", "2012-08-10", -0.06m),
        ];

        Judge(split, repeated).Evidence.Should().BeNull();
        Judge(
            split,
            [
                .. repeated,
                Eps("2010-01-01", "2010-12-31", "2013-02-22", -2.7m),
                Eps("2011-01-01", "2011-12-31", "2013-02-22", -0.92m),
                Eps("2012-01-01", "2012-12-31", "2013-02-22", -3.25m),
            ]
        )
            .Evidence.Should()
            .Be(StockSplitPerShareEvidence.Moved);
    }

    [Fact]
    public void Evaluate_FiguresOfTwoShareClasses_AreNeverComparedWithEachOther()
    {
        // Lufax reports per ordinary share; its receipt's ratio change moved only the figure per receipt.
        const string ordinary =
            "ifrs-full:ClassesOfShareCapitalAxis|ifrs-full:OrdinarySharesMember";
        const string cny = "CNY/shares";
        var split = Split("2023-12-15", 1m, 4m);
        PerShareComparative[] figures =
        [
            Eps("2021-01-01", "2021-12-31", "2023-04-07", 13.38m, cny, ordinary),
            Eps("2021-01-01", "2021-12-31", "2024-04-23", 13.38m, cny, ordinary),
            Eps("2022-01-01", "2022-12-31", "2023-04-07", 7.58m, cny, ordinary),
            Eps("2022-01-01", "2022-12-31", "2024-04-23", 7.58m, cny, ordinary),
            Eps("2023-01-01", "2023-12-31", "2024-04-23", 0.77m, cny, ordinary),
        ];

        Judge(split, figures).Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
        Judge(
            split,
            figures
                .Select(figure =>
                    figure.FiledDate.Year == 2023 ? figure with { ShareClass = "other" } : figure
                )
                .ToList()
        )
            .Evidence.Should()
            .BeNull();
    }

    [Fact]
    public void Evaluate_AFilingAcrossTwoEvents_WitnessesNeither()
    {
        var first = Split("2024-08-22", 1m, 15m);
        var second = Split("2024-10-08", 1m, 9m);
        PerShareComparative[] figures =
        [
            Eps("2021-09-01", "2022-08-31", "2024-04-05", -1.58m, "CAD/shares"),
            Eps("2021-09-01", "2022-08-31", "2024-12-02", -211.61m, "CAD/shares"),
            Eps("2022-09-01", "2023-08-31", "2024-04-05", -2.22m, "CAD/shares"),
            Eps("2022-09-01", "2023-08-31", "2024-12-02", -300.02m, "CAD/shares"),
        ];

        Judge(first, figures, second).Evidence.Should().BeNull();
        Judge(second, figures, first).Evidence.Should().BeNull();
    }

    [Theory]
    [InlineData(2.71, 2.71, 1.77, 13.26, "one period restated, one not")]
    [InlineData(-0.01, -0.01, 0.02, 0.02, "one or two cents prove nothing")]
    [InlineData(2.71, 3.4, 1.77, 2.2, "restated for another reason")]
    [InlineData(0, 0, 0, 0, "zero has no unit")]
    public void Evaluate_ComparativesThatDoNotAgree_DecideNothing(
        double firstBefore,
        double firstAfter,
        double secondBefore,
        double secondAfter,
        string because
    )
    {
        var split = Split("2025-10-24", 1m, 7.5m);
        PerShareComparative[] figures =
        [
            Eps("2023-01-01", "2023-12-31", "2025-02-19", (decimal)firstBefore),
            Eps("2023-01-01", "2023-12-31", "2026-03-02", (decimal)firstAfter),
            Eps("2024-01-01", "2024-12-31", "2025-02-19", (decimal)secondBefore),
            Eps("2024-01-01", "2024-12-31", "2026-03-02", (decimal)secondAfter),
            Eps("2025-01-01", "2025-12-31", "2026-03-02", -0.27m),
        ];

        Judge(split, figures).Evidence.Should().BeNull(because);
    }

    [Fact]
    public void Evaluate_ARatioWithinOnePercentOfOne_DecidesNothing()
    {
        var split = Split("2025-10-24", 1005m, 1000m);
        PerShareComparative[] figures =
        [
            Eps("2023-01-01", "2023-12-31", "2025-02-19", 2.71m),
            Eps("2023-01-01", "2023-12-31", "2026-03-02", 2.71m),
            Eps("2024-01-01", "2024-12-31", "2025-02-19", 1.77m),
            Eps("2024-01-01", "2024-12-31", "2026-03-02", 1.77m),
            Eps("2025-01-01", "2025-12-31", "2026-03-02", -0.27m),
        ];

        Judge(split, figures).Evidence.Should().BeNull();
    }

    [Fact]
    public void Evaluate_AReportRestatedShortlyBeforeTheStoredDate_CountsAsMoved()
    {
        // A source can date a split weeks late; the report filed in between is already on the new
        // basis, so the periods it shares with the next one look unmoved.
        var split = Split("2024-02-16", 1m, 10m);
        PerShareComparative[] figures =
        [
            Eps("2022-01-01", "2022-12-31", "2023-03-30", -0.45m),
            Eps("2022-01-01", "2022-12-31", "2024-01-31", -4.46m),
            Eps("2022-01-01", "2022-12-31", "2025-03-28", -4.46m),
            Eps("2023-01-01", "2023-12-31", "2024-01-31", -7.17m),
            Eps("2023-01-01", "2023-12-31", "2025-03-28", -7.17m),
            Eps("2024-01-01", "2024-12-31", "2025-03-28", -3.2m),
        ];

        Judge(split, figures).Evidence.Should().BeNull();
    }

    [Fact]
    public void Evaluate_GauchosReverseSplitFiledOnUnrestatedComparatives_StaysUndecided()
    {
        // The 1:10 took the count from 7.96 to 0.88 million; the later 10-Q repeats the old figures.
        var split = Split("2024-05-01", 1m, 10m);
        PerShareComparative[] figures =
        [
            Eps("2023-01-01", "2023-09-30", "2023-11-17", -10.72m),
            Eps("2023-01-01", "2023-09-30", "2025-02-12", -10.72m),
            Eps("2023-07-01", "2023-09-30", "2023-11-17", -3.04m),
            Eps("2023-07-01", "2023-09-30", "2025-02-12", -3.04m),
            Eps("2024-07-01", "2024-09-30", "2025-02-12", -3.52m),
        ];

        Judge(split, figures).Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
        Judge(
            split,
            figures,
            [
                Count("2024-04-26", "2024-04-30", 7_963_810m),
                Count("2024-05-20", "2024-05-20", 876_763m),
            ]
        )
            .Evidence.Should()
            .BeNull();
    }

    [Fact]
    public void Evaluate_ACountThatRoseWithAMerger_LeavesASpinOffFactorUnmoved()
    {
        // RTX: the factor of the Carrier and Otis spin-offs, on the day the Raytheon merger issued shares.
        var split = Split("2020-04-03", 15890m, 10000m);
        PerShareComparative[] figures =
        [
            Eps("2018-01-01", "2018-12-31", "2020-02-06", 6.5m),
            Eps("2018-01-01", "2018-12-31", "2021-02-08", 6.5m),
            Eps("2019-01-01", "2019-12-31", "2020-02-06", 6.41m),
            Eps("2019-01-01", "2019-12-31", "2021-02-08", 6.41m),
            Eps("2020-01-01", "2020-12-31", "2021-02-08", -2.59m),
        ];

        Judge(
            split,
            figures,
            [
                Count("2020-01-31", "2020-02-06", 865_308_981m),
                Count("2020-07-21", "2020-07-29", 1_527_655_238m),
            ]
        )
            .Evidence.Should()
            .Be(StockSplitPerShareEvidence.Unmoved);
    }

    [Fact]
    public void Evaluate_ASmartForLifeFigureRestatedByTwoSplitsTogether_DeniesUnmoved()
    {
        // Filed before the 1:3 and after the 1:7, second-quarter 2023 is restated by 21, so the 1:7
        // moved the unit although the same filer repeats its third quarter as it was.
        var split = Split("2024-04-22", 1m, 7m);
        var earlier = Split("2023-10-27", 1m, 3m);
        PerShareComparative[] repeated =
        [
            Eps("2023-01-01", "2023-09-30", "2023-11-20", -42.13m),
            Eps("2023-01-01", "2023-09-30", "2025-06-11", -42.13m),
            Eps("2023-07-01", "2023-09-30", "2023-11-20", -7.51m),
            Eps("2023-07-01", "2023-09-30", "2025-06-11", -7.51m),
            Eps("2024-07-01", "2024-09-30", "2025-06-11", -0.94m),
        ];
        PerShareComparative[] restated =
        [
            Eps("2023-04-01", "2023-06-30", "2023-08-23", -5.84m),
            Eps("2023-04-01", "2023-06-30", "2025-05-23", -122.71m),
        ];

        Judge(split, repeated, earlier).Evidence.Should().Be(StockSplitPerShareEvidence.Unmoved);
        Judge(split, [.. repeated, .. restated], earlier).Evidence.Should().BeNull();
    }
}
