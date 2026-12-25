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
    private const string SegmentsAxis = "ifrs-full:SegmentsAxis";
    private const string GeographyAxis = "ifrs-full:GeographicalAreasAxis";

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
        IReadOnlyDictionary<string[], AxisSeries> BaselineSeries,
        AxisSeries ProjectedSegment,
        IReadOnlyList<DimensionalRevenueEvidence> Direct,
        IReadOnlyList<CrossCutRevenueEvidence> CrossCuts,
        IReadOnlyList<RevenueParentEvidence> Parents,
        IReadOnlyList<RevenueFactEvidence> Excluded,
        IReadOnlyDictionary<(DateOnly, string), IReadOnlyList<decimal>> BaselineTotals
    );

    private sealed record TotalFact(
        DateOnly PeriodEnd,
        string Unit,
        string Concept,
        decimal Value,
        DateOnly FiledDate
    );

    [Fact]
    public void Replay_PhilipsAndNokia_PreservesProjectionAndComparesOptInResolution()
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
        var segmentAxes = RevenueBreakdownCore.SegmentAxes;

        foreach (var issuer in pairs.GroupBy(pair => pair.First.Issuer))
        {
            var revenue = ReplayMeasure(issuer, revenueRanks, isIncome: false);
            var income = ReplayMeasure(issuer, revenueRanks, isIncome: true);

            var baselineMargin = RevenueBreakdownCore.BuildSegmentMarginSeries(
                revenue.BaselineSeries[segmentAxes],
                income.BaselineSeries[segmentAxes]
            );
            var projectedMargin = RevenueBreakdownCore.BuildSegmentMarginSeries(
                revenue.ProjectedSegment,
                income.ProjectedSegment
            );
            AssertSerializedEqual(baselineMargin, projectedMargin);

            var inventory = issuer.Key switch
            {
                "philips" => (85, 0, 6, 0, 12, 3, 0, 0),
                "nokia" => (86, 27, 3, 24, 17, 3, 1, 4),
                _ => throw new InvalidOperationException($"Unexpected issuer {issuer.Key}"),
            };
            Assert.Equal(
                inventory,
                (
                    revenue.Direct.Count,
                    revenue.CrossCuts.Count,
                    revenue.Parents.Count,
                    revenue.Excluded.Count,
                    income.Direct.Count,
                    income.Parents.Count(p => p.Scope == RevenueParentScope.Consolidated),
                    income.Parents.Count(p => p.Scope == RevenueParentScope.ScopedSubtotal),
                    income.Excluded.Count
                )
            );
            Assert.Empty(income.CrossCuts);

            AssertOptInResults(issuer.Select(pair => pair.Second), revenue, income);
            AssertLegacyResults(issuer.Key, revenue, income, baselineMargin);

            if (issuer.Key == "nokia")
            {
                var subtotal = Assert.Single(
                    income.Parents,
                    p => p.Scope == RevenueParentScope.ScopedSubtotal
                );
                Assert.Equal(RevenueBreakdownMeasure.OperatingIncome, subtotal.Fact.Measure);
                Assert.Equal(new DateOnly(2024, 12, 31), subtotal.Fact.PeriodEnd);
                Assert.Equal(2_619_000_000m, subtotal.Fact.Value);
                var qualifier = Assert.Single(subtotal.Fact.Dimensions);
                Assert.Equal(
                    (OperatingSegmentsAxis, OperatingSegmentsMember),
                    (qualifier.Axis, qualifier.Member)
                );

                var originalConsolidated = Assert.Single(
                    income.Parents,
                    p =>
                        p.Scope == RevenueParentScope.Consolidated
                        && p.Fact.PeriodEnd == subtotal.Fact.PeriodEnd
                        && p.Fact.FiledDate == subtotal.Fact.FiledDate
                );
                Assert.Equal(1_999_000_000m, originalConsolidated.Fact.Value);
            }
        }
    }

    private static void AssertLegacyResults(
        string issuer,
        MeasureReplay revenue,
        MeasureReplay income,
        AxisSeries margin
    )
    {
        var segments = revenue.BaselineSeries[RevenueBreakdownCore.SegmentAxes];
        var geography = revenue.BaselineSeries[RevenueBreakdownCore.GeographyAxes];
        var products = revenue.BaselineSeries[RevenueBreakdownCore.ProductAxes];
        var segmentIncome = income.BaselineSeries[RevenueBreakdownCore.SegmentAxes];
        Assert.Null(products.Unit);
        Assert.Empty(products.PeriodEnds);
        Assert.Empty(products.Members);

        if (issuer == "philips")
        {
            AssertLegacySeries(
                segments,
                "EUR",
                [4, 4],
                ("phg:ConnectedCareMember", 5_134_000_000m, 5_076_000_000m)
            );
            AssertLegacySeries(
                geography,
                "EUR",
                [11, 10],
                ("country:US", 7_227_000_000m, 7_130_000_000m),
                ("ifrs-full:ForeignCountriesMember", 18_021_000_000m, null)
            );
            AssertLegacySeries(
                segmentIncome,
                "EUR",
                [4, 4],
                ("phg:ConnectedCareMember", -466_000_000m, 89_000_000m),
                ("phg:OtherMember", -142_000_000m, -100_000_000m)
            );
            AssertLegacySeries(margin, "%", [4, 4], ("phg:ConnectedCareMember", -9.0767m, 1.7533m));
        }
        else
        {
            // The bare network-infrastructure amounts equal the three reported components in
            // both years, so the existing arithmetic proof removes that redundant row.
            AssertLegacySeries(
                segments,
                "EUR",
                [8, 8],
                ("nok:MobileNetworksMember", 8_158_000_000m, 7_806_000_000m)
            );
            AssertLegacySeries(
                geography,
                "EUR",
                [16, 7],
                ("srt:NorthAmericaMember", 5_381_000_000m, 6_201_000_000m),
                ("country:US", 5_032_000_000m, null)
            );
            AssertLegacySeries(
                segmentIncome,
                "EUR",
                [6, 6],
                ("nok:MobileNetworksMember", 452_000_000m, 220_000_000m),
                ("nok:GroupCommonAndOtherMember", -349_000_000m, -373_000_000m),
                ("ifrs-full:ReportableSegmentsMember", 2_584_000_000m, 2_024_000_000m)
            );
            AssertLegacySeries(
                margin,
                "%",
                [5, 4],
                ("nok:MobileNetworksMember", 5.5406m, 2.8183m),
                ("nok:GroupCommonAndOtherMember", -1292.5926m, null)
            );
        }

        var totals = income.BaselineTotals;
        Assert.Equal(2, totals.Count);
        Assert.Equal(
            issuer == "philips" ? 529_000_000m : 1_970_000_000m,
            Assert.Single(totals[(new DateOnly(2024, 12, 31), "EUR")])
        );
        Assert.Equal(
            issuer == "philips" ? 1_424_000_000m : 885_000_000m,
            Assert.Single(totals[(new DateOnly(2025, 12, 31), "EUR")])
        );
    }

    private static void AssertLegacySeries(
        AxisSeries series,
        string unit,
        int[] cellCounts,
        params (string Member, decimal? Fy2024, decimal? Fy2025)[] samples
    )
    {
        Assert.Equal(unit, series.Unit);
        Assert.Equal([new DateOnly(2024, 12, 31), new DateOnly(2025, 12, 31)], series.PeriodEnds);
        Assert.Equal(
            cellCounts,
            series.PeriodEnds.Select(
                (_, index) => series.Members.Count(member => member.Values[index].HasValue)
            )
        );
        foreach (var (member, fy2024, fy2025) in samples)
        {
            var actual = Assert.Single(series.Members, row => row.Member == member).Values;
            var values =
                unit == "%"
                    ? actual.Select(value => value.HasValue ? Math.Round(value.Value, 4) : value)
                    : actual;
            Assert.Equal(new[] { fy2024, fy2025 }, values);
        }
    }

    private static void AssertOptInResults(
        IEnumerable<RevenueFactEvidence> facts,
        MeasureReplay revenue,
        MeasureReplay income
    )
    {
        var direct = RevenueBreakdownResolver.Resolve(revenue.Direct, revenue.Parents);
        Assert.Empty(direct.Schemes);
        AssertDiagnostics(revenue.Direct, direct.DirectDiagnostics, row => row.Fact);
        AssertDiagnostics(revenue.Parents, direct.ParentDiagnostics, row => row.Fact);

        foreach (var axis in new[] { SegmentsAxis, GeographyAxis })
        {
            var derived = RevenueBreakdownResolver.ResolveWithDerivations(
                axis,
                revenue.Direct,
                revenue.CrossCuts,
                revenue.Parents
            );
            Assert.Empty(derived.Schemes);
            AssertDiagnostics(revenue.Direct, derived.DirectDiagnostics, row => row.Fact);
            AssertDiagnostics(revenue.CrossCuts, derived.CrossCutDiagnostics, row => row.Fact);
            AssertDiagnostics(revenue.Parents, derived.ParentDiagnostics, row => row.Fact);
        }

        Assert.Empty(
            RevenueBreakdownResolver.AnalyzeMemberRenames(revenue.Direct, revenue.Parents)
        );

        var signed = RevenueBreakdownResolver.ResolveOperatingIncome(income.Direct, income.Parents);
        Assert.Empty(signed.Groups);
        AssertDiagnostics(income.Direct, signed.DirectDiagnostics, row => row.Fact);
        AssertDiagnostics(income.Parents, signed.ParentDiagnostics, row => row.Fact);

        var classified = revenue
            .Direct.Select(row => row.Fact)
            .Concat(revenue.CrossCuts.Select(row => row.Fact))
            .Concat(revenue.Parents.Select(row => row.Fact))
            .Concat(revenue.Excluded)
            .Concat(income.Direct.Select(row => row.Fact))
            .Concat(income.Parents.Select(row => row.Fact))
            .Concat(income.Excluded);
        Assert.Equal(
            facts.OrderBy(fact => fact.InputId, StringComparer.Ordinal),
            classified.OrderBy(fact => fact.InputId, StringComparer.Ordinal)
        );
    }

    private static void AssertDiagnostics<T>(
        IReadOnlyList<T> inputs,
        IReadOnlyList<RevenueEvidenceDiagnostic<T>> diagnostics,
        Func<T, RevenueFactEvidence> source
    )
        where T : class
    {
        Assert.All(
            diagnostics,
            diagnostic =>
            {
                Assert.NotNull(diagnostic.Evidence);
                Assert.Equal(RevenueResolutionReason.InvalidFilingIdentity, diagnostic.Reason);
            }
        );
        Assert.Equal(
            inputs.OrderBy(row => source(row).InputId, StringComparer.Ordinal),
            diagnostics
                .Select(d => d.Evidence)
                .OrderBy(row => source(row).InputId, StringComparer.Ordinal)
        );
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
        bool isIncome
    )
    {
        var direct = new List<DimensionalRevenueEvidence>();
        var baselineDirect = new List<DimensionalRevenueRow>();
        var crossCuts = new List<CrossCutRevenueEvidence>();
        var baselineCrossCuts = new List<CrossCutRevenueRow>();
        var parents = new List<RevenueParentEvidence>();
        var excluded = new List<RevenueFactEvidence>();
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
                direct.Add(new(fact, axes[0], rank));
            }
            else if (axes.Length == 2 && allowed)
            {
                baselineCrossCuts.Add(LegacyCrossCut(row, axes[0], axes[1], rank));
                crossCuts.Add(new(fact, axes[0], axes[1], rank));
            }
            else if (row.Dimensions.Length == 0)
            {
                parents.Add(new(fact, RevenueParentScope.Consolidated));
            }
            else if (row.Dimensions.Length == 1 && IsOperatingSegments(row.Dimensions[0]))
            {
                parents.Add(new(fact, RevenueParentScope.ScopedSubtotal));
            }
            else
            {
                excluded.Add(fact);
            }
        }

        var directRows = direct.Select(row => row.ToLegacy()).ToList();
        var crossCutRows = crossCuts.Select(row => row.ToLegacy()).ToList();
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
                .Where(parent => parent.Scope == RevenueParentScope.Consolidated)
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
                Assert.Empty(baselineRolled);
                Assert.Equal(baselineRolled, projectedRolled);
                baselineDirect.AddRange(baselineRolled);
                directRows.AddRange(projectedRolled);
            }
        }

        var baselineSeries = new Dictionary<string[], AxisSeries>();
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
            baselineSeries.Add(family, baseline);

            if (family == segmentAxes)
                projectedSegment = series;
        }

        return new(
            baselineSeries,
            projectedSegment,
            direct,
            crossCuts,
            parents,
            excluded,
            baselineTotals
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
        )
        {
            IsOperatingSegmentsQualified = row.Dimensions.Any(IsOperatingSegments),
        };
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
        )
        {
            IsOperatingSegmentsQualified = row.Dimensions.Any(IsOperatingSegments),
        };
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
