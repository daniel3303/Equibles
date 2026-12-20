using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownToolsBuildAxisSeriesTests
{
    private static readonly DateOnly Fy2023 = new(2023, 12, 31);
    private static readonly DateOnly Fy2024 = new(2024, 12, 31);

    [Fact]
    public void BuildAxisSeries_RestatedAndForeignAxisRows_PivotsLatestFiledPerMemberOldestFirst()
    {
        // Pins the pivot the GetRevenueBreakdown tables are built from: only the
        // requested axes contribute, the latest-filed fact wins a restated
        // (member, period) cell, columns read oldest-first, and a member missing a
        // year carries null (rendered as a dash) — never a fabricated zero.
        var first = Guid.NewGuid();
        var amendment = Guid.NewGuid();
        var rows = new List<DimensionalRevenueRow>
        {
            new(
                "us-gaap:StatementBusinessSegmentsAxis",
                "acme:CloudMember",
                Fy2023,
                60m,
                "USD",
                new DateOnly(2024, 2, 1)
            )
            {
                DocumentIds = [first],
            },
            new(
                "us-gaap:StatementBusinessSegmentsAxis",
                "acme:CloudMember",
                Fy2024,
                80m,
                "USD",
                new DateOnly(2025, 2, 1)
            )
            {
                DocumentIds = [Guid.NewGuid()],
            },
            // Restatement of FY2024 — latest filed must win.
            new(
                "us-gaap:StatementBusinessSegmentsAxis",
                "acme:CloudMember",
                Fy2024,
                90m,
                "USD",
                new DateOnly(2025, 4, 1)
            )
            {
                DocumentIds = [amendment],
            },
            // Second member, FY2024 only — FY2023 cell must be null.
            new(
                "us-gaap:StatementBusinessSegmentsAxis",
                "acme:HardwareMember",
                Fy2024,
                40m,
                "USD",
                new DateOnly(2025, 2, 1)
            ),
            // Geography row — not part of the segment axis bucket.
            new(
                "srt:StatementGeographicalAxis",
                "country:US",
                Fy2024,
                70m,
                "USD",
                new DateOnly(2025, 2, 1)
            ),
        };

        var (unit, periodEnds, members) = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            ["us-gaap:StatementBusinessSegmentsAxis"],
            maxYears: 8,
            // No consolidated total seeded — every period falls to the latest-filed-per-member
            // merge, the behaviour this test pins.
            new Dictionary<(DateOnly, string), IReadOnlyList<decimal>>()
        );

        unit.Should().Be("USD");
        periodEnds.Should().Equal(Fy2023, Fy2024);
        members.Should().HaveCount(2, "the geography row belongs to another axis");
        members[0].Label.Should().Be("Cloud", "members order by latest-period value");
        members[0].Values.Should().Equal(60m, 90m);
        members[0].DocumentIdsByPeriod[0].Should().Equal(first);
        members[0].DocumentIdsByPeriod[1].Should().Equal(amendment);
        members[1].Values.Should().Equal(null, 40m);
    }

    [Fact]
    public void BuildAxisSeries_MissingMiddlePeriod_KeepsSourceColumnsAligned()
    {
        var axis = RevenueBreakdownCore.SegmentAxes[0];
        var first = Guid.NewGuid();
        var last = Guid.NewGuid();
        var fy2025 = Fy2024.AddYears(1);
        var series = RevenueBreakdownCore.BuildAxisSeries(
            [
                new(axis, "acme:CloudMember", Fy2023, 60m, "USD", Fy2023) { DocumentIds = [first] },
                new(axis, "acme:HardwareMember", Fy2024, 40m, "USD", Fy2024)
                {
                    DocumentIds = [Guid.NewGuid()],
                },
                new(axis, "acme:CloudMember", fy2025, 90m, "USD", fy2025)
                {
                    DocumentIds = [last, Guid.Empty, last],
                },
            ],
            [axis],
            8,
            new Dictionary<(DateOnly, string), IReadOnlyList<decimal>>()
        );

        series.PeriodEnds.Should().Equal(Fy2023, Fy2024, fy2025);
        var cloud = series.Members.Single(m => m.Label == "Cloud");
        cloud.Values.Should().Equal(60m, null, 90m);
        cloud.DocumentIdsByPeriod.Should().HaveCount(3);
        cloud.DocumentIdsByPeriod[0].Should().Equal(first);
        cloud.DocumentIdsByPeriod[1].Should().BeNull();
        cloud.DocumentIdsByPeriod[2].Should().Equal(last);
    }
}
