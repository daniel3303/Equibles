using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A margin whose revenue and operating income come from filings of different dates is left blank when the
/// older filing states both and its own margin is a point or more away.
/// </summary>
public class RevenueBreakdownOlderFilingMarginTests
{
    private const string Cloud = "test:CloudMember";
    private const string Devices = "test:DevicesMember";
    private static readonly DateOnly Older = new(2024, 2, 20);
    private static readonly DateOnly Newer = new(2026, 2, 12);

    // The table shows 110 over 1,000, so 11%.
    [Theory]
    [InlineData(2200, false)]
    [InlineData(880, false)]
    [InlineData(1100, false)] // 10%: exactly one point away
    [InlineData(1099, true)]
    [InlineData(1000, true)]
    [InlineData(0, true)]
    [InlineData(-1100, true)]
    public void OlderFilingRevenue_DecidesWhetherTheMarginIsShown(int olderRevenue, bool shown)
    {
        AssertCloudMargin(
            [Row(1000m, Newer), Row(olderRevenue, Older)],
            [Row(110m, Older)],
            shown ? 11m : null
        );
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(200, true)]
    public void OlderFilingIncome_DecidesWhenRevenueIsTheOlderSide(int olderIncome, bool shown)
    {
        AssertCloudMargin(
            [Row(1000m, Older)],
            [Row(200m, Newer), Row(olderIncome, Older)],
            shown ? 20m : null
        );
    }

    [Fact]
    public void OlderFilingWithoutTheOtherAmount_KeepsTheMargin()
    {
        AssertCloudMargin(
            [
                Row(500m, Newer),
                Row(1000m, Older) with
                {
                    Member = Devices,
                },
                Row(1000m, Older) with
                {
                    PeriodStart = Start(2023).AddDays(7),
                },
                Row(1000m, Older) with
                {
                    Unit = "CAD",
                },
                Row(1000m, Older.AddDays(1)),
            ],
            [Row(100m, Older)],
            20m
        );
    }

    // The displayed revenue is bare. The older filing's bare amount decides, and its operating-segments
    // amount only where it has no bare one.
    [Theory]
    [InlineData(500, 1000, true)]
    [InlineData(1000, 500, false)]
    [InlineData(null, 1000, false)]
    [InlineData(null, 500, true)]
    [InlineData(0, 1000, true)]
    public void OlderFilingAmountOnTheDisplayedMeasure_ComesFirst(
        int? displayedMeasure,
        int otherMeasure,
        bool shown
    )
    {
        List<DimensionalRevenueRow> revenue =
        [
            Row(500m, Newer),
            Row(otherMeasure, Older, qualified: true),
        ];
        if (displayedMeasure is int amount)
        {
            revenue.Add(Row(amount, Older));
        }
        AssertCloudMargin(revenue, [Row(100m, Older)], shown ? 20m : null);
    }

    [Fact]
    public void UnknownMeasureOnTheDisplayedAmount_KeepsTheMargin()
    {
        AssertCloudMargin(
            [Row(500m, Newer, qualified: null), Row(1000m, Older)],
            [Row(100m, Older)],
            20m
        );
    }

    // Revenue rolled up from facts on both measures of one filing has one document and no known measure.
    [Fact]
    public void UnknownMeasureOnTheOlderAmount_KeepsTheMargin()
    {
        AssertCloudMargin(
            [Row(1000m, Older, qualified: null)],
            [Row(200m, Newer), Row(100m, Older)],
            20m
        );
    }

    [Theory]
    [InlineData(1000, 500, false)]
    [InlineData(500, 1000, true)]
    public void SeveralAmountsInTheOlderFiling_TheTablesOwnPickDecides(
        int preferredConcept,
        int otherConcept,
        bool shown
    )
    {
        AssertCloudMargin(
            [
                Row(500m, Newer),
                Row(preferredConcept, Older),
                Row(otherConcept, Older) with
                {
                    ConceptRank = 1,
                },
            ],
            [Row(100m, Older)],
            shown ? 20m : null
        );
    }

    [Fact]
    public void EqualFiledDates_AreLeftAlone()
    {
        AssertCloudMargin(
            [
                Row(500m, Newer),
                Row(1000m, Newer, documents: [Filing(Older)]) with
                {
                    ConceptRank = 1,
                },
            ],
            [Row(100m, Newer, documents: [Filing(Older)])],
            20m
        );
    }

    [Fact]
    public void SharedDocument_IsLeftAloneWhateverTheDates()
    {
        AssertCloudMargin(
            [Row(500m, Newer, documents: [Filing(Newer), Filing(Older)]), Row(1000m, Older)],
            [Row(100m, Older)],
            20m
        );
    }

    [Fact]
    public void OlderAmountAddedUpFromSeveralFilings_KeepsTheMargin()
    {
        AssertCloudMargin(
            [Row(500m, Newer), Row(1000m, Older)],
            [Row(100m, Older, documents: [Filing(Older), Filing(Older.AddDays(-30))])],
            20m
        );
    }

    [Fact]
    public void NewerAmountAddedUpFromSeveralFilings_KeepsTheMargin()
    {
        AssertCloudMargin(
            [
                Row(500m, Newer, documents: [Filing(Newer), Filing(Newer.AddDays(-30))]),
                Row(1000m, Older),
            ],
            [Row(100m, Older)],
            20m
        );
    }

    // Two filings can share a day, so the day decides only where one side names no document.
    [Fact]
    public void SameDayAmountFromAnotherDocument_KeepsTheMargin()
    {
        AssertCloudMargin(
            [Row(500m, Newer), Row(1000m, Older, documents: [Guid.NewGuid()])],
            [Row(100m, Older)],
            20m
        );
        AssertCloudMargin(
            [Row(500m, Newer), Row(1000m, Older, documents: [])],
            [Row(100m, Older)],
            null
        );
    }

    [Fact]
    public void RenamedMember_IsFoundInTheOlderFilingUnderItsOldName()
    {
        const string renamed = "test:CloudAndServicesMember";
        var restated = Newer.AddYears(-1);
        List<DimensionalRevenueRow> revenue =
        [
            Row(1000m, Older),
            Row(500m, restated),
            Row(600m, restated, year: 2024),
            Row(500m, Newer) with
            {
                Member = renamed,
            },
            Row(600m, Newer, year: 2024) with
            {
                Member = renamed,
            },
        ];
        List<DimensionalRevenueRow> income =
        [
            Row(100m, Older),
            Row(120m, Newer, year: 2024) with
            {
                Member = renamed,
            },
        ];
        foreach (var (before, after) in Margins(revenue, income))
        {
            var renamedRow = before.Members.Should().ContainSingle().Which;
            renamedRow.Member.Should().Be(renamed);
            renamedRow.Values.Should().Equal(20m, 20m);
            after.PeriodEnds.Should().Equal(End(2024));
            after.Members.Should().ContainSingle().Which.Values.Should().Equal(20m);
        }
    }

    [Fact]
    public void RowAndColumnWithoutAnyMarginLeft_Disappear()
    {
        List<DimensionalRevenueRow> revenue =
        [
            Row(500m, Newer),
            Row(1000m, Older),
            Row(400m, Newer) with
            {
                Member = Devices,
            },
            Row(800m, Older) with
            {
                Member = Devices,
            },
            Row(300m, Newer, year: 2024) with
            {
                Member = Devices,
            },
        ];
        List<DimensionalRevenueRow> income =
        [
            Row(100m, Older),
            Row(80m, Older) with
            {
                Member = Devices,
            },
            Row(30m, Newer, year: 2024) with
            {
                Member = Devices,
            },
        ];
        foreach (var (before, after) in Margins(revenue, income))
        {
            before.PeriodEnds.Should().Equal(End(2023), End(2024));
            before.Members.Should().HaveCount(2);
            after.PeriodEnds.Should().Equal(End(2024));
            var left = after.Members.Should().ContainSingle().Which;
            left.Member.Should().Be(Devices);
            left.Values.Should().Equal(10m);
            left.PeriodStarts.Should().Equal(Start(2024));
            left.DocumentIdsByPeriod.Should().ContainSingle();
        }
    }

    [Fact]
    public void EveryMarginBlank_ReturnsAnEmptySeries()
    {
        List<DimensionalRevenueRow> revenue = [];
        List<DimensionalRevenueRow> income = [];
        foreach (var year in new[] { 2022, 2023 })
        {
            foreach (var member in new[] { Cloud, Devices })
            {
                revenue.Add(Row(500m, Newer, year: year) with { Member = member });
                revenue.Add(Row(1000m, Older, year: year) with { Member = member });
                income.Add(Row(100m, Older, year: year) with { Member = member });
            }
        }
        foreach (var (before, after) in Margins(revenue, income))
        {
            before.Members.Should().HaveCount(2);
            after.Unit.Should().Be("%");
            after.PeriodEnds.Should().BeEmpty();
            after.Members.Should().BeEmpty();
        }
    }

    // PerkinElmer (now Revvity), fiscal 2020, from its 10-K filings of 2021, 2022 and 2023. The last one
    // restates the segment's revenue without the businesses being sold and states no segment income.
    [Fact]
    public void Recorded_PerkinElmer2020_OnlyTheRestatedSegmentGoesBlank()
    {
        const string diagnostics = "pki:DiagnosticsMember";
        const string discovery = "pki:DiscoveryAnalyticalSolutionsMember";
        var (start, end) = (new DateOnly(2019, 12, 30), new DateOnly(2021, 1, 3));
        var (first, second, third) = (
            new DateOnly(2021, 3, 2),
            new DateOnly(2022, 3, 3),
            new DateOnly(2023, 3, 1)
        );
        DimensionalRevenueRow Fact(string member, decimal value, DateOnly filed, int rank = 0) =>
            Row(value, filed) with
            {
                Member = member,
                PeriodStart = start,
                PeriodEnd = end,
                ConceptRank = rank,
            };

        List<DimensionalRevenueRow> revenue =
        [
            Fact(diagnostics, 2_066_942_000m, first, 3),
            Fact(diagnostics, 2_066_942_000m, second, 3),
            Fact(diagnostics, 2_066_942_000m, third, 3),
            Fact(discovery, 1_715_803_000m, first, 3),
            Fact(discovery, 1_715_803_000m, second, 3),
            Fact(discovery, 596_288_000m, third, 3),
        ];
        List<DimensionalRevenueRow> income =
        [
            Fact(diagnostics, 874_206_000m, first),
            Fact(diagnostics, 874_206_000m, second),
            Fact(discovery, 183_471_000m, first),
            Fact(discovery, 183_471_000m, second),
            Fact("us-gaap:CorporateMember", -79_096_000m, first),
            Fact("us-gaap:CorporateMember", -79_096_000m, second),
        ];
        foreach (var (before, after) in Margins(revenue, income))
        {
            before
                .Members.Single(row => row.Member == discovery)
                .Values.Single()
                .Should()
                .BeApproximately(30.77m, 0.005m);
            var left = after.Members.Should().ContainSingle().Which;
            left.Member.Should().Be(diagnostics);
            left.Values.Single().Should().BeApproximately(42.29m, 0.005m);
        }
    }

    // CenterPoint Energy, 2018, from its 10-K filings of 2020 and 2021. The older one states every segment
    // without the operating-segments qualifier, the newer one only with it.
    [Fact]
    public void Recorded_CenterPoint2018_OlderRevenueOnTheOtherMeasureDecides()
    {
        const string corporate = "us-gaap:CorporateAndOtherMember";
        var (older, newer) = (new DateOnly(2020, 2, 27), new DateOnly(2021, 2, 25));
        DimensionalRevenueRow Fact(string member, decimal millions, DateOnly filed) =>
            Row(millions * 1_000_000m, filed, qualified: filed == newer, year: 2018) with
            {
                Member = member,
            };

        List<DimensionalRevenueRow> revenue =
        [
            Fact("cnp:ElectricTransmissionDistributionMember", 3232m, older),
            Fact("cnp:EnergyServicesMember", 4411m, older),
            Fact("cnp:MidstreamInvestmentsMember", 0m, older),
            Fact("cnp:NaturalGasDistributionMember", 2931m, older),
            Fact(corporate, 15m, older),
            Fact("cnp:ElectricMember", 3232m, newer),
            Fact("cnp:MidstreamInvestmentsMember", 0m, newer),
            Fact("cnp:NaturalGasMember", 3031m, newer),
            Fact(corporate, 14m, newer),
        ];
        List<DimensionalRevenueRow> income =
        [
            Fact("cnp:ElectricTransmissionDistributionMember", 623m, older),
            Fact("cnp:EnergyServicesMember", -47m, older),
            Fact("cnp:MidstreamInvestmentsMember", 0m, older),
            Fact("cnp:NaturalGasDistributionMember", 266m, older),
            Fact(corporate, -11m, older),
        ];
        foreach (var (before, after) in Margins(revenue, income))
        {
            before
                .Members.Single(row => row.Member == corporate)
                .Values.Single()
                .Should()
                .BeApproximately(-78.57m, 0.005m);
            after.Members.Should().NotContain(row => row.Member == corporate);
        }
    }

    // Asserts that the amounts would give a margin, then whether the older filing lets it stand.
    private static void AssertCloudMargin(
        List<DimensionalRevenueRow> reportedRevenue,
        List<DimensionalRevenueRow> reportedIncome,
        decimal? expected
    )
    {
        foreach (var (before, after) in Margins(reportedRevenue, reportedIncome))
        {
            before.Members.Should().ContainSingle(row => row.Member == Cloud);
            var shown = after.Members.SingleOrDefault(row => row.Member == Cloud)?.Values.Single();
            shown.Should().Be(expected);
        }
    }

    // The margins without and with the reported rows, in three input orders that must agree.
    private static List<(AxisSeries Before, AxisSeries After)> Margins(
        List<DimensionalRevenueRow> reportedRevenue,
        List<DimensionalRevenueRow> reportedIncome
    )
    {
        var results = Enumerable
            .Range(0, 3)
            .Select(order =>
            {
                var revenueRows = Ordered(reportedRevenue, order);
                var incomeRows = Ordered(reportedIncome, order);
                var segments = RevenueBreakdownCore.SegmentAxes;
                var revenue = RevenueBreakdownCore.BuildAxisSeries(
                    revenueRows,
                    segments,
                    8,
                    null,
                    null
                );
                var income = RevenueBreakdownCore.BuildAxisSeries(
                    incomeRows,
                    segments,
                    8,
                    null,
                    null,
                    selectBasis: false,
                    namesFrom: revenue
                );
                return (
                    RevenueBreakdownCore.BuildSegmentMarginSeries(revenue, income),
                    RevenueBreakdownCore.BuildSegmentMarginSeries(
                        revenue,
                        income,
                        revenueRows,
                        incomeRows
                    )
                );
            })
            .ToList();
        results
            .Select(result => JsonSerializer.Serialize(result.Item2))
            .Distinct()
            .Should()
            .HaveCount(1);
        return results;
    }

    private static List<DimensionalRevenueRow> Ordered(List<DimensionalRevenueRow> rows, int order)
    {
        var ordered = rows.ToArray();
        if (order == 1)
        {
            Array.Reverse(ordered);
        }
        else if (order == 2)
        {
            new Random(20739).Shuffle(ordered);
        }
        return [.. ordered];
    }

    private static DimensionalRevenueRow Row(
        decimal value,
        DateOnly filed,
        bool? qualified = false,
        int year = 2023,
        Guid[] documents = null
    ) =>
        new(
            RevenueBreakdownCore.SegmentAxes[0],
            Cloud,
            End(year),
            value,
            "USD",
            filed,
            Start(year),
            year
        )
        {
            IsOperatingSegmentsQualified = qualified,
            DocumentIds = documents ?? [Filing(filed)],
        };

    // One filing per day unless a test names its documents.
    private static Guid Filing(DateOnly filed) => new(filed.DayNumber, 0, 0, new byte[8]);

    private static DateOnly Start(int year) => new(year, 1, 1);

    private static DateOnly End(int year) => new(year, 12, 31);
}
