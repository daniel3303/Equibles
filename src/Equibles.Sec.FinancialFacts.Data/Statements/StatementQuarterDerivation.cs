using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Derives missing discrete quarters from consecutive cumulative facts in one currency.
/// The source facts remain unchanged; derived rows exist only in the read path.
/// </summary>
public static class StatementQuarterDerivation
{
    // The shared quarter band: a 16-week quarter (Kroger's first) must chain like any other.
    private const int MinQuarterDays = FiscalPeriodSpanDays.MinQuarter;
    private const int MaxQuarterDays = FiscalPeriodSpanDays.MaxQuarter;

    // Revenue is a sales total: a worked-out quarter below zero means the figures subtracted do not
    // measure the same thing.
    private static readonly HashSet<string> NonNegativeAliases =
    [
        "revenue",
        "depreciation-and-amortization",
        "depreciation",
        "share-based-compensation",
        "capital-expenditures",
        "acquisitions",
        "share-repurchases",
        "dividends-paid",
        "debt-issued",
        "debt-repaid",
        "stock-issued",
    ];

    public static IReadOnlyList<FinancialFact> AppendDerived(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> rejectNegativeConceptIds = null
    ) => AppendDerived(facts, rejectNegativeConceptIds, null);

    public static IReadOnlyList<FinancialFact> AppendDerived(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> rejectNegativeConceptIds,
        IReadOnlySet<Guid> operatingCashFlowConceptIds,
        // Facts outside the ones read that say what a held cash-flow quarter was; never rows themselves.
        IReadOnlyCollection<FinancialFact> operatingCashFlowWitnesses = null
    )
    {
        var result = facts.ToList();
        var spans = SelectSpans(facts);

        foreach (
            var concept in spans.GroupBy(s =>
                (
                    s.Fact.EquityIssuerId,
                    s.Fact.FinancialConceptId,
                    s.Fact.Unit,
                    s.Fact.DimensionsKey
                )
            )
        )
        {
            var conceptSpans = concept.ToList();
            foreach (var current in conceptSpans)
            {
                var prior = FindPrior(current, conceptSpans);
                if (prior == null || HasReportedQuarter(current, conceptSpans))
                    continue;

                var derived = Derive(prior, current);
                if (
                    derived.Value < 0m
                    && rejectNegativeConceptIds?.Contains(derived.FinancialConceptId) == true
                )
                    continue;

                result.Add(derived);
            }
        }

        if (operatingCashFlowConceptIds == null || operatingCashFlowConceptIds.Count == 0)
            return result;
        var cashFlow = OperatingCashFlowQuarterEvidence.Read(
            [.. facts, .. operatingCashFlowWitnesses ?? []],
            operatingCashFlowConceptIds
        );
        return [.. cashFlow.WithoutRefused(result), .. cashFlow.Replacements];
    }

    /// <summary>Whether a derived quarter of the canonical alias is dropped when it comes out negative.</summary>
    public static bool IsNonNegative(string canonicalAlias) =>
        NonNegativeAliases.Contains(canonicalAlias);

    public static bool IsDerived(FinancialFact fact) =>
        fact.Form == null && string.IsNullOrEmpty(fact.AccessionNumber);

    public static HashSet<Guid> GetNonNegativeConceptIds(
        IEnumerable<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        var nonNegative = lines.Where(line => NonNegativeAliases.Contains(line.Alias)).ToList();
        var ids = nonNegative
            .SelectMany(line => line.Concepts)
            .Select(reference =>
                conceptIdByKey.GetValueOrDefault((reference.Taxonomy, reference.Tag))
            )
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        // The line's stand-ins are charges like the concepts they stand in for.
        if (nonNegative.Any(line => DepreciationTotal.IsFamily(line.Concepts)))
            ids.UnionWith(DepreciationTotal.StandInConceptIds);
        ids.UnionWith(
            nonNegative
                .SelectMany(line => AnchoredStandIns.ForAll(line.Concepts))
                .Select(standIn => standIn.ConceptId)
        );
        return ids;
    }

    private static List<SpanFact> SelectSpans(IReadOnlyCollection<FinancialFact> facts) =>
        facts
            .Where(f =>
                f.PeriodType == FactPeriodType.Duration
                && CurrencyUnits.IsCurrency(f.Unit)
                && f.PeriodEnd >= f.PeriodStart
                && Span(f) <= StatementLineFacts.MaxSupportedDurationDays
            )
            .GroupBy(f =>
                (
                    f.EquityIssuerId,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.FinancialConceptId,
                    f.Unit,
                    f.DimensionsKey
                )
            )
            .Select(g => new SpanFact(
                g.OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber)
                    .First(),
                g.OrderBy(f => f.FiscalYear)
                    .ThenBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenByDescending(f => f.FiledDate)
                    .First()
            ))
            .ToList();

    private static SpanFact FindPrior(SpanFact current, IReadOnlyCollection<SpanFact> spans)
    {
        var priorPeriod = current.Identity.FiscalPeriod switch
        {
            SecFiscalPeriod.Q2 => SecFiscalPeriod.Q1,
            SecFiscalPeriod.Q3 => SecFiscalPeriod.Q2,
            _ => (SecFiscalPeriod?)null,
        };
        if (priorPeriod == null || !HasExpectedCurrentSpan(current))
            return null;

        return spans
            .Where(s =>
                s.Identity.FiscalYear == current.Identity.FiscalYear
                && s.Identity.FiscalPeriod == priorPeriod
                && s.Fact.PeriodStart == current.Fact.PeriodStart
                && OneBasis(s.Fact, current.Fact)
                && HasExpectedPriorSpan(s, priorPeriod.Value)
                && IsQuarterRemainder(s.Fact.PeriodEnd, current.Fact.PeriodEnd)
            )
            .OrderByDescending(s => s.Fact.FiledDate)
            .ThenByDescending(s => s.Fact.AccessionNumber)
            .FirstOrDefault();
    }

    private static bool HasExpectedCurrentSpan(SpanFact current) =>
        current.Identity.FiscalPeriod switch
        {
            SecFiscalPeriod.Q2 => IsCumulativeSpan(current.Fact, 2),
            SecFiscalPeriod.Q3 => IsCumulativeSpan(current.Fact, 3),
            _ => false,
        };

    private static bool HasExpectedPriorSpan(SpanFact prior, SecFiscalPeriod period) =>
        period switch
        {
            SecFiscalPeriod.Q1 => IsQuarterSpan(prior.Fact),
            SecFiscalPeriod.Q2 => IsCumulativeSpan(prior.Fact, 2),
            SecFiscalPeriod.Q3 => IsCumulativeSpan(prior.Fact, 3),
            _ => false,
        };

    private static bool HasReportedQuarter(SpanFact current, IReadOnlyCollection<SpanFact> spans) =>
        spans.Any(s =>
            s.Fact.PeriodEnd == current.Fact.PeriodEnd
            && s.Identity.FiscalPeriod == current.Identity.FiscalPeriod
            && IsQuarterSpan(s.Fact)
        );

    private static FinancialFact Derive(SpanFact prior, SpanFact current) =>
        new()
        {
            EquityIssuerId = current.Fact.EquityIssuerId,
            FinancialConceptId = current.Fact.FinancialConceptId,
            Unit = current.Fact.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = prior.Fact.PeriodEnd.AddDays(1),
            PeriodEnd = current.Fact.PeriodEnd,
            Value = current.Fact.Value - prior.Fact.Value,
            FiscalYear = current.Identity.FiscalYear,
            FiscalPeriod = current.Identity.FiscalPeriod,
            FiledDate =
                current.Fact.FiledDate > prior.Fact.FiledDate
                    ? current.Fact.FiledDate
                    : prior.Fact.FiledDate,
            DimensionsKey = current.Fact.DimensionsKey,
            Source = current.Fact.Source,
            WorkedOutFrom = [current.Fact, prior.Fact],
        };

    /// <summary>
    /// Whether two figures may be subtracted: an interim statement table can follow other accounting
    /// standards than the tagged annual report (TSMC's 6-K and 20-F), so a figure read from one never
    /// combines with a tagged figure.
    /// </summary>
    public static bool OneBasis(FinancialFact left, FinancialFact right) =>
        (left.Source == FinancialFactSource.ReportedStatement)
        == (right.Source == FinancialFactSource.ReportedStatement);

    private static bool IsQuarterSpan(FinancialFact fact) =>
        Span(fact) is >= MinQuarterDays and <= MaxQuarterDays;

    private static bool IsCumulativeSpan(FinancialFact fact, int quarters) =>
        Span(fact) >= MinQuarterDays * quarters && Span(fact) <= MaxQuarterDays * quarters;

    private static bool IsQuarterRemainder(DateOnly priorEnd, DateOnly currentEnd) =>
        currentEnd.DayNumber - priorEnd.DayNumber is >= MinQuarterDays and <= MaxQuarterDays;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;

    private sealed record SpanFact(FinancialFact Fact, FinancialFact Identity);
}
