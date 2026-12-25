using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// IFRS filers (20-F, 40-F) tag revenue on the IFRS 8 axes, which the breakdown core did not
/// read, so GetRevenueBreakdown answered that they had no dimensional revenue. The fixture is
/// the FY2024 and FY2025 annual revenue and operating-profit facts two IFRS filers (Philips,
/// Nokia) filed with the SEC, as stored, restricted to the IFRS breakdown and consolidation
/// axes. Rows are shaped the way the single-axis and cross-cut queries shape them.
/// </summary>
public class RevenueBreakdownCoreIfrsAxesTests
{
    private const string FixtureName = "ifrs-revenue-breakdown-philips-nokia-fy2024-fy2025.json";
    private static readonly DateOnly Fy2025 = new(2025, 12, 31);

    // The revenue alias order: IFRS Revenue ahead of contract-only revenue.
    private static readonly string[] RevenueTags = ["Revenue", "RevenueFromContractsWithCustomers"];

    private sealed record FixtureFact(
        string Issuer,
        string Tag,
        string Unit,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        decimal Value,
        DateOnly FiledDate,
        int FiscalYear,
        string[][] Dimensions
    );

    [Fact]
    public void BuildAxisSeries_IfrsFiler_BreaksDownSegmentsAndRegionsInReportingCurrency()
    {
        var facts = Load("philips", RevenueTags);
        var rows = SingleAxisRows(facts);
        var totals = Totals(facts);

        var segments = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            RevenueBreakdownCore.SegmentAxes,
            8,
            totals
        );

        segments.Unit.Should().Be("EUR", "figures stay in the reporting currency as filed");
        segments
            .Members.Select(m => m.Label)
            .Should()
            .BeEquivalentTo("Connected Care", "Diagnosis Treatment", "Personal Health", "Other");
        var fy2025 = segments.PeriodEnds.IndexOf(Fy2025);
        // IFRS Revenue (EUR 17,834m) wins over contract-only revenue (EUR 17,461m), whose
        // segment figures differ, so every member comes from one concept and the axis
        // reconciles to the consolidated Revenue total.
        segments.Members.Sum(m => m.Values[fy2025]).Should().Be(17_834_000_000m);
        segments
            .Members.Single(m => m.Label == "Connected Care")
            .Values[fy2025]
            .Should()
            .Be(5_076_000_000m);

        var regions = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            RevenueBreakdownCore.GeographyAxes,
            8,
            totals
        );
        regions.Unit.Should().Be("EUR");
        regions
            .Members.Single(m => m.Label == "United States")
            .Values[regions.PeriodEnds.IndexOf(Fy2025)]
            .Should()
            .Be(7_130_000_000m);
    }

    [Fact]
    public void BuildAxisSeries_IfrsConsolidationItems_KeepsOperatingSegmentsAndNeverShowsEliminations()
    {
        var facts = Load("nokia", RevenueTags);
        var rows = SingleAxisRows(facts);

        var segments = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            RevenueBreakdownCore.SegmentAxes,
            8,
            Totals(facts)
        );

        // Fixed Networks is tagged only with the IFRS operating-segments qualifier.
        segments.Members.Select(m => m.Label).Should().Contain("Fixed Networks");
        // Facts on the elimination and reconciling members are excluded at the shape gate,
        // so their segment rows never reach the axis on their own.
        rows.Should()
            .NotContain(r => r.Value == -12_000_000m && r.Member == "nok:OtherSegmentsMember");
        segments.Members.Select(m => m.Member).Should().NotContain("nok:OtherSegmentsMember");
    }

    [Fact]
    public void RollUpCrossCuts_IfrsRegionBySegmentLegs_RollUpOntoTheSegmentFamily()
    {
        var facts = Load("nokia", RevenueTags);
        var crossCuts = facts
            .Where(f => f.Dimensions.Length == 2 && f.Dimensions.All(d => IsBreakdownAxis(d[0])))
            .Select(f => new CrossCutRevenueRow(
                f.Dimensions[0][0],
                f.Dimensions[0][1],
                f.Dimensions[1][0],
                f.Dimensions[1][1],
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.PeriodStart,
                f.FiscalYear,
                Array.IndexOf(RevenueTags, f.Tag)
            )
            {
                IsOperatingSegmentsQualified = false,
            })
            .ToList();

        // No single-axis segment cut supplied, so the region x segment legs rebuild it.
        var rolled = RevenueBreakdownCore.RollUpCrossCuts(
            crossCuts,
            RevenueBreakdownCore.SegmentAxes,
            [],
            Totals(facts)
        );

        // EMEA 2,650 + Americas 3,688 + APAC 1,648: Nokia's stated Network Infrastructure
        // revenue for FY2025.
        rolled
            .Single(r => r.Member == "nok:NetworkInfrastructure1Member" && r.PeriodEnd == Fy2025)
            .Value.Should()
            .Be(7_986_000_000m);
    }

    private static bool IsBreakdownAxis(string axis) => RevenueBreakdownCore.AllAxes.Contains(axis);

    // The single-axis query's shape: exactly one breakdown axis, anything else only the
    // operating-segments qualifier.
    private static List<DimensionalRevenueRow> SingleAxisRows(List<FixtureFact> facts) =>
        facts
            .Where(f =>
                f.Dimensions.Count(d => IsBreakdownAxis(d[0])) == 1
                && f.Dimensions.All(d =>
                    IsBreakdownAxis(d[0])
                    || (
                        RevenueBreakdownCore.QualifierAxes.Contains(d[0])
                        && RevenueBreakdownCore.QualifierMembers.Contains(d[1])
                    )
                )
            )
            .Select(f =>
            {
                var dimension = f.Dimensions.Single(d => IsBreakdownAxis(d[0]));
                return new DimensionalRevenueRow(
                    dimension[0],
                    dimension[1],
                    f.PeriodEnd,
                    f.Value,
                    f.Unit,
                    f.FiledDate,
                    f.PeriodStart,
                    f.FiscalYear,
                    Array.IndexOf(RevenueTags, f.Tag)
                )
                {
                    IsOperatingSegmentsQualified = f.Dimensions.Any(d =>
                        RevenueBreakdownCore.QualifierAxes.Contains(d[0])
                        && RevenueBreakdownCore.QualifierMembers.Contains(d[1])
                    ),
                };
            })
            .ToList();

    private static Dictionary<(DateOnly, string), IReadOnlyList<decimal>> Totals(
        List<FixtureFact> facts
    ) =>
        facts
            .Where(f => f.Dimensions.Length == 0)
            .GroupBy(f => (f.PeriodEnd, f.Unit))
            .ToDictionary(
                g => g.Key,
                g =>
                    (IReadOnlyList<decimal>)
                        g.GroupBy(f => f.Tag)
                            .Select(t => t.OrderByDescending(f => f.FiledDate).First().Value)
                            .ToList()
            );

    private static List<FixtureFact> Load(string issuer, string[] tags) =>
        JsonSerializer
            .Deserialize<List<FixtureFact>>(
                File.ReadAllText(
                    Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", FixtureName)
                ),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
            )
            .Where(f => f.Issuer == issuer && tags.Contains(f.Tag))
            .ToList();
}
