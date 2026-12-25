using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownToolsBuildSegmentMarginSeriesTests
{
    private static readonly DateOnly BwaEnd = new(2025, 12, 31);
    private static readonly DateOnly BwaStart = new(2025, 1, 1);
    private static readonly DateOnly BwaFiled = new(2026, 2, 11);
    private const string Drivetrain = "bwa:DrivetrainMorseSystemsMember";
    private const string Battery = "bwa:BatteryChargingSystemsMember";

    // Recorded BWA FY2025 amounts in millions. Older alternatives exercise filing age.
    [Theory]
    [InlineData(0, 5654, -1, 1041, false)]
    [InlineData(0, 5654, null, null, false)]
    [InlineData(-1, 5654, null, null, true)]
    [InlineData(0, 5635, null, null, true)]
    [InlineData(null, null, null, null, true)]
    [InlineData(0, 5654, -1, 1042, false)]
    public void BuildSegmentMarginSeries_UsesLatestAmountsAndFilingDates(
        int? alternateRevenueDays,
        int? alternateRevenue,
        int? alternateIncomeDays,
        int? alternateIncome,
        bool marginShown
    )
    {
        var reportedRevenue = new List<DimensionalRevenueRow> { Bwa(Drivetrain, 5635m, false) };
        var reportedIncome = new List<DimensionalRevenueRow> { Bwa(Drivetrain, 1041m, true) };
        if (alternateRevenueDays is int revenueDays && alternateRevenue is int revenue)
        {
            // An older equal filing must never stand in for the latest amount on this tag.
            reportedRevenue.Add(Bwa(Drivetrain, 5635m, true, revenueDays - 1));
            reportedRevenue.Add(Bwa(Drivetrain, revenue, true, revenueDays));
        }
        if (alternateIncomeDays is int incomeDays && alternateIncome is int income)
        {
            reportedIncome.Add(Bwa(Drivetrain, income, false, incomeDays));
        }

        AssertMarginInBothOrders(
            reportedRevenue,
            reportedIncome,
            Drivetrain,
            5635m,
            1041m,
            marginShown
        );
    }

    [Fact]
    public void BuildSegmentMarginSeries_CurrentEqualRevenueOverridesDifferingIncome()
    {
        // A better-ranked qualified revenue concept selects the same reported battery amount.
        // Equal bare revenue supports the displayed bare income despite its differing alternative.
        List<DimensionalRevenueRow> reportedRevenue =
        [
            Bwa(Drivetrain, 5635m, false) with
            {
                ConceptRank = 1,
            },
            Bwa(Drivetrain, 5654m, true),
            Bwa(Battery, 590m, false) with
            {
                ConceptRank = 1,
            },
            Bwa(Battery, 590m, true),
        ];
        List<DimensionalRevenueRow> reportedIncome =
        [
            Bwa(Battery, -45m, false),
            Bwa(Battery, -39m, true),
        ];
        AssertMarginInBothOrders(reportedRevenue, reportedIncome, Battery, 590m, -45m, true);
    }

    [Theory]
    [InlineData(1041, true)]
    [InlineData(1042, false)]
    public void BuildSegmentMarginSeries_CurrentIncomeAlternativeCanSupportTheDisplayedPair(
        int qualifiedIncome,
        bool marginShown
    )
    {
        List<DimensionalRevenueRow> reportedRevenue =
        [
            Bwa(Drivetrain, 5635m, false) with
            {
                ConceptRank = 1,
            },
            Bwa(Drivetrain, 5654m, true),
        ];
        List<DimensionalRevenueRow> reportedIncome =
        [
            Bwa(Drivetrain, 1041m, false),
            Bwa(Drivetrain, qualifiedIncome, true),
        ];
        AssertMarginInBothOrders(
            reportedRevenue,
            reportedIncome,
            Drivetrain,
            5654m,
            1041m,
            marginShown
        );
    }

    [Fact]
    public void BuildSegmentMarginSeries_AlternativeMustMatchExactSpanAndUnit()
    {
        List<DimensionalRevenueRow> reportedRevenue =
        [
            Bwa(Drivetrain, 5635m, false),
            Bwa(Drivetrain, 5654m, true) with
            {
                PeriodStart = BwaStart.AddDays(-1),
            },
            Bwa(Drivetrain, 5654m, true, -1) with
            {
                Unit = "CAD",
            },
        ];
        List<DimensionalRevenueRow> reportedIncome = [Bwa(Drivetrain, 1041m, true)];

        AssertMarginInBothOrders(reportedRevenue, reportedIncome, Drivetrain, 5635m, 1041m, true);
    }

    private static DimensionalRevenueRow Bwa(
        string member,
        decimal amount,
        bool qualified,
        int filingDayOffset = 0
    ) =>
        new(
            RevenueBreakdownCore.SegmentAxes[0],
            member,
            BwaEnd,
            amount,
            "USD",
            BwaFiled.AddDays(filingDayOffset),
            BwaStart
        )
        {
            IsOperatingSegmentsQualified = qualified,
            DocumentIds = [Guid.NewGuid()],
        };

    private static void AssertMarginInBothOrders(
        List<DimensionalRevenueRow> reportedRevenue,
        List<DimensionalRevenueRow> reportedIncome,
        string member,
        decimal revenueAmount,
        decimal incomeAmount,
        bool marginShown
    )
    {
        foreach (var reverse in new[] { false, true })
        {
            var revenueFacts = reverse
                ? reportedRevenue.AsEnumerable().Reverse().ToList()
                : reportedRevenue;
            var incomeFacts = reverse
                ? reportedIncome.AsEnumerable().Reverse().ToList()
                : reportedIncome;
            var segments = RevenueBreakdownCore.SegmentAxes;
            var revenue = RevenueBreakdownCore.BuildAxisSeries(
                revenueFacts,
                segments,
                1,
                null,
                null
            );
            var income = RevenueBreakdownCore.BuildAxisSeries(
                incomeFacts,
                segments,
                1,
                null,
                null,
                selectBasis: false
            );
            var revenueMember = revenue.Members.Single(row => row.Member == member);
            var incomeMember = income.Members.Single();
            revenueMember.Values.Should().Equal(revenueAmount);
            incomeMember.Values.Should().Equal(incomeAmount);
            revenueMember
                .QualifiedByPeriod.Single()
                .Should()
                .NotBe(incomeMember.QualifiedByPeriod.Single());

            var margin = RevenueBreakdownCore.BuildSegmentMarginSeries(
                revenue,
                income,
                revenueFacts,
                incomeFacts
            );
            if (marginShown)
            {
                var cell = margin.Members.Should().ContainSingle().Which;
                cell.Values.Should().Equal(incomeAmount / revenueAmount * 100m);
                cell.DocumentIdsByPeriod.Single()
                    .Should()
                    .BeEquivalentTo(
                        revenueMember
                            .DocumentIdsByPeriod.Single()
                            .Concat(incomeMember.DocumentIdsByPeriod.Single())
                    );
            }
            else
            {
                margin.Members.Should().BeEmpty();
            }
        }
    }

    [Fact]
    public void BuildSegmentMarginSeries_MatchesFoldedQNameAndPeriod_WithPositiveRevenueOnly()
    {
        var fy2023 = new DateOnly(2023, 12, 31);
        var fy2024 = new DateOnly(2024, 12, 31);
        var fy2025 = new DateOnly(2025, 12, 31);
        var fy2023Start = new DateOnly(2023, 1, 1);
        var fy2024Start = new DateOnly(2024, 1, 1);
        var fy2025Start = new DateOnly(2025, 1, 1);
        var shared = Guid.NewGuid();
        var incomeFiling = Guid.NewGuid();
        var revenue = new AxisSeries(
            "USD",
            [fy2023, fy2024],
            [
                new("acme:Cloud_Member", "Cloud", [100m, 200m], [fy2023Start, fy2024Start])
                {
                    DocumentIdsByPeriod =
                    [
                        [Guid.NewGuid()],
                        [shared],
                    ],
                },
                new("sales:SharedMember", "Shared", [50m, 50m], [fy2023Start, fy2024Start]),
                new("acme:ZeroMember", "Zero", [0m, 0m], [fy2023Start, fy2024Start]),
            ]
        );
        var income = new AxisSeries(
            "USD",
            [fy2024, fy2025],
            [
                new("ACME:CloudMember", "Cloud", [50m, 999m], [fy2024Start, fy2025Start])
                {
                    DocumentIdsByPeriod =
                    [
                        [shared, incomeFiling],
                        [Guid.NewGuid()],
                    ],
                },
                new("profit:SharedMember", "Shared", [20m, 20m], [fy2024Start, fy2025Start]),
                new("acme:ZeroMember", "Zero", [10m, 10m], [fy2024Start, fy2025Start]),
            ]
        );

        var result = RevenueBreakdownCore.BuildSegmentMarginSeries(revenue, income);

        result.Unit.Should().Be("%");
        result
            .PeriodEnds.Should()
            .ContainSingle("only an exact shared period is computable")
            .Which.Should()
            .Be(fy2024);
        result.Members.Should().ContainSingle();
        result.Members[0].Member.Should().Be("acme:Cloud_Member");
        result.Members[0].Values.Should().Equal(25m);
        result
            .Members[0]
            .DocumentIdsByPeriod.Single()
            .Should()
            .BeEquivalentTo(new[] { shared, incomeFiling });
        result
            .Members.Should()
            .NotContain(
                m => m.Label == "Shared",
                "equal display labels from different member QNames are not the same segment"
            );
        result
            .Members.Should()
            .NotContain(m => m.Label == "Zero", "non-positive revenue is never a denominator");
    }

    [Fact]
    public void BuildSegmentMarginSeries_SameEndButDifferentDuration_DoesNotDivide()
    {
        var end = new DateOnly(2024, 12, 31);
        var revenue = new AxisSeries(
            "USD",
            [end],
            [new("acme:CloudMember", "Cloud", [200m], [new DateOnly(2024, 1, 1)])]
        );
        var income = new AxisSeries(
            "USD",
            [end],
            [new("acme:CloudMember", "Cloud", [50m], [new DateOnly(2023, 10, 1)])]
        );

        var result = RevenueBreakdownCore.BuildSegmentMarginSeries(revenue, income);

        result.Members.Should().BeEmpty("an exact period match includes both duration endpoints");
    }

    [Fact]
    public void BuildSegmentMarginSeries_DifferentCurrencies_DoesNotDivide()
    {
        var end = new DateOnly(2024, 12, 31);
        var start = new DateOnly(2024, 1, 1);
        var revenue = new AxisSeries(
            "USD",
            [end],
            [new("acme:CloudMember", "Cloud", [200m], [start])]
        );
        var income = new AxisSeries(
            "EUR",
            [end],
            [new("acme:CloudMember", "Cloud", [50m], [start])]
        );

        var result = RevenueBreakdownCore.BuildSegmentMarginSeries(revenue, income);

        result.Members.Should().BeEmpty("a ratio across different currencies is meaningless");
    }
}
