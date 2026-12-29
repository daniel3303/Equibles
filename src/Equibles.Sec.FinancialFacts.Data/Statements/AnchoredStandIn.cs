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
/// own source states (<see cref="FromStated"/>). A definition with <see cref="Presented"/> reads a us-gaap tag only
/// where its own filing presents it as the alias's line, and one with no <see cref="Note"/> fills the line unmarked.
/// <see cref="AnchoredStandIns"/> lists the definitions.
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
    /// The line a us-gaap tag must be on its own filing's statement before it stands in, or null
    /// (<see cref="PresentedLine"/>).
    /// </summary>
    public PresentedLine Presented { get; init; }

    /// <summary>True when the definition reads the tags a filing presents as the alias's line.</summary>
    public bool ReadsPresented => Presented != null;

    /// <summary>
    /// The us-gaap tag of the current debt a filer reclassifies as long-term on a date, or null. On a date the filer
    /// tags it, the alias reads the lines its balance sheet presents over those it states only in a note: Chevron's
    /// DebtCurrent (31 December 2025: 10,918M) is the note total before 9,941M moves to long-term debt, which its
    /// balance sheet already counts, while the balance sheet's short-term debt is 977M.
    /// </summary>
    public string ReclassifiedTag { get; init; }

    /// <summary>True when the definition drops the figures a reclassification date's balance sheet omits.</summary>
    public bool DropsReclassified => ReclassifiedTag != null;

    /// <summary>
    /// The balance sheet section that presents the alias's debt, or null for an alias that states none. Set, the
    /// alias's figures below zero leave (<see cref="Negative"/>): a debt balance is never negative, so a filer that tags
    /// its debt with a minus sign (DuPont's long-term debt, 31 December 2019: -15,618M) states nothing a reader can use.
    /// Another figure or a stand-in then reads the date only where it is proven (<see cref="VacatedDebtDate"/>).
    /// </summary>
    public BalanceSheetDebtSection? DebtSection { get; init; }

    /// <summary>True when the alias's figures below zero leave.</summary>
    public bool DropsNegative => DebtSection != null;

    /// <summary>
    /// The definition whose reclassification dates this one pairs with, or null. On a date that definition reads the
    /// balance sheet's short-term line, the debt it reclassifies sits in the balance sheet's non-current line, so this
    /// alias reads that line too (<see cref="UnpresentedOnPairedReclassification"/>): Chevron's LongTermDebt (31
    /// December 2021: 25,676M, never displayed) leaves for the presented 31,113M, which holds the 7,759M reclassified.
    /// </summary>
    public AnchoredStandIn PairedReclassification { get; init; }

    /// <summary>
    /// The us-gaap tags of the finance lease liability, in the order they bound a combined debt line, or null. Where
    /// set, a figure of the alias that is a part of the debt tagged as the whole leaves (<see cref="UnpresentedParts"/>).
    /// </summary>
    public IReadOnlyList<string> FinanceLeaseTags { get; init; }

    /// <summary>True when the definition drops a part of the debt tagged as the whole.</summary>
    public bool DropsUnpresentedParts => FinanceLeaseTags != null;

    /// <summary>
    /// The total, parent's and minorities' lines of the alias's payment, or null. Set, a period reads either its total or
    /// the parent's line of a filing whose parts add up to its total, and the other figures leave
    /// (<see cref="OwnersSplit"/>).
    /// </summary>
    public OwnersSplit Split { get; init; }

    /// <summary>True when the definition drops figures a split settles.</summary>
    public bool DropsSplits => Split != null;

    /// <summary>True when the definition drops any of the alias's stored figures.</summary>
    public bool DropsFigures =>
        DropsReclassified
        || DropsSplits
        || DropsNegative
        || PairedReclassification != null
        || DropsUnpresentedParts;

    /// <summary>
    /// True when every surface marks the definition's figures and says its note; false for a definition that only
    /// fills the alias's own line, unmarked.
    /// </summary>
    public bool IsLabelled => Note != null;

    /// <summary>
    /// A stored fact as a fold drops it; the copy a reader restamps keeps the same key. The key leaves the unit out, so
    /// a figure's other-currency copies under its tag and filing leave with it: Enbridge's 316M EUR beside its 460M CAD
    /// stray (31 December 2023) would otherwise outrank the 80,438M CAD total. It holds the dimensions, so a
    /// consolidated figure that leaves takes no segment's or instrument's row with it. A set that settles each currency
    /// on its own compares keys by <see cref="InItsCurrency"/>.
    /// </summary>
    public readonly record struct FactKey(
        Guid IssuerId,
        Guid ConceptId,
        string AccessionNumber,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        string DimensionsKey
    )
    {
        /// <summary>
        /// Tells the figure's currencies apart; a key with no <see cref="Unit"/> stands for all of them.
        /// </summary>
        public static readonly IEqualityComparer<FactKey> InItsCurrency =
            EqualityComparer<FactKey>.Create(
                (left, right) =>
                    left.Equals(right)
                    && (left.Unit == null || right.Unit == null || left.Unit == right.Unit),
                key => key.GetHashCode()
            );

        /// <summary>The figure's unit, no part of the key's own equality.</summary>
        public string Unit { get; init; }

        public bool Equals(FactKey other) =>
            IssuerId == other.IssuerId
            && ConceptId == other.ConceptId
            && AccessionNumber == other.AccessionNumber
            && PeriodStart == other.PeriodStart
            && PeriodEnd == other.PeriodEnd
            && DimensionsKey == other.DimensionsKey;

        public override int GetHashCode() =>
            HashCode.Combine(
                IssuerId,
                ConceptId,
                AccessionNumber,
                PeriodStart,
                PeriodEnd,
                DimensionsKey
            );

        public static FactKey Of(FinancialFact fact) =>
            new(
                fact.EquityIssuerId,
                fact.FinancialConceptId,
                fact.AccessionNumber,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.DimensionsKey
            )
            {
                Unit = fact.Unit,
            };
    }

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
    /// The alias's facts that leave on a reclassification date (<see cref="ReclassifiedTag"/>):
    /// <paramref name="facts"/> holds the alias's figures of the dates the filer tags a reclassified amount,
    /// <paramref name="presents"/> says whether a figure's own filing presents it on its balance sheet, or null where
    /// no balance sheet of the filing was read, and <paramref name="reclassified"/> holds the amounts the filer tags
    /// for each date. The figures their filings do not present leave only on a date where one of them is a presented
    /// figure plus a reclassified amount, the gross before the reclassification; any other date keeps every figure,
    /// so a note total the face splits into several lines, or a date no balance sheet presents, never moves. With
    /// <paramref name="readsLaterFilings"/> the proof also settles that date's figures of older filings whose balance
    /// sheet was not read, unless the later sheet shows the same line: Chevron's 2018 10-K states 15,626M
    /// (31 December 2018), and its 2019 10-K's comparative column 5,726M.
    /// </summary>
    public static HashSet<FactKey> UnpresentedOnReclassification(
        IEnumerable<FinancialFact> facts,
        Func<FinancialFact, bool?> presents,
        ILookup<(Guid EquityIssuerId, DateOnly PeriodEnd), decimal> reclassified,
        bool readsLaterFilings = false
    )
    {
        var dropped = new HashSet<FactKey>();
        foreach (var date in facts.GroupBy(f => (f.EquityIssuerId, f.PeriodEnd)))
        {
            var shown = date.Where(f => presents(f) == true).ToList();
            var unshown = date.Where(f => presents(f) == false).ToList();
            var amounts = reclassified[date.Key].ToList();
            if (
                !unshown.Any(fact =>
                    shown.Any(net => amounts.Any(amount => IsSum(fact.Value, net.Value, amount)))
                )
            )
                continue;
            dropped.UnionWith(unshown.Select(FactKey.Of));
            if (readsLaterFilings)
                dropped.UnionWith(
                    date.Where(f =>
                            presents(f) == null
                            && shown.Any(s => s.FiledDate > f.FiledDate && s.Unit == f.Unit)
                            && !shown.Any(s =>
                                s.FinancialConceptId == f.FinancialConceptId && s.Value == f.Value
                            )
                        )
                        .Select(FactKey.Of)
                );
        }
        return dropped;
    }

    /// <summary>The consolidated balances of <paramref name="facts"/> below zero (<see cref="DropsNegative"/>).</summary>
    public static HashSet<FactKey> Negative(IEnumerable<FinancialFact> facts) =>
        facts
            .Where(f =>
                f.DimensionsKey == "" && f.PeriodType == FactPeriodType.Instant && f.Value < 0m
            )
            .Select(FactKey.Of)
            .ToHashSet();

    /// <summary>
    /// The alias's figures that leave on a date its <see cref="PairedReclassification"/> reads the balance sheet's
    /// short-term line: of <paramref name="dates"/> (issuer, date and unit), those their filing does not present
    /// (<paramref name="presents"/>) while its balance sheet presents one debt line of the alias's section on the date
    /// (<paramref name="lineOf"/>), which then reads the date. A figure whose filing's balance sheet presents several
    /// debt lines stays, and so does one whose balance sheet was not read, unless <paramref name="laterLineOf"/> gives
    /// a later filing's line and it states another amount (Chevron, 31 December 2018: 23,730M beside 28,733M).
    /// </summary>
    public static HashSet<FactKey> UnpresentedOnPairedReclassification(
        IEnumerable<FinancialFact> facts,
        Func<FinancialFact, bool?> presents,
        Func<FinancialFact, PresentedDebtLine> lineOf,
        IReadOnlySet<(Guid EquityIssuerId, DateOnly PeriodEnd, string Unit)> dates,
        Func<FinancialFact, PresentedDebtLine> laterLineOf = null
    ) =>
        facts
            .Where(f =>
                dates.Contains((f.EquityIssuerId, f.PeriodEnd, f.Unit))
                && presents(f) switch
                {
                    true => false,
                    false => lineOf(f) != null,
                    null => laterLineOf?.Invoke(f) is { } later && later.Value != f.Value,
                }
            )
            .Select(FactKey.Of)
            .ToHashSet();

    /// <summary>
    /// The alias's figures that are a part of the debt tagged as the whole: their filing does not present them
    /// (<paramref name="presents"/>), and its balance sheet's one debt line in the alias's section on their date
    /// (<paramref name="lineOf"/>), less the finance leases it includes (<paramref name="financeLeasesOf"/>), holds
    /// more than twice the figure, and more than the figure and those leases by over the statement's rounding.
    /// Marriott tags the "Other" row of its debt schedule as LongTermDebt (31 December 2025: 23M) beside a balance
    /// sheet line of 14,995M. A combined line judges nothing without a lease figure, since a line of leases alone holds
    /// no borrowing (Saia states no debt in its lease-only years), so a figure of zero leaves only beside borrowing
    /// beyond the leases. United Airlines' 17,170M (FY2025) stays at 85% of its line, which holds other financing, and
    /// so does a figure whose line adds only finance and operating leases to it (<paramref name="operatingLeasesOf"/>):
    /// Seneca Foods' 28.558M (3 July 2021) is its 4.0M of maturities, 7.716M and 16.842M.
    /// </summary>
    public static HashSet<FactKey> UnpresentedParts(
        IEnumerable<FinancialFact> facts,
        Func<FinancialFact, bool?> presents,
        Func<FinancialFact, PresentedDebtLine> lineOf,
        Func<FinancialFact, decimal?> financeLeasesOf,
        Func<FinancialFact, IEnumerable<decimal>> operatingLeasesOf
    )
    {
        var dropped = new HashSet<FactKey>();
        foreach (var fact in facts.Where(f => f.Value >= 0m && presents(f) == false))
        {
            var line = lineOf(fact);
            var leases =
                line is not { Value: > 0m } ? null
                : line.IncludesFinanceLeases ? financeLeasesOf(fact)
                : 0m;
            if (
                leases is { } lease
                && line.Value - (fact.Value + lease) > line.Precision
                && fact.Value < (line.Value - lease) * PartShare
                && !operatingLeasesOf(fact)
                    .Any(operating =>
                        Math.Abs(line.Value - (fact.Value + lease + operating)) <= line.Precision
                    )
            )
                dropped.Add(FactKey.Of(fact));
        }
        return dropped;
    }

    // The share of the line's borrowing below which a figure the balance sheet does not present is a part of it, not
    // the whole: wide of United Airlines' 85%, whose combined line holds other financing beside its debt.
    private const decimal PartShare = 0.5m;

    /// <summary>
    /// The figures that re-report one of <paramref name="parts"/> (its issuer, tag, date, unit and value) in another
    /// filing whose balance sheet does not present them (<paramref name="presents"/> false or unread): a part is a
    /// part in every filing that states it. Carriage Services' 2025 10-K states its 5.6M of acquisition debt under
    /// LongTermDebtNoncurrent beside three debt lines; its 2026 10-Qs present the same date's 528.3M on one line.
    /// </summary>
    public static HashSet<FactKey> CopiesOf(
        IEnumerable<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> parts,
        Func<FinancialFact, bool?> presents
    )
    {
        var figures = parts
            .Select(f => (f.EquityIssuerId, f.FinancialConceptId, f.PeriodEnd, f.Unit, f.Value))
            .ToHashSet();
        return facts
            .Where(f =>
                figures.Contains(
                    (f.EquityIssuerId, f.FinancialConceptId, f.PeriodEnd, f.Unit, f.Value)
                )
                && presents(f) != true
            )
            .Select(FactKey.Of)
            .ToHashSet();
    }

    // Each figure is rounded to its filing's scale, so the gross may miss the sum by that rounding; half a percent
    // absorbs it and still refuses a different total. The gross must also exceed the net by more than that: Brunswick's
    // 0.2M refinanced is within it of a current debt of 89.8M that reclassifies nothing (1 April 2023).
    private static bool IsSum(decimal gross, decimal net, decimal amount)
    {
        var tolerance = Math.Abs(gross) / 200m;
        return gross - net > tolerance && Math.Abs(gross - (net + amount)) <= tolerance;
    }

    /// <summary>
    /// The stand-ins the presented lines give: <paramref name="presented"/> holds the consolidated facts of the tags
    /// each filing presents as the alias's line. One figure per filing and exact period, and a period whose tags
    /// state different figures in one filing gives none.
    /// </summary>
    public List<FinancialFact> FromPresented(IReadOnlyCollection<FinancialFact> presented) =>
        presented
            .Where(IsConsolidated)
            .GroupBy(f => (f.EquityIssuerId, f.AccessionNumber, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Where(g => g.Select(ValueOf).Distinct().Count() == 1)
            .Select(g => Copy(g.First()))
            .Where(f => f.Value > 0m)
            .ToList();

    /// <summary>
    /// The alias's facts with the stand-ins added, and the pick priority that goes with them. The IFRS line that
    /// states the wider measure (<paramref name="combinedConceptIds"/>) keeps every period it held, relabelled as a
    /// stand-in at the chain's last rank, so a period still reads the alias's narrower lines first. The company's own
    /// lines fill only fiscal years no alias line states at all, and after a stated year the next year waits for its
    /// annual figure, so a stand-in quarter never vanishes when a stated annual arrives. A presented line or a
    /// reclassification date folds by period instead (<see cref="FoldByPeriod"/>).
    /// </summary>
    public (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> family,
        IReadOnlyCollection<FinancialFact> anchoredStandIns,
        IReadOnlyDictionary<Guid, int> familyPriority,
        IReadOnlySet<Guid> combinedConceptIds,
        IReadOnlySet<FactKey> dropped = null
    )
    {
        if (ReadsPresented || DropsFigures)
            return FoldByPeriod(family, anchoredStandIns, familyPriority, dropped);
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

    // The facts a filing does not present on a reclassification date leave first. A presented line then fills only a
    // period no figure of the alias ends on or is stamped for, so a stated figure never moves: a bucket's pick reads
    // its latest period end, and a stand-in ending later in a stated bucket would replace the stated figure.
    private (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) FoldByPeriod(
        IReadOnlyCollection<FinancialFact> family,
        IReadOnlyCollection<FinancialFact> standIns,
        IReadOnlyDictionary<Guid, int> familyPriority,
        IReadOnlySet<FactKey> dropped
    )
    {
        var priority = new Dictionary<Guid, int>(familyPriority);
        List<FinancialFact> kept = dropped is { Count: > 0 }
            ? family.Where(f => !dropped.Contains(FactKey.Of(f))).ToList()
            : [.. family];
        var stated = kept.Where(IsConsolidated).ToList();
        var statedEnds = stated.Select(f => f.PeriodEnd).ToHashSet();
        var statedPeriods = stated.Select(f => (f.FiscalYear, f.FiscalPeriod)).ToHashSet();
        var added = standIns
            .Where(f =>
                !statedEnds.Contains(f.PeriodEnd)
                && (
                    PeriodType == FactPeriodType.Instant
                    || !statedPeriods.Contains((f.FiscalYear, f.FiscalPeriod))
                )
            )
            .ToList();
        if (added.Count > 0)
            priority[ConceptId] = int.MaxValue;
        return ([.. kept, .. added], priority);
    }

    /// <summary>
    /// A statement's facts as <see cref="Fold"/> reads the issuer's history: the IFRS line that states the wider
    /// measure left out and the stand-ins of <paramref name="fiscalYear"/> added, so a statement shows the figure a
    /// series shows for the same period. <paramref name="folded"/> is the fold of the issuer's consolidated facts. A
    /// balance sheet loaded by its date (<paramref name="balanceSheetDate"/>) takes only the stand-ins of that date:
    /// the statement keeps the facts of its latest date, so a later one would push every stated line out. The facts
    /// the fold drops (<paramref name="dropped"/>) leave the statement too, and on a date they leave empty so do the
    /// dimensional facts of the alias (<paramref name="familyConceptIds"/>): one segment's or instrument's debt must
    /// never stand in for a total that was refused.
    /// </summary>
    public List<FinancialFact> ForStatement(
        IReadOnlyCollection<FinancialFact> statementFacts,
        int fiscalYear,
        IReadOnlyCollection<FinancialFact> folded,
        IReadOnlySet<Guid> combinedConceptIds,
        DateOnly? balanceSheetDate = null,
        IReadOnlySet<FactKey> dropped = null,
        IReadOnlySet<Guid> familyConceptIds = null
    )
    {
        var emptied = (dropped ?? new HashSet<FactKey>()).Select(key => key.PeriodEnd).ToHashSet();
        emptied.ExceptWith(folded.Where(IsConsolidated).Select(f => f.PeriodEnd));
        return
        [
            .. statementFacts.Where(f =>
                !IsCombined(f, combinedConceptIds)
                && (dropped == null || !dropped.Contains(FactKey.Of(f)))
                && !(
                    f.DimensionsKey != ""
                    && emptied.Contains(f.PeriodEnd)
                    && familyConceptIds?.Contains(f.FinancialConceptId) == true
                )
            ),
            .. folded.Where(f =>
                IsStandIn(f)
                && (
                    balanceSheetDate is { } date
                        ? f.PeriodEnd == date && f.PeriodStart == date
                        : f.FiscalYear == fiscalYear
                )
            ),
        ];
    }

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
