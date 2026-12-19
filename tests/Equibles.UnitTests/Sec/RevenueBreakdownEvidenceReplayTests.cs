using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class RevenueBreakdownEvidenceReplayTests
{
    private const string OperatingIncome = "ProfitLossFromOperatingActivities";
    private const string OperatingSegmentsAxis = "ifrs-full:SegmentConsolidationItemsAxis";
    private const string OperatingSegmentsMember = "ifrs-full:OperatingSegmentsMember";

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

    private sealed record MeasureReplay(
        AxisSeries BaselineSegment,
        AxisSeries ProjectedSegment,
        int DirectCount,
        int CrossCutCount,
        int ConsolidatedCount
    );

    private sealed record TotalFact(
        DateOnly PeriodEnd,
        string Unit,
        string Concept,
        decimal Value,
        DateOnly FiledDate
    );

    [Fact]
    public void Replay_PhilipsAndNokia_PreservesAllRecordedFactsAndLegacyResults()
    {
        var fixture = Path.Combine(
            AppContext.BaseDirectory,
            "Sec",
            "Fixtures",
            "ifrs-revenue-breakdown-philips-nokia-fy2024-fy2025.json"
        );
        var facts = JsonSerializer.Deserialize<FixtureFact[]>(
            File.ReadAllText(fixture),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
        );
        var evidence = facts.Select(ToEvidence).ToArray();
        Assert.Equal(271, evidence.Length);
        Assert.Equal(evidence.Length, evidence.Select(f => f.InputId).Distinct().Count());

        var pairs = facts.Zip(evidence).ToArray();
        foreach (var (row, fact) in pairs)
            AssertFact(row, fact);

        var revenueRanks = GetIfrsRevenueRanks();
        var directCount = 0;
        var crossCutCount = 0;
        var consolidatedCount = 0;
        var subtotals = new List<RevenueParentEvidence>();
        var excluded = new List<RevenueFactEvidence>();

        foreach (var issuer in pairs.GroupBy(pair => pair.First.Issuer))
        {
            var revenue = ReplayMeasure(issuer, revenueRanks, subtotals, excluded, isIncome: false);
            var income = ReplayMeasure(issuer, revenueRanks, subtotals, excluded, isIncome: true);
            directCount += revenue.DirectCount + income.DirectCount;
            crossCutCount += revenue.CrossCutCount + income.CrossCutCount;
            consolidatedCount += revenue.ConsolidatedCount + income.ConsolidatedCount;

            var baselineMargin = RevenueBreakdownCore.BuildSegmentMarginSeries(
                revenue.BaselineSegment,
                income.BaselineSegment
            );
            var projectedMargin = RevenueBreakdownCore.BuildSegmentMarginSeries(
                revenue.ProjectedSegment,
                income.ProjectedSegment
            );
            AssertSerializedEqual(baselineMargin, projectedMargin);
        }

        Assert.Equal(200, directCount);
        Assert.Equal(27, crossCutCount);
        Assert.Equal(15, consolidatedCount);
        Assert.Equal(28, excluded.Count);
        var subtotal = Assert.Single(subtotals);
        Assert.Equal(RevenueParentScope.ScopedSubtotal, subtotal.Scope);
        Assert.Equal(RevenueBreakdownMeasure.OperatingIncome, subtotal.Fact.Measure);
        Assert.Equal(2_619_000_000m, subtotal.Fact.Value);
        Assert.Equal(OperatingSegmentsMember, Assert.Single(subtotal.Fact.Dimensions).Member);
    }

    private static Dictionary<string, int> GetIfrsRevenueRanks()
    {
        Assert.True(FinancialConceptAliases.TryResolve("revenue", out var concepts));
        var ranks = new Dictionary<string, int>();
        for (var index = 0; index < concepts.Count; index++)
        {
            var concept = concepts[index];
            if (concept.Taxonomy == FactTaxonomy.IfrsFull)
                ranks.TryAdd(concept.Tag, index);
        }
        return ranks;
    }

    private static void AssertFact(FixtureFact row, RevenueFactEvidence fact)
    {
        Assert.Equal(row.Issuer, fact.IssuerId);
        Assert.Equal($"ifrs-full:{row.Tag}", fact.Concept);
        var measure =
            row.Tag == OperatingIncome
                ? RevenueBreakdownMeasure.OperatingIncome
                : RevenueBreakdownMeasure.Revenue;
        Assert.Equal(measure, fact.Measure);
        Assert.Equal(
            row.Dimensions.Select(d => (d[0], d[1])),
            fact.Dimensions.Select(d => (d.Axis, d.Member))
        );
        Assert.Equal(row.PeriodStart, fact.PeriodStart);
        Assert.Equal(row.PeriodEnd, fact.PeriodEnd);
        Assert.Equal(row.Unit, fact.Unit);
        Assert.Equal(row.FiscalYear, fact.FiscalYear);
        Assert.Equal(row.Value, fact.Value);
        Assert.Equal(row.FiledDate, fact.FiledDate);
        Assert.Null(fact.AccessionNumber);
        Assert.Null(fact.DocumentId);
        Assert.Null(fact.ConceptNamespace);
        Assert.Null(fact.Decimals);
        Assert.Null(fact.FiscalPeriod);
    }

    private static MeasureReplay ReplayMeasure(
        IEnumerable<(FixtureFact Row, RevenueFactEvidence Fact)> issuer,
        IReadOnlyDictionary<string, int> revenueRanks,
        List<RevenueParentEvidence> subtotals,
        List<RevenueFactEvidence> excluded,
        bool isIncome
    )
    {
        var directRows = new List<DimensionalRevenueRow>();
        var baselineDirect = new List<DimensionalRevenueRow>();
        var crossCutRows = new List<CrossCutRevenueRow>();
        var baselineCrossCuts = new List<CrossCutRevenueRow>();
        var parents = new List<RevenueParentEvidence>();
        var rows = issuer.Where(pair => (pair.Row.Tag == OperatingIncome) == isIncome).ToArray();
        foreach (var (row, fact) in rows)
        {
            var axes = row
                .Dimensions.Select((dimension, index) => (dimension, index))
                .Where(d => RevenueBreakdownCore.AllAxes.Contains(d.dimension[0]))
                .Select(d => d.index)
                .ToArray();
            var allowed = row.Dimensions.All(d =>
                RevenueBreakdownCore.AllAxes.Contains(d[0]) || IsOperatingSegments(d)
            );
            var rank = isIncome ? 0 : revenueRanks[row.Tag];

            if (axes.Length == 1 && allowed)
            {
                baselineDirect.Add(LegacyDirect(row, axes[0], rank));
                directRows.Add(new DimensionalRevenueEvidence(fact, axes[0], rank).ToLegacy());
            }
            else if (axes.Length == 2 && allowed)
            {
                baselineCrossCuts.Add(LegacyCrossCut(row, axes[0], axes[1], rank));
                var crossCut = new CrossCutRevenueEvidence(fact, axes[0], axes[1], rank);
                crossCutRows.Add(crossCut.ToLegacy());
            }
            else if (row.Dimensions.Length == 0)
            {
                parents.Add(new(fact, RevenueParentScope.Consolidated));
            }
            else if (row.Dimensions.Length == 1 && IsOperatingSegments(row.Dimensions[0]))
            {
                subtotals.Add(new(fact, RevenueParentScope.ScopedSubtotal));
            }
            else
            {
                excluded.Add(fact);
            }
        }

        var directCount = directRows.Count;
        Assert.Equal(baselineDirect, directRows);
        Assert.Equal(baselineCrossCuts, crossCutRows);

        var baselineTotals = LegacyTotals(
            rows.Where(pair => pair.Row.Dimensions.Length == 0)
                .Select(pair => pair.Row)
                .Select(row => new TotalFact(
                    row.PeriodEnd,
                    row.Unit,
                    row.Tag,
                    row.Value,
                    row.FiledDate
                ))
        );
        var projectedTotals = LegacyTotals(
            parents
                .Select(parent => parent.Fact)
                .Select(f => new TotalFact(f.PeriodEnd, f.Unit, f.Concept, f.Value, f.FiledDate))
        );

        if (!isIncome)
        {
            foreach (var family in RevenueBreakdownCore.AxisFamilies)
            {
                var baselineRolled = RevenueBreakdownCore.RollUpCrossCuts(
                    baselineCrossCuts,
                    family,
                    baselineDirect,
                    baselineTotals
                );
                var projectedRolled = RevenueBreakdownCore.RollUpCrossCuts(
                    crossCutRows,
                    family,
                    directRows,
                    projectedTotals
                );
                Assert.Equal(baselineRolled, projectedRolled);
                baselineDirect.AddRange(baselineRolled);
                directRows.AddRange(projectedRolled);
            }
        }

        AxisSeries baselineSegment = null;
        AxisSeries projectedSegment = null;
        var segmentAxes = RevenueBreakdownCore.SegmentAxes;
        var families = isIncome ? [segmentAxes] : RevenueBreakdownCore.AxisFamilies;
        foreach (var family in families)
        {
            var baseline = RevenueBreakdownCore.BuildAxisSeries(
                baselineDirect,
                family,
                8,
                baselineTotals
            );
            var projected = RevenueBreakdownCore.BuildAxisSeries(
                directRows,
                family,
                8,
                projectedTotals
            );
            var series = new RevenueAxisSeriesEvidence(projected).ToLegacy();
            AssertSerializedEqual(baseline, series);

            if (family == segmentAxes)
            {
                baselineSegment = baseline;
                projectedSegment = series;
            }
        }

        return new(
            baselineSegment,
            projectedSegment,
            directCount,
            crossCutRows.Count,
            parents.Count
        );
    }

    private static bool IsOperatingSegments(string[] dimension) =>
        dimension[0] == OperatingSegmentsAxis && dimension[1] == OperatingSegmentsMember;

    private static RevenueFactEvidence ToEvidence(FixtureFact row, int index) =>
        new(
            InputId: $"fixture-row-{index}",
            IssuerId: row.Issuer,
            Concept: $"ifrs-full:{row.Tag}",
            Measure: row.Tag == OperatingIncome
                ? RevenueBreakdownMeasure.OperatingIncome
                : RevenueBreakdownMeasure.Revenue,
            Dimensions: row.Dimensions.Select(d => new ParsedXbrlDimension
                {
                    Axis = d[0],
                    Member = d[1],
                })
                .ToList(),
            Unit: row.Unit,
            Value: row.Value,
            PeriodEnd: row.PeriodEnd,
            FiledDate: row.FiledDate,
            PeriodStart: row.PeriodStart,
            FiscalYear: row.FiscalYear
        );

    private static DimensionalRevenueRow LegacyDirect(FixtureFact row, int index, int rank)
    {
        var dimension = row.Dimensions[index];
        return new(
            dimension[0],
            dimension[1],
            row.PeriodEnd,
            row.Value,
            row.Unit,
            row.FiledDate,
            row.PeriodStart,
            row.FiscalYear,
            rank
        );
    }

    private static CrossCutRevenueRow LegacyCrossCut(
        FixtureFact row,
        int indexA,
        int indexB,
        int rank
    )
    {
        var a = row.Dimensions[indexA];
        var b = row.Dimensions[indexB];
        return new(
            a[0],
            a[1],
            b[0],
            b[1],
            row.PeriodEnd,
            row.Value,
            row.Unit,
            row.FiledDate,
            row.PeriodStart,
            row.FiscalYear,
            rank
        );
    }

    private static Dictionary<(DateOnly, string), IReadOnlyList<decimal>> LegacyTotals(
        IEnumerable<TotalFact> parents
    ) =>
        parents
            .GroupBy(f => (f.PeriodEnd, f.Unit))
            .ToDictionary(
                period => period.Key,
                period =>
                    (IReadOnlyList<decimal>)
                        period
                            .GroupBy(f => f.Concept)
                            .Select(concept =>
                                concept.OrderByDescending(f => f.FiledDate).First().Value
                            )
                            .ToList()
            );

    private static void AssertSerializedEqual<T>(T baseline, T projected) =>
        Assert.Equal(
            JsonSerializer.SerializeToUtf8Bytes(baseline),
            JsonSerializer.SerializeToUtf8Bytes(projected)
        );
}
