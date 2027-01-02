using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The picks every single-concept fact series shares. A flow is identified by its fiscal period, so
/// a series holds one fact per <c>(FiscalYear, FiscalPeriod)</c> bucket; a balance or a share count
/// is identified by its as-of date, so it holds one fact per date (see
/// <see cref="FinancialConceptAliases.IsInstant"/>).
/// </summary>
public static class FinancialFactSeriesShaper
{
    /// <summary>
    /// One fact for a fiscal bucket, or null when no fact measures the bucket's granularity.
    /// <paramref name="corroborationContext"/> is the alias's whole history, which a FullYear
    /// transition stub needs; without it such a stub fails closed. <paramref name="units"/> settles a
    /// filing that states two currencies for a caller that reads one period; it lets no stub through.
    /// </summary>
    public static FinancialFact PickBestFact(
        IEnumerable<FinancialFact> bucket,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported = false,
        IReadOnlyCollection<FinancialFact> corroborationContext = null,
        SeriesUnits units = null
    )
    {
        // A quarter reads as the discrete three months, never the year-to-date total a 10-Q tags
        // under the same fiscal Q2/Q3. A duration over the annual ceiling is never a period.
        var candidates = bucket
            .Where(f =>
                f.PeriodType != FactPeriodType.Duration
                || Span(f) is >= 0 and <= FiscalPeriodSpanDays.MaxAnnual
            )
            .ToList();
        if (candidates.Count == 0)
            return null;

        var fiscalPeriod = candidates[0].FiscalPeriod;
        var preferredSpan = candidates
            .Where(f =>
                f.PeriodType != FactPeriodType.Duration
                || fiscalPeriod switch
                {
                    SecFiscalPeriod.FullYear => Span(f) >= FiscalPeriodSpanDays.MinAnnual,
                    SecFiscalPeriod.H1 or SecFiscalPeriod.H2 => Span(f)
                        is >= FiscalPeriodSpanDays.MinHalfYear
                            and <= FiscalPeriodSpanDays.MaxHalfYear,
                    _ => Span(f) <= FiscalPeriodSpanDays.MaxQuarter,
                }
            )
            .ToList();
        if (preferredSpan.Count > 0)
        {
            // A period a duration measures is never read off an instant in the same bucket: the
            // instant is a declaration or payment-date disclosure dated after the period end.
            var durations = preferredSpan
                .Where(f => f.PeriodType == FactPeriodType.Duration)
                .ToList();
            candidates = durations.Count > 0 ? durations : preferredSpan;
        }
        else if (fiscalPeriod == SecFiscalPeriod.FullYear)
        {
            // FullYear is the enum's zero value, so unclassified sub-annual spans land here too;
            // only a transition stub its neighbouring years seam in on both sides publishes.
            candidates = candidates
                .Where(f => AnnualTransitionStubs.IsCorroborated(f, corroborationContext))
                .ToList();
            if (candidates.Count == 0)
                return null;
        }
        else
        {
            return null;
        }

        // Reading the history's units is worth it only where the bucket holds several.
        if (units == null && candidates.Select(f => f.Unit).Distinct().Count() > 1)
            units = new SeriesUnits(corroborationContext ?? candidates);

        // Latest period end first: a filing re-reports comparative prior periods under its own
        // fiscal identity, and those tie the current figure on span and filed date.
        return OrderByAuthority(
                candidates.OrderByDescending(f => f.PeriodEnd),
                conceptPriority,
                asOriginallyReported,
                units
            )
            .First();
    }

    /// <summary>
    /// The annual flow of one fiscal-year bucket, with the evidence behind the choice. Authority is, in order: the
    /// latest period end, the best form rank for the period, the lowest concept priority, the latest filing date and
    /// the highest accession (ordinal). Facts still tied state one figure or the year is withheld: nothing in the
    /// filings says which of two equally ranked figures is right, so unlike <see cref="PickBestFact"/> no unit vote
    /// and no row order settles it. Only full-year durations count, so a transition stub, a discrete quarter or a
    /// point under the year selects nothing. The caller passes consolidated facts, as for <see cref="PickBestFact"/>.
    /// Duplicates of the winning figure are ordered by what they say of their source. Copies alike on every key state
    /// equivalent data, so which instance is returned cannot matter.
    /// </summary>
    public static AnnualFactSelection SelectAnnual(
        IEnumerable<FinancialFact> bucket,
        IReadOnlyDictionary<Guid, int> conceptPriority
    )
    {
        // The keys after accession never choose between figures; they only give duplicates and the
        // lists returned an order of their own.
        var ranked = bucket
            .Where(IsFullYearFlow)
            .OrderByDescending(f => f.PeriodEnd)
            .ThenBy(f => Authority(f).FormRank)
            .ThenBy(f => Authority(f).ConceptRank)
            .ThenByDescending(f => f.FiledDate)
            .ThenByDescending(Accession, StringComparer.Ordinal)
            .ThenBy(f => f.Value)
            .ThenBy(f => f.Unit, StringComparer.Ordinal)
            .ThenBy(f => f.PeriodStart)
            .ThenBy(f => f.FinancialConceptId)
            .ThenBy(f => f.DimensionsKey, StringComparer.Ordinal)
            .ThenBy(f => f.Form?.Value, StringComparer.Ordinal)
            .ThenBy(f => f.DocumentId)
            .ThenBy(f => f.Source)
            .ThenBy(f => f.Frame, StringComparer.Ordinal)
            .ThenBy(f => f.Id)
            .ToList();
        if (ranked.Count == 0)
            return AnnualFactSelection.Empty;

        var first = ranked[0];
        var tiedBeforeAccession = ranked.Where(f => Authority(f) == Authority(first)).ToList();
        var equallyRanked = tiedBeforeAccession
            .Where(f => string.Equals(Accession(f), Accession(first), StringComparison.Ordinal))
            .ToList();
        var figures = equallyRanked.Select(f => (f.Value, f.Unit)).Distinct().ToList();
        return new AnnualFactSelection
        {
            Winner = figures.Count == 1 ? first : null,
            EquallyRanked = equallyRanked,
            TiedBeforeAccession = tiedBeforeAccession,
            ConflictingValues = figures.Count == 1 ? [] : figures,
        };

        // A derived fact names no filing, as null or as empty (StatementQuarterDerivation.IsDerived);
        // the two spellings never rank one figure above another.
        static string Accession(FinancialFact fact) => fact.AccessionNumber ?? "";

        (DateOnly PeriodEnd, int FormRank, int ConceptRank, DateOnly FiledDate) Authority(
            FinancialFact fact
        ) =>
            (
                fact.PeriodEnd,
                FinancialFactSourcePriority.Rank(fact.Form, fact.PeriodStart, fact.PeriodEnd),
                conceptPriority.GetValueOrDefault(fact.AliasRankConceptId, int.MaxValue),
                fact.FiledDate
            );
    }

    /// <summary>
    /// One fact per as-of date, for a series of balances or share counts. The value is the most
    /// authoritative filing of that date. The fiscal stamp is the smallest one the date carries, its
    /// own period, should a filing re-report the date under its own identity.
    /// </summary>
    public static List<FinancialFact> PickPerDate(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported = false
    )
    {
        var instants = facts.Where(f => f.PeriodStart == f.PeriodEnd).ToList();
        return PickPerDate(
            instants,
            conceptPriority,
            asOriginallyReported,
            new SeriesUnits(instants)
        );
    }

    /// <summary>
    /// The same pick over <paramref name="units"/> of the series as filed, for a caller that has replaced figures since.
    /// </summary>
    public static List<FinancialFact> PickPerDate(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        SeriesUnits units
    )
    {
        return facts
            .Where(f => f.PeriodStart == f.PeriodEnd)
            .GroupBy(f => f.PeriodEnd)
            .Select(date =>
            {
                var value = ByAuthority(date, conceptPriority, asOriginallyReported, units)[0];
                var own = date.OrderBy(f => f.FiscalYear).ThenBy(f => f.FiscalPeriod).First();
                return value.FiscalYear == own.FiscalYear && value.FiscalPeriod == own.FiscalPeriod
                    ? value
                    : value.Restamped(own.FiscalYear, own.FiscalPeriod);
            })
            .ToList();
    }

    /// <summary>
    /// The facts of one date in the order <see cref="PickPerDate"/> picks them, so a rule can judge what reads the date
    /// once the first leaves. <paramref name="units"/> are those of the filer's whole series.
    /// </summary>
    internal static IReadOnlyList<FinancialFact> ByAuthority(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        SeriesUnits units
    ) =>
        OrderByAuthority(facts.OrderBy(_ => 0), conceptPriority, asOriginallyReported, units)
            .ToList();

    /// <summary>
    /// One pick per actual reporting span. A date window can reduce a fiscal bucket to a comparative
    /// re-report of an earlier period; the smallest stamp is that period's own identity.
    /// </summary>
    public static List<FinancialFact> DedupeByReportingSpan(IEnumerable<FinancialFact> picked) =>
        picked
            .GroupBy(f => (f.PeriodStart, f.PeriodEnd, f.PeriodType))
            .Select(g => g.OrderBy(f => f.FiscalYear).ThenBy(f => f.FiscalPeriod).First())
            .ToList();

    // Canonical periodic source (a year the annual report's), then the alias's primary tag, then the
    // latest filing (or the earliest, as originally reported), with the accession as the stable
    // same-day tiebreak, and the filer's own currency within a filing (SeriesUnits).
    private static IOrderedEnumerable<FinancialFact> OrderByAuthority(
        IOrderedEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        SeriesUnits units
    )
    {
        var ranked = facts
            .ThenBy(f => FinancialFactSourcePriority.Rank(f.Form, f.PeriodStart, f.PeriodEnd))
            .ThenBy(f => conceptPriority.GetValueOrDefault(f.AliasRankConceptId, int.MaxValue));
        var byFiling = asOriginallyReported
            ? ranked.ThenBy(f => f.FiledDate).ThenBy(f => f.AccessionNumber)
            : ranked.ThenByDescending(f => f.FiledDate).ThenByDescending(f => f.AccessionNumber);
        return units?.Settle(byFiling) ?? byFiling;
    }

    private static bool IsFullYearFlow(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.FullYear
        && fact.PeriodType == FactPeriodType.Duration
        && Span(fact) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
