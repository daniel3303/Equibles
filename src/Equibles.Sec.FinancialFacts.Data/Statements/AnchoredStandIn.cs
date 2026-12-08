using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A labelled figure for an alias in the years its own concepts state nothing: the company's own line that its report
/// anchors under <see cref="WiderIfrsTag"/> and over <see cref="NarrowerIfrsTag"/> (ESMA wider-narrower anchors,
/// <see cref="FinancialConceptAnchor"/>), and, when <see cref="CombinedIfrsTag"/> is set, the alias's IFRS line that
/// states the wider measure. Stored facts stay as filed: a stand-in is a copy carrying <see cref="ConceptId"/>, and
/// every surface marks it and says <see cref="Note"/>. A definition with <see cref="Parts"/> sums the standard lines
/// a company states the balance in by type. A definition with neither anchor tags nor parts reads only what a host's
/// own source states (<see cref="FromStated"/>). <see cref="AnchoredStandIns"/> lists the definitions.
/// </summary>
/// <param name="Alias">The alias the stand-in fills.</param>
/// <param name="ConceptId">The id every stand-in carries; no stored concept has it.</param>
/// <param name="PeriodType">Whether the alias states a flow (duration) or a balance (instant).</param>
/// <param name="WiderIfrsTag">The IFRS concept the company's line must be anchored under.</param>
/// <param name="NarrowerIfrsTag">The IFRS concept the company's line must be anchored over.</param>
/// <param name="CombinedIfrsTag">The alias's IFRS member that states the wider measure, or null.</param>
/// <param name="ReadsSize">Whether a figure reads as its size, for a line a company may tag with either sign.</param>
/// <param name="Note">What a reader says beside a stand-in.</param>
/// <param name="Marker">The mark a table puts on a stand-in's row, explained by the note.</param>
/// <param name="Basis">The basis a statement prints for a stand-in's line.</param>
/// <param name="Describes">What the marker marks, for a card's footnote ("capital expenditures that ...").</param>
/// <param name="Symbol">The one-letter mark a web table puts on a stand-in's cell.</param>
public sealed record AnchoredStandIn(
    string Alias,
    Guid ConceptId,
    FactPeriodType PeriodType,
    string WiderIfrsTag,
    string NarrowerIfrsTag,
    string CombinedIfrsTag,
    bool ReadsSize,
    string Note,
    string Marker,
    string Basis,
    string Describes,
    string Symbol
)
{
    /// <summary>True when <paramref name="concepts"/> is the alias's own chain.</summary>
    public bool IsFamily(IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts) =>
        FinancialConceptAliases.TryResolve(Alias, out var family)
        && ReferenceEquals(family, concepts);

    /// <summary>True for a figure this definition stands in with.</summary>
    public bool IsStandIn(FinancialFact fact) => fact.FinancialConceptId == ConceptId;

    /// <summary>True when the company's anchored lines give stand-ins; false when a host's source alone does.</summary>
    public bool ReadsAnchors => WiderIfrsTag != null && NarrowerIfrsTag != null;

    /// <summary>
    /// The standard lines whose sum stands in where the company states the balance only by type, or null for a
    /// definition that sums nothing (<see cref="ReportedParts"/>).
    /// </summary>
    public ReportedParts Parts { get; init; }

    /// <summary>
    /// True when the definition sums <see cref="Parts"/>, which needs the anchor tables to rule out a company line.
    /// </summary>
    public bool ReadsParts => Parts != null;

    /// <summary>
    /// The stand-ins a company's anchored lines give: <paramref name="anchored"/> holds each line's consolidated facts
    /// from the report that anchors it. One figure per report and exact period, and a period whose lines state
    /// different figures in one report gives none.
    /// </summary>
    public List<FinancialFact> FromAnchored(IReadOnlyCollection<FinancialFact> anchored) =>
        anchored
            .Where(IsConsolidated)
            .GroupBy(f => (f.DocumentId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Where(g => g.Select(ValueOf).Distinct().Count() == 1)
            .Select(g => Copy(g.OrderByDescending(f => f.FiledDate).First()))
            .Where(f => f.Value > 0m)
            .ToList();

    /// <summary>
    /// The stand-ins a host's own source states: consolidated figures of the definition's period type, each carrying
    /// its fiscal year and period. One figure per issuer and exact period, and a period stated with different figures
    /// gives none.
    /// </summary>
    public List<FinancialFact> FromStated(IReadOnlyCollection<FinancialFact> stated) =>
        stated
            .Where(IsConsolidated)
            .GroupBy(f => (f.EquityIssuerId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Where(g => g.Select(ValueOf).Distinct().Count() == 1)
            .Select(g => Copy(g.OrderByDescending(f => f.FiledDate).First()))
            .Where(f => f.Value > 0m)
            .ToList();

    /// <summary>
    /// The alias's facts with the stand-ins added, and the pick priority that goes with them. The IFRS line that
    /// states the wider measure (<paramref name="combinedConceptIds"/>) keeps every period it held, relabelled as a
    /// stand-in at the chain's last rank, so a period still reads the alias's narrower lines first. The company's own
    /// lines fill only fiscal years no alias line states at all, and after a stated year the next year waits for its
    /// annual figure, so a stand-in quarter never vanishes when a stated annual arrives.
    /// </summary>
    public (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> family,
        IReadOnlyCollection<FinancialFact> anchoredStandIns,
        IReadOnlyDictionary<Guid, int> familyPriority,
        IReadOnlySet<Guid> combinedConceptIds
    )
    {
        var priority = new Dictionary<Guid, int>(familyPriority);
        var combined = family.Where(f => IsCombined(f, combinedConceptIds)).ToList();
        if (combined.Count == 0 && anchoredStandIns.Count == 0)
            return ([.. family], priority);
        var kept = family.Where(f => !IsCombined(f, combinedConceptIds)).ToList();
        var relabelled = combined.Select(Copy).ToList();
        var statedYears = family.Where(IsConsolidated).Select(f => f.FiscalYear).ToHashSet();
        var closedYears = anchoredStandIns.Where(IsAnnual).Select(f => f.FiscalYear).ToHashSet();
        var standIns = anchoredStandIns
            .Where(f =>
                !statedYears.Contains(f.FiscalYear)
                && (!statedYears.Contains(f.FiscalYear - 1) || closedYears.Contains(f.FiscalYear))
            )
            .ToList();
        if (relabelled.Count > 0 || standIns.Count > 0)
            priority[ConceptId] = int.MaxValue;
        return ([.. kept, .. relabelled, .. standIns], priority);
    }

    /// <summary>
    /// A statement's facts as <see cref="Fold"/> reads the issuer's history: the IFRS line that states the wider
    /// measure left out and the stand-ins of <paramref name="fiscalYear"/> added, so a statement shows the figure a
    /// series shows for the same period. <paramref name="folded"/> is the fold of the issuer's consolidated facts. A
    /// balance sheet loaded by its date (<paramref name="balanceSheetDate"/>) takes only the stand-ins of that date:
    /// the statement keeps the facts of its latest date, so a later one would push every stated line out.
    /// </summary>
    public List<FinancialFact> ForStatement(
        IReadOnlyCollection<FinancialFact> statementFacts,
        int fiscalYear,
        IReadOnlyCollection<FinancialFact> folded,
        IReadOnlySet<Guid> combinedConceptIds,
        DateOnly? balanceSheetDate = null
    ) =>
        [
            .. statementFacts.Where(f => !IsCombined(f, combinedConceptIds)),
            .. folded.Where(f =>
                IsStandIn(f)
                && (
                    balanceSheetDate is { } date
                        ? f.PeriodEnd == date && f.PeriodStart == date
                        : f.FiscalYear == fiscalYear
                )
            ),
        ];

    /// <summary>
    /// The period ends where a stand-in in <paramref name="folded"/> is the alias's figure, for a reader that marks
    /// points by period end: a stand-in's end where no stated figure of the alias ends, so a stated cell is never
    /// marked. A quarter derived from a year's stand-ins ends on that year's end.
    /// </summary>
    public HashSet<DateOnly> AnsweredPeriodEnds(IReadOnlyCollection<FinancialFact> folded)
    {
        var statedEnds = folded
            .Where(f => !IsStandIn(f) && IsConsolidated(f))
            .Select(f => f.PeriodEnd)
            .ToHashSet();
        return folded
            .Where(f => IsStandIn(f) && !statedEnds.Contains(f.PeriodEnd))
            .Select(f => f.PeriodEnd)
            .ToHashSet();
    }

    private bool IsCombined(FinancialFact fact, IReadOnlySet<Guid> combinedConceptIds) =>
        combinedConceptIds.Contains(fact.FinancialConceptId) && IsConsolidated(fact);

    private decimal ValueOf(FinancialFact fact) => ReadsSize ? Math.Abs(fact.Value) : fact.Value;

    // A copy keeps EF-tracked facts untouched.
    private FinancialFact Copy(FinancialFact fact)
    {
        var copy = fact.Restamped(fact.FiscalYear, fact.FiscalPeriod);
        copy.FinancialConceptId = ConceptId;
        copy.Value = ValueOf(fact);
        return copy;
    }

    private bool IsConsolidated(FinancialFact fact) =>
        fact.PeriodType == PeriodType
        && fact.DimensionsKey == ""
        && (
            PeriodType != FactPeriodType.Duration
            || Span(fact) is > 0 and <= FiscalPeriodSpanDays.MaxAnnual
        );

    // A balance closes its year at the year's own instant, a flow with a span of a year.
    private bool IsAnnual(FinancialFact fact) =>
        PeriodType == FactPeriodType.Duration
            ? Span(fact) >= FiscalPeriodSpanDays.MinAnnual
            : fact.FiscalPeriod == SecFiscalPeriod.FullYear;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
