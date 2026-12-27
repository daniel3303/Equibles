using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A period's depreciation and amortization is one figure, and a filer can tag it under several
/// concepts at once: the total beside a slice of it (McDonald's FY2025: 2,199M under
/// <c>DepreciationAndAmortization</c>, 457M under <c>DepreciationDepletionAndAmortization</c>;
/// Ero Copper FY2025: 115.71M under <c>AdjustmentsForDepreciationAndAmortisationExpense</c>, 1.54M
/// under <c>DepreciationAndAmortisationExpense</c>), or beside the same charge with the other sign
/// (AES FY2025: 1,457M against -1,457M; Sabesp FY2025: 2,208.76M against -2,208.76M). Those
/// concepts name one measure, so in a fiscal year where two state a figure the larger is the total
/// and the smaller a slice. <c>DepreciationAmortizationAndAccretionNet</c> is that charge plus
/// accretion: a total below it is expected and stands (Entergy FY2025: 2,305.6M under 2,537.1M),
/// while an accretion-net figure below a total is a slice too. A slice is left out of every period
/// inside its fiscal year, so a year never reads one concept and its quarters another. A filer that
/// tags no total gets the sum of its reported depreciation and amortization of intangible assets
/// (Microsoft FY2026: 34,300M plus 4,700M), and an IFRS filer the sum of its depreciation and
/// amortisation from one pair of the same kind — both as cash-flow add-backs or both as expense
/// lines, never one of each; a part alone is never the total. An IFRS filer that tags neither a
/// total nor both parts gets its depreciation, amortisation and impairment line, labelled as
/// including impairment (Wolters Kluwer FY2025: 477M, its only such charge). An IFRS filer that
/// states the charge only in its own lines gets their sum (<see cref="ReportedDepreciationParts"/>;
/// Zalaris FY2025: 70.28M in three lines), labelled as including impairment when it may (Legrand
/// FY2025: 409.1M). A US GAAP filer whose cash-flow statement adds the two back in two lines reads
/// those (<see cref="PresentedDepreciationParts"/>), ahead of smaller figures in its notes.
/// </summary>
public static class DepreciationTotal
{
    public const string Alias = "depreciation-and-amortization";

    /// <summary>What a reader says beside a figure that <see cref="IsSum"/>.</summary>
    public const string SumNote =
        "Depreciation & amortization is the sum of the depreciation and amortization the filer "
        + "reports in parts where it tags no total.";

    /// <summary>The mark a table puts on a row that <see cref="IsSum"/>, explained by the note.</summary>
    public const string SumMarker = "(sum)";

    /// <summary>What a reader says beside a figure that <see cref="IsImpairmentInclusive"/>.</summary>
    public const string ImpairmentNote =
        "Depreciation & amortization includes impairment losses, net of reversals, where the filer "
        + "tags no charge without them.";

    /// <summary>The mark a table puts on a row that <see cref="IsImpairmentInclusive"/>.</summary>
    public const string ImpairmentMarker = "(incl. impairment)";

    /// <summary>What a reader says beside a figure that is both a sum and includes impairment.</summary>
    public const string ImpairmentSumNote = SumNote + " " + ImpairmentNote;

    /// <summary>The mark a table puts on a row that is both a sum and includes impairment.</summary>
    public const string ImpairmentSumMarker = "(sum, incl. impairment)";

    /// <summary>
    /// The concept id every summed fact carries. No stored concept has it, so a sum never collides
    /// with a part's own facts and its derived quarters subtract like any one concept.
    /// </summary>
    public static readonly Guid ConceptId = new("7d3c9a52-1e4b-4f68-b0a7-5c8e2d6f9b14");

    /// <summary>The concept id every impairment-inclusive stand-in carries, for the same reason.</summary>
    public static readonly Guid ImpairmentInclusiveConceptId = new(
        "3f6b1d84-9a2c-4e57-8d10-b4c7e9a5f263"
    );

    /// <summary>
    /// The concept id of a sum of reported parts that includes impairment
    /// (<see cref="ReportedDepreciationParts"/>): both <see cref="IsSum"/> and
    /// <see cref="IsImpairmentInclusive"/>, so it stays out of every measure that excludes impairment.
    /// </summary>
    public static readonly Guid ImpairmentInclusiveSumConceptId = new(
        "c51e7a39-6d24-4b8f-9e03-2a7f4b1d8c56"
    );

    /// <summary>Every stand-in concept id, the plain sum's first, as a line looks them up.</summary>
    public static IReadOnlyList<Guid> StandInConceptIds { get; } =
    [ConceptId, ImpairmentInclusiveConceptId, ImpairmentInclusiveSumConceptId];

    private enum Kind
    {
        DepletionTotal,
        PlainTotal,
        AccretionTotal,
        IfrsExpenseTotal,
        IfrsAddBackTotal,
        Depreciation,
        Amortization,
        WithImpairment,
    }

    private enum PartGroup
    {
        UsGaap,
        IfrsAddBack,
        IfrsExpense,
    }

    private static readonly Dictionary<string, Kind> KindByTag = new(StringComparer.Ordinal)
    {
        ["DepreciationDepletionAndAmortization"] = Kind.DepletionTotal,
        ["DepreciationAndAmortization"] = Kind.PlainTotal,
        ["DepreciationAmortizationAndAccretionNet"] = Kind.AccretionTotal,
        ["Depreciation"] = Kind.Depreciation,
        ["AmortizationOfIntangibleAssets"] = Kind.Amortization,
    };

    private static readonly Dictionary<string, Kind> IfrsTotalByTag = new(StringComparer.Ordinal)
    {
        ["DepreciationAndAmortisationExpense"] = Kind.IfrsExpenseTotal,
        ["AdjustmentsForDepreciationAndAmortisationExpense"] = Kind.IfrsAddBackTotal,
    };

    // The IFRS parts, each a cash-flow add-back or an expense line; a sum only pairs like with like.
    private static readonly (string Tag, Kind Kind, bool AddBack)[] IfrsParts =
    [
        ("AdjustmentsForDepreciationExpense", Kind.Depreciation, true),
        ("DepreciationExpense", Kind.Depreciation, false),
        ("AdjustmentsForAmortisationExpense", Kind.Amortization, true),
        ("AdjustmentsForAmortizationExpense", Kind.Amortization, true),
        ("AmortisationExpense", Kind.Amortization, false),
        ("AmortizationExpense", Kind.Amortization, false),
    ];

    // The statement line before the cash-flow add-back, as the alias ranks its own IFRS members.
    private static readonly string[] ImpairmentTags =
    [
        "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
        "AdjustmentsForDepreciationAndAmortisationExpenseAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
    ];

    /// <summary>The depreciation parts a sum adds, US GAAP first.</summary>
    public static IReadOnlyList<FinancialConceptAliases.ConceptRef> DepreciationPartRefs { get; } =
    [
        new(FactTaxonomy.UsGaap, "Depreciation"),
        .. IfrsParts
            .Where(part => part.Kind == Kind.Depreciation)
            .Select(part => new FinancialConceptAliases.ConceptRef(
                FactTaxonomy.IfrsFull,
                part.Tag
            )),
    ];

    /// <summary>The amortization parts a sum adds, US GAAP first.</summary>
    public static IReadOnlyList<FinancialConceptAliases.ConceptRef> AmortizationPartRefs { get; } =
    [
        new(FactTaxonomy.UsGaap, "AmortizationOfIntangibleAssets"),
        .. IfrsParts
            .Where(part => part.Kind == Kind.Amortization)
            .Select(part => new FinancialConceptAliases.ConceptRef(
                FactTaxonomy.IfrsFull,
                part.Tag
            )),
    ];

    /// <summary>
    /// Every part the sum adds, depreciation first: a reader that asks whether a filing states both
    /// reads these (<see cref="StatesBothParts"/>), never the lines that include impairment.
    /// </summary>
    public static IReadOnlyList<FinancialConceptAliases.ConceptRef> SumPartRefs { get; } =
    [.. DepreciationPartRefs, .. AmortizationPartRefs];

    private static readonly (
        IReadOnlyList<FinancialConceptAliases.ConceptRef> Depreciation,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> Amortization
    )[] PartGroups =
    [
        (
            [new(FactTaxonomy.UsGaap, "Depreciation")],
            [new(FactTaxonomy.UsGaap, "AmortizationOfIntangibleAssets")]
        ),
        (
            [
                .. IfrsParts
                    .Where(part => part.Kind == Kind.Depreciation && part.AddBack)
                    .Select(part => new FinancialConceptAliases.ConceptRef(
                        FactTaxonomy.IfrsFull,
                        part.Tag
                    )),
            ],
            [
                .. IfrsParts
                    .Where(part => part.Kind == Kind.Amortization && part.AddBack)
                    .Select(part => new FinancialConceptAliases.ConceptRef(
                        FactTaxonomy.IfrsFull,
                        part.Tag
                    )),
            ]
        ),
        (
            [
                .. IfrsParts
                    .Where(part => part.Kind == Kind.Depreciation && !part.AddBack)
                    .Select(part => new FinancialConceptAliases.ConceptRef(
                        FactTaxonomy.IfrsFull,
                        part.Tag
                    )),
            ],
            [
                .. IfrsParts
                    .Where(part => part.Kind == Kind.Amortization && !part.AddBack)
                    .Select(part => new FinancialConceptAliases.ConceptRef(
                        FactTaxonomy.IfrsFull,
                        part.Tag
                    )),
            ]
        ),
    ];

    /// <summary>
    /// True when <paramref name="states"/> holds a depreciation part and an amortization part of
    /// the same kind (both US GAAP, both IFRS add-backs, or both IFRS expense lines).
    /// </summary>
    public static bool StatesBothParts(Func<FinancialConceptAliases.ConceptRef, bool> states) =>
        PartGroups.Any(group => group.Depreciation.Any(states) && group.Amortization.Any(states));

    /// <summary>The IFRS lines that include impairment, the statement line first.</summary>
    public static IReadOnlyList<FinancialConceptAliases.ConceptRef> ImpairmentPartRefs { get; } =
    [
        .. ImpairmentTags.Select(tag => new FinancialConceptAliases.ConceptRef(
            FactTaxonomy.IfrsFull,
            tag
        )),
    ];

    /// <summary>
    /// What a stand-in is built from: the two parts summed for a filer without a total, then the
    /// IFRS lines that include impairment. They are not members of the alias, so a reader that
    /// folds nothing never shows depreciation alone, or a charge with impairment, as the whole
    /// charge; a caller loads them beside the alias's own concepts.
    /// </summary>
    public static IReadOnlyList<FinancialConceptAliases.ConceptRef> PartRefs { get; } =
    [.. SumPartRefs, .. ImpairmentPartRefs];

    /// <summary>
    /// The ingested concepts the fold tells apart. Several ids can share one role: a respelled
    /// concept is separate rows, and a caller that resolves them passes each under its tag.
    /// </summary>
    public sealed class Concepts
    {
        private readonly Dictionary<Guid, Kind> _kinds = [];
        private readonly Dictionary<Guid, int> _impairmentRank = [];
        private readonly Dictionary<Guid, PartGroup> _partGroup = [];
        private readonly Dictionary<Guid, int> _partRank = [];

        public Concepts(IEnumerable<(Guid Id, FactTaxonomy Taxonomy, string Tag)> concepts)
        {
            foreach (var (id, taxonomy, tag) in concepts)
            {
                if (taxonomy == FactTaxonomy.UsGaap && KindByTag.TryGetValue(tag, out var kind))
                {
                    if (_kinds.TryAdd(id, kind) && kind is Kind.Depreciation or Kind.Amortization)
                    {
                        _partGroup[id] = PartGroup.UsGaap;
                    }
                }
                if (
                    taxonomy == FactTaxonomy.IfrsFull
                    && IfrsTotalByTag.TryGetValue(tag, out var ifrsTotal)
                )
                {
                    _kinds.TryAdd(id, ifrsTotal);
                }
                var part = Array.FindIndex(IfrsParts, part => part.Tag == tag);
                if (
                    taxonomy == FactTaxonomy.IfrsFull
                    && part >= 0
                    && _kinds.TryAdd(id, IfrsParts[part].Kind)
                )
                {
                    _partRank[id] = part;
                    _partGroup[id] = IfrsParts[part].AddBack
                        ? PartGroup.IfrsAddBack
                        : PartGroup.IfrsExpense;
                }
                var rank = Array.IndexOf(ImpairmentTags, tag);
                if (
                    taxonomy == FactTaxonomy.IfrsFull
                    && rank >= 0
                    && _kinds.TryAdd(id, Kind.WithImpairment)
                )
                {
                    _impairmentRank[id] = rank;
                }
            }
        }

        public Concepts(
            IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
        )
            : this(conceptIdByKey.Select(pair => (pair.Value, pair.Key.Taxonomy, pair.Key.Tag))) { }

        /// <summary>True for a concept of <see cref="PartRefs"/>.</summary>
        public bool IsPart(Guid conceptId) =>
            _kinds.TryGetValue(conceptId, out var kind)
            && kind is Kind.Depreciation or Kind.Amortization or Kind.WithImpairment;

        internal int? ImpairmentRankOf(Guid conceptId) =>
            _impairmentRank.TryGetValue(conceptId, out var rank) ? rank : null;

        internal bool IsDepreciation(Guid conceptId) =>
            _kinds.TryGetValue(conceptId, out var kind) && kind == Kind.Depreciation;

        internal bool IsAmortization(Guid conceptId) =>
            _kinds.TryGetValue(conceptId, out var kind) && kind == Kind.Amortization;

        // Pairing stays within one kind: US GAAP parts, IFRS cash-flow add-backs, or IFRS expense lines.
        internal int? PartGroupOf(Guid conceptId) =>
            _partGroup.TryGetValue(conceptId, out var group) ? (int)group : null;

        internal int PartRankOf(Guid conceptId) => _partRank.GetValueOrDefault(conceptId);

        internal int? TotalOf(Guid conceptId) =>
            _kinds.TryGetValue(conceptId, out var kind)
            && kind
                is Kind.DepletionTotal
                    or Kind.PlainTotal
                    or Kind.AccretionTotal
                    or Kind.IfrsExpenseTotal
                    or Kind.IfrsAddBackTotal
                ? (int)kind
                : null;
    }

    /// <summary>
    /// True when <paramref name="concepts"/> is the depreciation-and-amortization alias (or one of
    /// its synonyms, which resolve to the same list). A statement line built on the alias's own
    /// list is the family under any line name.
    /// </summary>
    public static bool IsFamily(IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts) =>
        FinancialConceptAliases.TryResolve(Alias, out var family)
        && ReferenceEquals(family, concepts);

    /// <summary>True for a figure this class summed from reported parts.</summary>
    public static bool IsSum(FinancialFact fact) =>
        fact.FinancialConceptId == ConceptId
        || fact.FinancialConceptId == ImpairmentInclusiveSumConceptId;

    /// <summary>True for a figure that includes impairment: a line that does, or a sum that may.</summary>
    public static bool IsImpairmentInclusive(FinancialFact fact) =>
        fact.FinancialConceptId == ImpairmentInclusiveConceptId
        || fact.FinancialConceptId == ImpairmentInclusiveSumConceptId;

    /// <summary>True for any stand-in: a figure no concept of the alias states.</summary>
    public static bool IsStandIn(FinancialFact fact) => IsSum(fact) || IsImpairmentInclusive(fact);

    /// <summary>The note a reader says beside a stand-in, or null for a stated figure.</summary>
    public static string NoteFor(FinancialFact fact) =>
        IsSum(fact) && IsImpairmentInclusive(fact) ? ImpairmentSumNote
        : IsSum(fact) ? SumNote
        : IsImpairmentInclusive(fact) ? ImpairmentNote
        : null;

    /// <summary>The mark a table puts on a stand-in's row, or null for a stated figure.</summary>
    public static string MarkerFor(FinancialFact fact) =>
        IsSum(fact) && IsImpairmentInclusive(fact) ? ImpairmentSumMarker
        : IsSum(fact) ? SumMarker
        : IsImpairmentInclusive(fact) ? ImpairmentMarker
        : null;

    /// <summary>
    /// The alias's facts without the slices, plus the sum of the two parts in every fiscal year the
    /// alias states nothing, and the pick priority that goes with them. A sum pairs the parts one
    /// filing states for one exact period and ranks after every concept of the alias. A fiscal year
    /// with neither a stated figure nor a sum reads the line that includes impairment. Each fiscal
    /// year keeps one measure, and a stand-in period never gives way to a total filed later.
    /// <paramref name="parts"/> holds the facts of <see cref="PartRefs"/>. A fiscal year with none of
    /// those reads the sum of the filer's own lines, <paramref name="reportedSums"/>
    /// (<see cref="ReportedDepreciationParts.Sums"/>), which may hold the sums the filer's cash-flow
    /// statements present (<see cref="PresentedDepreciationParts.Sums"/>): those take a fiscal year from
    /// totals that only repeat one of the two lines, and from part sums that differ, but only a year
    /// whose every year-to-date figure they replace, so no period loses its figure.
    /// </summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> family,
        IReadOnlyCollection<FinancialFact> parts,
        Concepts concepts,
        IReadOnlyDictionary<Guid, int> familyPriority,
        IReadOnlyCollection<FinancialFact> reportedSums = null
    )
    {
        var priority = new Dictionary<Guid, int>(familyPriority);
        var presented = (reportedSums ?? [])
            .Where(f => f.FinancialConceptId == PresentedDepreciationParts.ConceptId)
            .Select(AsSum)
            .ToList();
        reportedSums = (reportedSums ?? [])
            .Where(f => f.FinancialConceptId != PresentedDepreciationParts.ConceptId)
            .ToList();
        var kept = WithoutSlices(family, concepts);
        var repeatedYears = YearsRepeatingParts(kept, presented);
        kept = kept.Where(f => !IsConsolidatedDuration(f) || !repeatedYears.Contains(f.FiscalYear))
            .ToList();
        var statedYears = kept.Where(IsConsolidatedDuration).Select(f => f.FiscalYear).ToHashSet();
        var allSums = WithPresented(Sums(parts, concepts), presented, repeatedYears);
        var summedYears = allSums.Select(f => f.FiscalYear).ToHashSet();
        var tagged = allSums
            .Concat(WithImpairment(parts, concepts).Where(f => !summedYears.Contains(f.FiscalYear)))
            .ToList();
        var taggedYears = tagged.Select(f => f.FiscalYear).ToHashSet();
        var allStandIns = tagged
            .Concat(reportedSums.Where(f => !taggedYears.Contains(f.FiscalYear)))
            .ToList();
        // After a year the alias states, the next year's quarters wait for its annual report: a
        // filer that tags its total only there would show stand-in quarters that vanish when the
        // total arrives.
        var closedYears = allStandIns
            .Where(f => Span(f) >= FiscalPeriodSpanDays.MinAnnual)
            .Select(f => f.FiscalYear)
            .ToHashSet();
        var standIns = allStandIns
            .Where(f =>
                !statedYears.Contains(f.FiscalYear)
                && (!statedYears.Contains(f.FiscalYear - 1) || closedYears.Contains(f.FiscalYear))
            )
            .ToList();
        if (standIns.Count == 0)
            return (kept, priority);

        foreach (var id in standIns.Select(f => f.FinancialConceptId).Distinct())
            priority[id] = int.MaxValue;
        return ([.. kept, .. standIns], priority);
    }

    /// <summary>
    /// A statement's facts as <see cref="Fold"/> reads the issuer's history: the alias's slices left
    /// out and the sums of <paramref name="fiscalYear"/> added, so a statement shows the figure a
    /// series shows for the same period. <paramref name="folded"/> is the fold of the issuer's
    /// consolidated facts across every year; dimensional facts pass through untouched.
    /// </summary>
    public static List<FinancialFact> ForStatement(
        IReadOnlyCollection<FinancialFact> statementFacts,
        int fiscalYear,
        IReadOnlyCollection<FinancialFact> folded,
        Concepts concepts
    )
    {
        var keptIds = folded.Where(f => !IsStandIn(f)).Select(f => f.Id).ToHashSet();
        return
        [
            .. statementFacts.Where(f =>
                concepts.TotalOf(f.FinancialConceptId) == null
                || f.DimensionsKey != ""
                || keptIds.Contains(f.Id)
            ),
            .. folded.Where(f => IsStandIn(f) && f.FiscalYear == fiscalYear),
        ];
    }

    // The fiscal years whose stated totals only repeat one line of the charge: a stated total beside a presented sum of
    // its period is one of the sum's two lines, as PresentedDepreciationParts.Sums gives none where a filing states a
    // true total. Every total of such a year leaves, a quarter's included, but only where the sums cover the year's
    // year-to-date totals and are not themselves held back for the annual report after a stated year (Fold).
    private static HashSet<int> YearsRepeatingParts(
        IReadOnlyCollection<FinancialFact> stated,
        IReadOnlyCollection<FinancialFact> presented
    )
    {
        var repeated = new HashSet<int>();
        if (presented.Count == 0)
            return repeated;
        var statedByYear = stated.Where(IsConsolidatedDuration).ToLookup(f => f.FiscalYear);
        var presentedByYear = presented.ToLookup(f => f.FiscalYear);
        foreach (var year in statedByYear.Select(g => g.Key).Order())
        {
            var sums = presentedByYear[year].ToList();
            var isOpenAfterStatedYear =
                statedByYear.Contains(year - 1)
                && !repeated.Contains(year - 1)
                && sums.All(f => Span(f) < FiscalPeriodSpanDays.MinAnnual);
            if (!isOpenAfterStatedYear && Covers(sums, [.. statedByYear[year]]))
                repeated.Add(year);
        }
        return repeated;
    }

    // The part sums with the presented ones. A fiscal year reads the presented ones alone where they cover all its
    // year-to-date part sums and differ from one or add a period, so a year keeps one measure. Where they replace its
    // stated totals it reads them first, and the part sums in the periods they lack.
    private static List<FinancialFact> WithPresented(
        List<FinancialFact> partSums,
        IReadOnlyCollection<FinancialFact> presented,
        IReadOnlySet<int> repeatedYears
    )
    {
        var partSumsByYear = partSums.ToLookup(f => f.FiscalYear);
        var replacedYears = presented
            .GroupBy(f => f.FiscalYear)
            .Where(year =>
            {
                var own = partSumsByYear[year.Key].ToList();
                return Covers([.. year], own) && !year.All(sum => IsHeldBy(own, sum));
            })
            .Select(year => year.Key)
            .ToHashSet();
        var presentedPeriods = presented.Select(ExactPeriodOf).ToHashSet();
        return
        [
            .. partSums.Where(f =>
                !replacedYears.Contains(f.FiscalYear)
                && !(
                    repeatedYears.Contains(f.FiscalYear)
                    && presentedPeriods.Contains(ExactPeriodOf(f))
                )
            ),
            .. presented.Where(f =>
                replacedYears.Contains(f.FiscalYear) || repeatedYears.Contains(f.FiscalYear)
            ),
        ];
    }

    // A filer can stamp a quarter's parts with its whole year (FIX's first 2026 10-Q does), so every part sum of the
    // period must agree, not one of them.
    private static bool IsHeldBy(IReadOnlyCollection<FinancialFact> partSums, FinancialFact sum)
    {
        var same = partSums.Where(part => ExactPeriodOf(part) == ExactPeriodOf(sum)).ToList();
        return same.Count > 0
            && same.All(part => PresentedDepreciationParts.IsSameFigure(sum.Value, part.Value));
    }

    // True when the sums hold every annual figure of one fiscal year and every one that runs from the start of its
    // longest period, the year-to-date figures; a single quarter's inside it then derives from them.
    private static bool Covers(
        IReadOnlyCollection<FinancialFact> sums,
        IReadOnlyCollection<FinancialFact> figures
    )
    {
        if (figures.Count == 0)
            return true;
        var covered = sums.Select(ExactPeriodOf).ToHashSet();
        var start = figures.MaxBy(Span).PeriodStart;
        return figures
            .Where(f => f.PeriodStart == start || Span(f) >= FiscalPeriodSpanDays.MinAnnual)
            .All(f => covered.Contains(ExactPeriodOf(f)));
    }

    private static (DateOnly Start, DateOnly End, string Unit) ExactPeriodOf(FinancialFact fact) =>
        (fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static FinancialFact AsSum(FinancialFact presented)
    {
        var sum = presented.Restamped(presented.FiscalYear, presented.FiscalPeriod);
        sum.FinancialConceptId = ConceptId;
        return sum;
    }

    private sealed record Stated(int Kind, FinancialFact Fact)
    {
        public (int Kind, DateOnly Start, DateOnly End, string Unit) Key =>
            (Kind, Fact.PeriodStart, Fact.PeriodEnd, Fact.Unit);
    }

    // A slice follows its fiscal year: left out of every period inside a year it lost, and out of
    // the open periods after its newest judged year when it lost that one, so a rolling window never
    // adds one concept's year to another's quarters.
    private static List<FinancialFact> WithoutSlices(
        IReadOnlyCollection<FinancialFact> family,
        Concepts concepts
    )
    {
        var stated = family
            .Where(IsConsolidatedDuration)
            .Select(f => (Fact: f, Kind: concepts.TotalOf(f.FinancialConceptId)))
            .Where(item => item.Kind != null)
            .GroupBy(item =>
                (Kind: item.Kind.Value, item.Fact.PeriodStart, item.Fact.PeriodEnd, item.Fact.Unit)
            )
            .Select(period => new Stated(
                period.Key.Kind,
                period
                    .Select(item => item.Fact)
                    .OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                    .First()
            ))
            .ToList();
        var slices = stated
            .GroupBy(item => (item.Fact.PeriodStart, item.Fact.PeriodEnd, item.Fact.Unit))
            .SelectMany(period => period.Where(item => period.Any(other => IsSliceOf(item, other))))
            .Select(item => item.Key)
            .ToHashSet();
        if (slices.Count == 0)
            return [.. family];

        var years = stated
            .Where(item => Span(item.Fact) >= FiscalPeriodSpanDays.MinAnnual)
            .Select(item => (Year: item, Slice: slices.Contains(item.Key)))
            .ToList();

        bool IsSlice(int kind, FinancialFact fact)
        {
            var own = years
                .Where(item =>
                    item.Year.Kind == kind
                    && string.Equals(item.Year.Fact.Unit, fact.Unit, StringComparison.Ordinal)
                )
                .ToList();
            var covering = own.Where(item =>
                    item.Year.Fact.PeriodStart <= fact.PeriodStart
                    && fact.PeriodEnd <= item.Year.Fact.PeriodEnd
                )
                .OrderBy(item => Span(item.Year.Fact))
                .ToList();
            if (covering.Count > 0)
                return covering[0].Slice;

            var judgedBefore = own.Where(item => item.Year.Fact.PeriodEnd < fact.PeriodEnd)
                .OrderByDescending(item => item.Year.Fact.PeriodEnd)
                .ToList();
            return (judgedBefore.Count > 0 && judgedBefore[0].Slice)
                || slices.Contains((kind, fact.PeriodStart, fact.PeriodEnd, fact.Unit));
        }

        return family
            .Where(f =>
                concepts.TotalOf(f.FinancialConceptId) is not { } kind
                || !IsConsolidatedDuration(f)
                || !IsSlice(kind, f)
            )
            .ToList();
    }

    // Two totals name one measure, so the smaller is a slice of the larger. A total below the
    // accretion-net figure is the same charge without accretion, not a slice of it, as long as it
    // states a charge at all.
    private static bool IsSliceOf(Stated item, Stated other) =>
        other.Kind != item.Kind
        && other.Fact.Value > item.Fact.Value
        && !(
            item.Kind != (int)Kind.AccretionTotal
            && other.Kind == (int)Kind.AccretionTotal
            && item.Fact.Value > 0m
        );

    // One pair per filing and exact period: parts pair only within one kind (both US GAAP, both
    // IFRS cash-flow add-backs, or both IFRS expense lines), add-backs first, and zero or negative
    // facts are skipped before picking so an empty add-back never hides a positive expense pair.
    private static List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> parts,
        Concepts concepts
    )
    {
        var amortizationsByFiling = parts
            .Where(f => concepts.IsAmortization(f.FinancialConceptId) && IsConsolidatedDuration(f))
            .GroupBy(f => (f.AccessionNumber, f.PeriodStart, f.PeriodEnd, f.Unit))
            .ToDictionary(g => g.Key, g => g.ToList());
        return parts
            .Where(f => concepts.IsDepreciation(f.FinancialConceptId) && IsConsolidatedDuration(f))
            .GroupBy(f => (f.AccessionNumber, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Select(g =>
                amortizationsByFiling.TryGetValue(g.Key, out var amortizations)
                    ? Pair(g, amortizations, concepts)
                    : null
            )
            .OfType<FinancialFact>()
            .ToList();
    }

    private static FinancialFact Pair(
        IEnumerable<FinancialFact> depreciations,
        IReadOnlyCollection<FinancialFact> amortizations,
        Concepts concepts
    )
    {
        var positiveDepreciations = depreciations.Where(d => d.Value > 0m).ToList();
        var positiveAmortizations = amortizations.Where(a => a.Value > 0m).ToList();
        var match = positiveDepreciations
            .SelectMany(d =>
                concepts.PartGroupOf(d.FinancialConceptId) is { } group
                    ? positiveAmortizations
                        .Where(a => concepts.PartGroupOf(a.FinancialConceptId) == group)
                        .Select(a => (Depreciation: d, Amortization: a))
                    : []
            )
            .OrderBy(pair => concepts.PartRankOf(pair.Depreciation.FinancialConceptId))
            .ThenBy(pair => concepts.PartRankOf(pair.Amortization.FinancialConceptId))
            .ThenByDescending(pair => pair.Depreciation.FiledDate)
            .ThenByDescending(pair => pair.Amortization.FiledDate)
            .Cast<(FinancialFact Depreciation, FinancialFact Amortization)?>()
            .FirstOrDefault();
        return match is { } pair ? Sum(pair.Depreciation, pair.Amortization) : null;
    }

    // One figure per filing and exact period, the statement line's before the add-back's. A charge
    // states a positive figure, and a copy keeps EF-tracked facts untouched.
    private static List<FinancialFact> WithImpairment(
        IReadOnlyCollection<FinancialFact> parts,
        Concepts concepts
    ) =>
        parts
            .Where(f =>
                concepts.ImpairmentRankOf(f.FinancialConceptId) != null
                && IsConsolidatedDuration(f)
                && f.Value > 0m
            )
            .GroupBy(f => (f.AccessionNumber, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Select(g =>
            {
                var stating = g.OrderBy(f => concepts.ImpairmentRankOf(f.FinancialConceptId))
                    .ThenByDescending(f => f.FiledDate)
                    .First();
                var copy = stating.Restamped(stating.FiscalYear, stating.FiscalPeriod);
                copy.FinancialConceptId = ImpairmentInclusiveConceptId;
                return copy;
            })
            .ToList();

    // Each part is a charge, so a zero or negative one states none; a copy keeps EF-tracked parts
    // untouched.
    private static FinancialFact Sum(FinancialFact depreciation, FinancialFact amortization)
    {
        if (depreciation.Value <= 0m || amortization.Value <= 0m)
            return null;

        var stating =
            depreciation.FiledDate >= amortization.FiledDate ? depreciation : amortization;
        var sum = stating.RestampedAsComputed(depreciation.FiscalYear, depreciation.FiscalPeriod);
        sum.FinancialConceptId = ConceptId;
        sum.Value = depreciation.Value + amortization.Value;
        if (
            StatementQuarterDerivation.IsDerived(depreciation)
            || StatementQuarterDerivation.IsDerived(amortization)
        )
        {
            sum.Form = null;
            sum.AccessionNumber = null;
            sum.DocumentId = null;
        }
        return sum;
    }

    private static bool IsConsolidatedDuration(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && Span(fact) is > 0 and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
