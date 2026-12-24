using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>Judges the standalone Q2 when a tagged operating cash-flow filing repeats its H1 there.</summary>
public sealed class OperatingCashFlowQuarterEvidence
{
    private static readonly IReadOnlyList<FinancialConceptAliases.ConceptRef> Concepts =
        FinancialConceptAliases.TryResolve("operating-cash-flow", out var concepts) ? concepts : [];

    private readonly IReadOnlySet<Guid> _conceptIds;
    private readonly List<FinancialFact> _echoes = [];
    private readonly List<FinancialFact> _replacements = [];

    private OperatingCashFlowQuarterEvidence(IReadOnlySet<Guid> conceptIds) =>
        _conceptIds = conceptIds;

    public IReadOnlyList<FinancialFact> Replacements => _replacements;

    public static HashSet<Guid> ConceptIds(
        IEnumerable<KeyValuePair<(FactTaxonomy Taxonomy, string Tag), Guid>> concepts
    ) =>
        concepts
            .Where(pair => IsConcept(pair.Key.Taxonomy, pair.Key.Tag))
            .Select(pair => pair.Value)
            .ToHashSet();

    public static bool IsConcept(FactTaxonomy taxonomy, string tag) =>
        Concepts.Any(concept => concept.Taxonomy == taxonomy && concept.Tag == tag);

    public static OperatingCashFlowQuarterEvidence Read(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> conceptIds
    )
    {
        var evidence = new OperatingCashFlowQuarterEvidence(conceptIds);
        if (conceptIds == null || conceptIds.Count == 0)
            return evidence;

        foreach (
            var group in facts
                .Where(f => conceptIds.Contains(f.FinancialConceptId) && IsTaggedFlow(f))
                .GroupBy(Scope)
        )
        {
            var halfYears = group.Where(IsHalfYear).ToLookup(f => f.PeriodEnd);
            var firstQuarters = group
                .Where(f => f.FiscalPeriod == SecFiscalPeriod.Q1 && IsQuarter(f))
                .ToLookup(f => (f.PeriodStart, f.PeriodEnd));
            foreach (
                var throughQuarter in group
                    .Where(f => f.FiscalPeriod == SecFiscalPeriod.Q2 && IsQuarter(f))
                    .GroupBy(f => f.PeriodEnd)
            )
            {
                var halfYearVersions = halfYears[throughQuarter.Key];
                foreach (var quarterVersions in throughQuarter.GroupBy(f => f.PeriodStart))
                    evidence.Judge(
                        quarterVersions,
                        throughQuarter,
                        halfYearVersions,
                        firstQuarters
                    );
            }
        }
        return evidence;
    }

    public IEnumerable<FinancialFact> WithoutRefused(IEnumerable<FinancialFact> facts) =>
        WithoutHeldContexts(facts).Where(f => !StandsInForHeldQuarter(f));

    /// <summary>
    /// Drops the held quarters alone. A comparative stamped with a held quarter's label stays, for a
    /// reader that proves its own year's fourth quarter with it; such a reader keeps it off the held
    /// label with <see cref="StandsInForHeldQuarter"/>.
    /// </summary>
    public IEnumerable<FinancialFact> WithoutHeldContexts(IEnumerable<FinancialFact> facts) =>
        _echoes.Count == 0 ? facts : facts.Where(f => !_echoes.Any(echo => Refuses(f, echo)));

    // A filing can stamp its comparative with the current quarter's label. When the current
    // quarter is withheld, the older value may still stand under its own label.
    public bool StandsInForHeldQuarter(FinancialFact candidate) =>
        _echoes.Any(echo =>
            candidate.PeriodType == FactPeriodType.Duration
            && SameAliasScope(candidate, echo)
            && candidate.FiscalYear == echo.FiscalYear
            && candidate.FiscalPeriod == echo.FiscalPeriod
            && candidate.PeriodEnd < echo.PeriodStart
            && IsQuarter(candidate)
        );

    private bool Refuses(FinancialFact candidate, FinancialFact echo)
    {
        if (candidate.PeriodType != FactPeriodType.Duration || !SameAliasScope(candidate, echo))
            return false;
        if (candidate.PeriodStart == echo.PeriodStart && candidate.PeriodEnd == echo.PeriodEnd)
        {
            // A generic remainder under another tag can be another cash-flow scope.
            return StatementQuarterDerivation.IsDerived(candidate)
                || (
                    Scope(candidate) == Scope(echo)
                    && (
                        !IsTaggedFlow(candidate)
                        || candidate.FiledDate < echo.FiledDate
                        || SameFiling(candidate, echo)
                    )
                );
        }

        return false;
    }

    private bool SameAliasScope(FinancialFact candidate, FinancialFact echo) =>
        _conceptIds.Contains(candidate.FinancialConceptId)
        && candidate.EquityIssuerId == echo.EquityIssuerId
        && candidate.Unit == echo.Unit
        && candidate.DimensionsKey == echo.DimensionsKey;

    public IEnumerable<DateOnly> RefusedEnds(string unit) =>
        _echoes.Where(echo => echo.Unit == unit).Select(echo => echo.PeriodEnd).Distinct();

    private void Judge(
        IEnumerable<FinancialFact> quarters,
        IEnumerable<FinancialFact> sameEndQuarters,
        IEnumerable<FinancialFact> halfYears,
        ILookup<(DateOnly Start, DateOnly End), FinancialFact> firstQuarters
    )
    {
        var ordered = NewestFirst(quarters).ToList();
        var echoes =
            new List<(FinancialFact Quarter, FinancialFact HalfYear, FinancialFact Prior)>();
        foreach (
            var quarter in ordered.Where(q =>
                FinancialFactSourcePriority.IsInterimPeriodicForm(q.Form)
            )
        )
        {
            var sameFiling = halfYears.Where(h => SameFiling(h, quarter)).ToList();
            if (sameFiling.Count != 1 || sameFiling[0].Value != quarter.Value)
                continue;

            var halfYear = sameFiling[0];
            var available = firstQuarters[(halfYear.PeriodStart, quarter.PeriodStart.AddDays(-1))]
                .Where(f => f.FiledDate < quarter.FiledDate || SameFiling(f, quarter))
                .ToList();
            var prior = NewestFirst(available).FirstOrDefault();
            if (
                prior == null
                || available.Any(f => f.FiledDate == prior.FiledDate && f.Value != prior.Value)
                || !Contradicts(quarter, halfYear, prior)
            )
                continue;
            echoes.Add((quarter, halfYear, prior));
        }
        if (echoes.Count == 0)
            return;

        // A later standalone disclosure can answer the quarter. An older version of the same context
        // cannot silently take over after a filing calls that context's meaning into question.
        _echoes.AddRange(echoes.Select(echo => echo.Quarter));
        var last = echoes[0];
        if (
            ordered.Any(q =>
                q.FiledDate >= last.Quarter.FiledDate
                && !echoes.Any(echo => SameFiling(echo.Quarter, q))
            )
        )
            return;

        var priorVersions = firstQuarters[(last.HalfYear.PeriodStart, last.Prior.PeriodEnd)];
        var halves = halfYears.ToList();
        var witness = NewestFirst(
                halves.Where(h =>
                    h.PeriodStart == last.HalfYear.PeriodStart
                    && !sameEndQuarters.Any(q => SameFiling(h, q))
                )
            )
            .FirstOrDefault();
        var firstQuarter = NewestFirst(
                priorVersions.Where(q =>
                    q.Value == last.Prior.Value
                    && !SameFiling(q, last.Quarter)
                    && q.FiledDate <= last.Quarter.FiledDate
                )
            )
            .FirstOrDefault();
        // A repeated H1 in an independent filing vindicates the cumulative reading. A changed H1 or
        // Q1 may be a recast, so a remainder across those bases would invent a standalone quarter.
        if (
            witness == null
            || firstQuarter == null
            || halves.Any(h => h.PeriodStart != witness.PeriodStart || h.Value != witness.Value)
            || priorVersions.Any(q => q.Value != last.Prior.Value)
            || !Contradicts(last.Quarter, witness, firstQuarter)
        )
            return;

        decimal remainder;
        try
        {
            remainder = witness.Value - firstQuarter.Value;
        }
        catch (OverflowException)
        {
            return;
        }
        _replacements.Add(
            new FinancialFact
            {
                EquityIssuerId = last.Quarter.EquityIssuerId,
                FinancialConceptId = last.Quarter.FinancialConceptId,
                Unit = last.Quarter.Unit,
                DimensionsKey = last.Quarter.DimensionsKey,
                Source = last.Quarter.Source,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = last.Quarter.PeriodStart,
                PeriodEnd = last.Quarter.PeriodEnd,
                FiscalYear = halves.Min(h => h.FiscalYear),
                FiscalPeriod = SecFiscalPeriod.Q2,
                FiledDate =
                    witness.FiledDate > firstQuarter.FiledDate
                        ? witness.FiledDate
                        : firstQuarter.FiledDate,
                Value = remainder,
                WorkedOutFrom = [witness, firstQuarter],
            }
        );
    }

    private static bool Contradicts(
        FinancialFact quarter,
        FinancialFact halfYear,
        FinancialFact prior
    )
    {
        if (
            HalfUnit(prior) is not { } priorRounding
            || HalfUnit(quarter) is not { } quarterRounding
            || HalfUnit(halfYear) is not { } halfYearRounding
        )
            return false;
        var priorOutsideRounding = Math.Abs(prior.Value) - priorRounding;
        return priorOutsideRounding > quarterRounding
            && priorOutsideRounding - quarterRounding > halfYearRounding;
    }

    private static decimal? HalfUnit(FinancialFact fact)
    {
        if (fact.Decimals is >= 28)
            return 0m;
        if (fact.Decimals is < -29)
            return null;
        if (fact.Decimals is { } decimals)
        {
            var unit = 0.5m;
            for (var i = 0; i < Math.Abs(decimals); i++)
                unit = decimals < 0 ? unit * 10m : unit / 10m;
            return unit;
        }

        // Company Facts omits XBRL precision. Use the coarsest decimal quantum visible in
        // the cached value; a zero there gives no indication of how coarsely it was rounded.
        if (fact.Value == 0m)
            return null;
        var quantum = 1m;
        while (quantum <= decimal.MaxValue / 10m && fact.Value % (quantum * 10m) == 0m)
            quantum *= 10m;
        return quantum / 2m;
    }

    private static IOrderedEnumerable<FinancialFact> NewestFirst(
        IEnumerable<FinancialFact> facts
    ) =>
        facts
            .OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
            .ThenByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal);

    private static bool IsTaggedFlow(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.Source is FinancialFactSource.CompanyFacts or FinancialFactSource.FilingXbrl
        && CurrencyUnits.IsCurrency(fact.Unit)
        && fact.FiledDate >= fact.PeriodEnd
        && !string.IsNullOrEmpty(fact.AccessionNumber)
        && FinancialFactSourcePriority.Rank(fact.Form) == 0;

    private static bool IsQuarter(FinancialFact fact) =>
        Span(fact) is >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter;

    private static bool IsHalfYear(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.Q2
        && Span(fact)
            is >= 2 * FiscalPeriodSpanDays.MinQuarter
                and <= 2 * FiscalPeriodSpanDays.MaxQuarter;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;

    private static bool SameFiling(FinancialFact left, FinancialFact right) =>
        left.AccessionNumber == right.AccessionNumber
        && left.FiledDate == right.FiledDate
        && left.Form == right.Form
        && (
            left.DocumentId == null
            || right.DocumentId == null
            || left.DocumentId == right.DocumentId
        );

    private static (
        Guid Issuer,
        Guid Concept,
        string Unit,
        string Dimensions,
        FinancialFactSource Source
    ) Scope(FinancialFact fact) =>
        (fact.EquityIssuerId, fact.FinancialConceptId, fact.Unit, fact.DimensionsKey, fact.Source);
}
