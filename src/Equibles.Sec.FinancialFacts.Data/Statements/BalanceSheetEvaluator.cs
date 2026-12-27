using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Judges an issuer's consolidated balances, every date of every filing, and refuses the figures that cannot be true:
/// a figure is refused only when a contradiction names it, and every other disagreement stays served as a counted
/// suspicion. Nothing is rescaled or replaced. Pure: the verdicts depend only on the set of figures, never on their
/// order, so the facts that survive do not depend on which filing or lane arrived first.
/// </summary>
/// <remarks>
/// Totals are judged first, each only on a contradiction of its own at the same date: another filing stating the
/// date a scale factor apart, once the filing is identified as the off side and its own sheet bears that out, or its
/// own line standing far above it in a sheet that shows the total is the figure off scale (Hill-Rom's FY2021 10-K
/// tagged total assets of 4,999.1 beside cash of 271,800,000 and a previous sheet of 4,572,700,000). Lines are then
/// judged by their own filing's totals, once another filing vouches for those totals' scale, and last against their
/// previous sheet, where a thousand- or million-fold jump is refused only with a second contradiction that names the
/// figure. A figure's rounding and a ratio never prove anything.
/// </remarks>
public static class BalanceSheetEvaluator
{
    /// <summary>Raise when a rule changes; every issuer is then judged again.</summary>
    public const int Version = 1;

    // An asset line above twice total assets, or a liability line above five times the larger of total liabilities
    // and assets less equity, is impossible. Both limits sit in gaps measured over every SEC filer's served figures
    // (December 2026): small filers' slips and rounding stay below the first, and a negative minority interest leaves
    // a genuine liability at most 3.4 times assets less equity.
    private const decimal AssetLineLimit = 2m;
    private const decimal LiabilityLineLimit = 5m;

    // Two figures are the same balance within this factor, and a scale factor apart within it of the factor: a
    // balance also moves between two sheets, and filings restate.
    private const decimal Band = 2m;

    // How far two figures may sit apart, or from an exact scale factor, and still be one balance.
    private const decimal ExactScaleTolerance = 0.01m;

    // A sheet more than about a year from another is too far to compare with it.
    private const int NeighbourReachDays = 400;

    // Prior total assets this many times a sheet's own fall short of a scale factor, yet a sheet a thousand-fold low
    // that also grew sits here.
    private const decimal LowestUnprovenGap = 200m;
    private const decimal HighestUnprovenGap = 500m;

    // A line other filings repeat counts against its own filing's total only when this many state it alike.
    private const int MinimumLineWitnesses = 2;

    private static readonly decimal[] ScaleFactors = [1_000m, 1_000_000m];

    private static readonly IReadOnlyList<StatementLine> Sheet = FinancialStatementConcepts.For(
        FinancialStatementType.BalanceSheet
    );

    private static readonly HashSet<(FactTaxonomy, string)> StatementConcepts = Concepts(
        Sheet.Select(line => line.Alias)
    );

    private static readonly HashSet<(FactTaxonomy, string)> AssetLines = Concepts(
        Sheet.TakeWhile(line => line.Alias != "total-assets").Select(line => line.Alias)
    );

    private static readonly HashSet<(FactTaxonomy, string)> LiabilityLines =
    [
        .. Concepts(FinancialStatementConcepts.LiabilityComponents.Select(line => line.Alias)),
        .. BalanceSheetDebtConcepts.Debt.Select(tag => (FactTaxonomy.UsGaap, tag)),
    ];

    private static readonly HashSet<(FactTaxonomy, string)> TotalAssets =
    [
        .. Concepts(["total-assets", "total-liabilities-and-equity"]),
        (FactTaxonomy.IfrsFull, "EquityAndLiabilities"),
    ];

    private static readonly HashSet<(FactTaxonomy, string)> StatedAssets = Concepts([
        "total-assets",
    ]);

    private static readonly HashSet<(FactTaxonomy, string)> TotalLiabilities = Concepts([
        "total-liabilities",
    ]);

    private static readonly HashSet<(FactTaxonomy, string)> Equity = Concepts([
        "stockholders-equity",
    ]);

    private static readonly HashSet<(FactTaxonomy, string)> Totals =
    [
        .. TotalAssets,
        .. TotalLiabilities,
        .. Equity,
    ];

    // Common stock at par is restated by a share split by the split's ratio, which can be a scale factor: a later
    // filing's figure a thousand times smaller is a true restatement, never a misplaced scale.
    private static readonly HashSet<(FactTaxonomy, string)> SplitRestated = Concepts([
        "common-stock-value",
    ]);

    private static readonly HashSet<(FactTaxonomy, string)> Judged =
    [
        .. StatementConcepts.Except(SplitRestated),
        .. LiabilityLines,
        .. TotalAssets,
    ];

    // The part of total equity that is not the parent's. Never judged: it only reconciles the two equities.
    private static readonly HashSet<(FactTaxonomy, string)> MinorityInterest =
    [
        (FactTaxonomy.UsGaap, "MinorityInterest"),
        (FactTaxonomy.IfrsFull, "NoncontrollingInterests"),
    ];

    private static readonly HashSet<(FactTaxonomy, string)> ParentEquity =
    [
        (FactTaxonomy.UsGaap, "StockholdersEquity"),
        (FactTaxonomy.IfrsFull, "EquityAttributableToOwnersOfParent"),
    ];

    private static readonly HashSet<(FactTaxonomy, string)> Cash =
    [
        (FactTaxonomy.UsGaap, "CashAndCashEquivalentsAtCarryingValue"),
        (FactTaxonomy.UsGaap, "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents"),
        (FactTaxonomy.IfrsFull, "CashAndCashEquivalents"),
    ];

    // Concepts that state one balance, so a filing's two of them agree. A total and a part of it never do: total
    // borrowings and their current portion, or long-term debt with and without its current portion. The two equities
    // are one balance only once the minority interest between them is stated (Equivalents).
    private static readonly IReadOnlyList<HashSet<(FactTaxonomy, string)>> EquivalentBalances =
    [
        Cash,
        TotalAssets,
    ];

    private static readonly IReadOnlyCollection<(FactTaxonomy, string)> Read =
    [
        .. Judged,
        .. MinorityInterest,
    ];

    /// <summary>The figures refused and the suspicions left served.</summary>
    public static BalanceSheetJudgement Evaluate(IEnumerable<BalanceSheetFigure> figures)
    {
        var judgement = new Judgement(
            figures
                .Where(figure => figure != null && CurrencyUnits.IsCurrency(figure.Unit))
                // The verdicts and their evidence follow this order, never the caller's.
                .Select(figure => (Figure: figure, Order: Order(figure)))
                .OrderBy(entry => entry.Order, StringComparer.Ordinal)
                .Select(entry => entry.Figure)
                .DistinctBy(figure =>
                    (figure.Taxonomy, figure.Tag, figure.Unit, figure.Date, figure.Accession)
                )
                .ToList()
        );
        judgement.Run();
        return new BalanceSheetJudgement(
            [
                .. judgement.Refused.Values.OrderBy(
                    verdict => Order(verdict.Figure),
                    StringComparer.Ordinal
                ),
            ],
            [
                .. judgement
                    .Suspected.Where(verdict => !judgement.Refused.ContainsKey(verdict.Figure))
                    .DistinctBy(verdict => (verdict.Figure, verdict.Rule))
                    .OrderBy(verdict => Order(verdict.Figure), StringComparer.Ordinal)
                    .ThenBy(verdict => verdict.Rule),
            ]
        );
    }

    /// <summary>Whether the evaluator judges balances of this concept.</summary>
    public static bool Judges(FactTaxonomy taxonomy, string tag) =>
        Judged.Contains((taxonomy, tag));

    /// <summary>Every concept the evaluator judges or only reads to reconcile the ones it judges.</summary>
    public static IReadOnlyCollection<(FactTaxonomy Taxonomy, string Tag)> ConceptsRead => Read;

    private static HashSet<(FactTaxonomy, string)> Concepts(IEnumerable<string> aliases) =>
        aliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var concepts) ? concepts : []
            )
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .ToHashSet();

    // A stable order for every choice, so equal inputs give equal verdicts.
    private static string Order(BalanceSheetFigure figure) =>
        string.Join(
            '|',
            figure.Date.ToString("yyyy-MM-dd"),
            figure.Accession,
            figure.Taxonomy,
            figure.Tag,
            figure.Unit,
            figure.Source,
            figure.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );

    private enum Kind
    {
        Unknown,
        Same,
        Scaled,
        Moved,
    }

    // How one figure stands against another: the same balance, a scale factor above or below it, or neither.
    private readonly record struct Relation(Kind Kind, decimal Factor = 1m, bool High = false)
    {
        public bool IsScaled(Relation other) =>
            Kind == Kind.Scaled
            && other.Kind == Kind.Scaled
            && Factor == other.Factor
            && High == other.High;
    }

    private static Relation Relate(decimal value, decimal reference)
    {
        if (value == 0 || reference == 0 || Math.Sign(value) != Math.Sign(reference))
            return new Relation(Kind.Moved);
        var ratio = Math.Abs(value) / Math.Abs(reference);
        if (Within(ratio, 1m))
            return new Relation(Kind.Same);
        foreach (var factor in ScaleFactors)
        {
            if (Within(ratio, factor))
                return new Relation(Kind.Scaled, factor, High: true);
            if (Within(ratio, 1m / factor))
                return new Relation(Kind.Scaled, factor, High: false);
        }
        return new Relation(Kind.Moved);
    }

    private static bool Within(decimal ratio, decimal target) =>
        ratio >= target / Band && ratio <= target * Band;

    // One balance stated at two scales shows the factor exactly: a merger's restated history or a different balance
    // only lands near one, and a figure of a few units (3 beside 2,700) is too coarse to show any.
    private static bool ExactlyScaled(decimal value, decimal other, Relation relation) =>
        relation.Kind == Kind.Scaled
        && (
            relation.High
                ? WithinRounding(Math.Abs(other) * relation.Factor, Math.Abs(value))
                : WithinRounding(Math.Abs(value) * relation.Factor, Math.Abs(other))
        );

    private static bool ExactlyScaled(decimal value, decimal other) =>
        ExactlyScaled(value, other, Relate(value, other));

    private static bool WithinRounding(decimal value, decimal other) =>
        Math.Abs(value - other) <= Math.Abs(other) * ExactScaleTolerance;

    private static (FactTaxonomy, string) Key(BalanceSheetFigure figure) =>
        (figure.Taxonomy, figure.Tag);

    private static HashSet<BalanceSheetFigure> Figures(
        IEnumerable<BalanceSheetFigure> figures = null
    ) => new(figures ?? [], ReferenceEqualityComparer.Instance);

    // One concept's figures at one date, grouped by value: hundreds of filings restating a date state few values.
    private sealed class Statements
    {
        public Statements(DateOnly date, List<BalanceSheetFigure> figures, List<Statements> series)
        {
            Date = date;
            Figures = figures;
            Series = series;
            ByAuthority =
            [
                .. figures
                    .Where(figure => figure.Value != 0)
                    .OrderBy(figure => FinancialFactSourcePriority.Rank(figure.Form))
                    .ThenByDescending(figure => figure.Filed)
                    .ThenByDescending(figure => figure.Accession, StringComparer.Ordinal),
            ];
            Values =
            [
                .. figures
                    .Where(figure => figure.Value != 0)
                    .GroupBy(figure => figure.Value)
                    .Select(value => value.ToList()),
            ];
            for (var left = 0; left < Values.Count; left++)
            {
                for (var right = left + 1; right < Values.Count; right++)
                {
                    if (Relate(Values[left][0].Value, Values[right][0].Value).Kind == Kind.Scaled)
                        Scaled.Add((Values[left], Values[right]));
                }
            }
        }

        public DateOnly Date { get; }
        public List<BalanceSheetFigure> Figures { get; }
        public List<Statements> Series { get; }
        public int Index { get; set; }
        public List<BalanceSheetFigure> ByAuthority { get; }
        public List<List<BalanceSheetFigure>> Values { get; }

        // The pairs of values a scale factor apart, which few dates have.
        public List<(
            List<BalanceSheetFigure> Left,
            List<BalanceSheetFigure> Right
        )> Scaled { get; } = [];
    }

    private sealed record Dispute(
        BalanceSheetFigure Figure,
        Relation Scale,
        List<BalanceSheetFigure> Against,
        bool Seconded
    );

    private sealed class Judgement
    {
        private readonly List<BalanceSheetFigure> _figures;
        private readonly List<Statements> _statements = [];
        private readonly Dictionary<BalanceSheetFigure, Statements> _statementsOf = new(
            ReferenceEqualityComparer.Instance
        );
        private readonly Dictionary<(string, DateOnly, string), List<BalanceSheetFigure>> _columns;
        private readonly Dictionary<string, (DocumentType Form, DateOnly LastDate)> _reports;

        // The filings identified as off by a scale factor, with that factor.
        private readonly Dictionary<string, (Relation Scale, List<Dispute> Disputes)> _misscaled =
        [];

        private readonly Dictionary<(string, string), bool> _vouched = [];
        private readonly HashSet<string> _contradicted;
        private readonly ILookup<(DateOnly, string), BalanceSheetFigure> _totals;

        // The latest date each filing states total assets at, by currency: its own sheet, not a comparative column.
        private readonly Dictionary<(string, string), DateOnly> _ownSheetDates;
        private readonly HashSet<BalanceSheetFigure> _aboveOwnLimit;

        private readonly Dictionary<
            (Statements, HashSet<BalanceSheetFigure>, IReadOnlySet<string>),
            (bool, BalanceSheetFigure)
        > _references = [];

        // Figures arrive in their stable order, which every grouping below keeps.
        public Judgement(List<BalanceSheetFigure> figures)
        {
            _figures = figures;
            foreach (var concept in figures.GroupBy(figure => (Key(figure), figure.Unit)))
            {
                var series = new List<Statements>();
                foreach (var date in concept.GroupBy(figure => figure.Date))
                {
                    var statements = new Statements(date.Key, date.ToList(), series)
                    {
                        Index = series.Count,
                    };
                    series.Add(statements);
                    foreach (var figure in statements.Figures)
                        _statementsOf[figure] = statements;
                }
                _statements.AddRange(series);
            }
            _columns = figures
                .GroupBy(figure => (figure.Accession, figure.Date, figure.Unit))
                .ToDictionary(column => column.Key, column => column.ToList());
            _reports = figures
                .GroupBy(figure => figure.Accession)
                .ToDictionary(
                    filing => filing.Key,
                    filing => (WitnessForm(filing.First().Form), filing.Max(figure => figure.Date))
                );
            _totals = figures
                .Where(figure => Totals.Contains(Key(figure)))
                .ToLookup(figure => (figure.Date, figure.Unit));
            _ownSheetDates = figures
                .Where(figure => TotalAssets.Contains(Key(figure)))
                .GroupBy(figure => (figure.Accession, figure.Unit))
                .ToDictionary(sheet => sheet.Key, sheet => sheet.Max(figure => figure.Date));
            // The import judges Company Facts alone, so a fill neither passes its limit nor sets it.
            _aboveOwnLimit = Figures(
                OwnSheetLiabilityLimit.Above([
                    .. figures.Where(figure => figure.Source == FinancialFactSource.CompanyFacts),
                ])
            );
            _contradicted = _statements
                .Where(statements => Totals.Contains(Key(statements.Figures[0])))
                .SelectMany(statements => statements.Scaled)
                .SelectMany(pair =>
                    pair.Left.Where(left => pair.Right.Any(right => Apart(left, right)))
                        .Concat(
                            pair.Right.Where(right => pair.Left.Any(left => Apart(left, right)))
                        )
                )
                .Select(figure => figure.Accession)
                .ToHashSet();

            static bool Apart(BalanceSheetFigure left, BalanceSheetFigure right) =>
                left.Accession != right.Accession;
        }

        public Dictionary<BalanceSheetFigure, BalanceSheetVerdict> Refused { get; } =
            new(ReferenceEqualityComparer.Instance);
        public List<BalanceSheetVerdict> Suspected { get; } = [];

        public void Run()
        {
            // Totals first: other filings, then each filing's own sheet, whose totals then judge its lines.
            var untrusted = Settle(
                Disputes(figure => Totals.Contains(Key(figure))),
                BalanceSheetRule.TotalAgainstOtherFilings
            );
            var refusedBefore = Figures(Refused.Keys);
            foreach (var column in _columns.Keys.OrderBy(key => key))
            {
                if (!_misscaled.ContainsKey(column.Item1))
                    JudgeOwnSheet(column, untrusted.Contains(column.Item1), refusedBefore);
            }

            // Lines last: other filings, then their previous sheet.
            Settle(
                Disputes(figure => !Totals.Contains(Key(figure))),
                BalanceSheetRule.LineAgainstOtherFilings
            );
            var settled = Figures(Refused.Keys);
            foreach (var figure in _figures)
            {
                if (Judged.Contains(Key(figure)) && !settled.Contains(figure) && figure.Value != 0)
                    JudgeJump(figure, settled);
            }
        }

        // Each filing's figure for a date that another filing states exactly a scale factor apart.
        private List<Dispute> Disputes(Func<BalanceSheetFigure, bool> judged)
        {
            var disputes = new List<Dispute>();
            foreach (var statements in _statements)
            {
                var concept = statements.Figures[0];
                if (
                    statements.Scaled.Count == 0
                    || !judged(concept)
                    || !Judged.Contains(Key(concept))
                )
                    continue;
                var standing = statements
                    .Values.Select(value =>
                        value.Where(figure => !Refused.ContainsKey(figure)).ToList()
                    )
                    .Where(value => value.Count > 0)
                    .ToList();
                foreach (var value in standing)
                {
                    var scaled = standing
                        .Select(other =>
                            (Other: other, Relation: Relate(value[0].Value, other[0].Value))
                        )
                        .Where(pair =>
                            ExactlyScaled(value[0].Value, pair.Other[0].Value, pair.Relation)
                        )
                        .ToList();
                    if (scaled.Count == 0)
                        continue;
                    var scale = scaled.All(pair => pair.Relation.IsScaled(scaled[0].Relation))
                        ? scaled[0].Relation
                        : new Relation(Kind.Unknown);
                    // A filing states a concept once per date, so any second figure of this size is another filing's.
                    var seconded =
                        standing
                            .Where(other =>
                                Relate(value[0].Value, other[0].Value).Kind == Kind.Same
                            )
                            .Sum(other => other.Count) > 1;
                    var against = scaled.SelectMany(pair => pair.Other).ToList();
                    disputes.AddRange(
                        value.Select(figure => new Dispute(figure, scale, against, seconded))
                    );
                }
            }
            return disputes;
        }

        // Refuses the disputed figures of each filing the disputes identify as the off side, and returns the filings
        // left in a disagreement nothing settles.
        private HashSet<string> Settle(List<Dispute> disputes, BalanceSheetRule rule)
        {
            var byFiling = disputes
                .GroupBy(dispute => dispute.Figure.Accession)
                .ToDictionary(filing => filing.Key, filing => filing.ToList());
            var refused = Figures(Refused.Keys);
            var identified = byFiling
                .Where(filing => IsOffSide(filing.Key, filing.Value, byFiling, refused))
                .ToDictionary(filing => filing.Key, filing => filing.Value);
            // Two filings each looking like the off side of the other settle nothing.
            var contested = identified
                .Where(filing =>
                    filing.Value.Any(dispute =>
                        dispute.Against.Any(other => identified.ContainsKey(other.Accession))
                    )
                )
                .Select(filing => filing.Key)
                .ToList();
            foreach (var accession in contested)
                identified.Remove(accession);

            foreach (
                var (accession, filingDisputes) in identified.OrderBy(
                    filing => filing.Key,
                    StringComparer.Ordinal
                )
            )
            {
                _misscaled[accession] = _misscaled.TryGetValue(accession, out var known)
                    ? (known.Scale, [.. known.Disputes, .. filingDisputes])
                    : (filingDisputes[0].Scale, filingDisputes);
                foreach (var dispute in filingDisputes)
                    Refuse(dispute.Figure, rule, dispute.Against);
            }

            var unsettled = new HashSet<string>();
            foreach (var (accession, filingDisputes) in byFiling)
            {
                if (identified.ContainsKey(accession))
                    continue;
                // A dispute with a filing identified as the off side is settled for this one too.
                foreach (
                    var dispute in filingDisputes.Where(dispute =>
                        !dispute.Against.Any(other => identified.ContainsKey(other.Accession))
                    )
                )
                {
                    unsettled.Add(accession);
                    Suspect(
                        dispute.Figure,
                        BalanceSheetRule.UnresolvedDisagreement,
                        dispute.Against
                    );
                }
            }
            return unsettled;
        }

        // A filing is the off side when its disputes agree on one factor, no filing agrees with it, filings on the
        // other scale were filed both before and after it, and its own sheet bears the factor out. Filings that
        // changed scale at some point and kept it are a change of regime, which no count of filings on either side
        // settles: older filings tagged in thousands outnumber the correct one that follows them as often as the
        // reverse. One bracketed by others on every line alike may still be the only one right, so without a
        // contradiction inside it the disagreement stays a suspicion (Universe Pharmaceuticals' FY2025 20-F states
        // every balance a thousand-fold high). A filing whose neighbouring sheets show it right while the other
        // side's show that side off is never the off side, nor is one whose counterparties a third filing puts off by
        // the same factor at another date: the anchors then disagree. Only past those checks does a filing its totals
        // already showed off by this factor need nothing more for its lines.
        private bool IsOffSide(
            string accession,
            List<Dispute> disputes,
            Dictionary<string, List<Dispute>> byFiling,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var scale = disputes[0].Scale;
            if (
                scale.Kind != Kind.Scaled
                || disputes.Any(dispute => !dispute.Scale.IsScaled(scale))
                // Another filing stating the same figure makes it group against group, which no count settles.
                || disputes.Any(dispute => dispute.Seconded)
                || AnchorsContested(accession, disputes, byFiling, scale)
                || NeighboursFavour(disputes, refused)
            )
                return false;
            if (
                _misscaled.TryGetValue(accession, out var misscaled)
                && misscaled.Scale.IsScaled(scale)
            )
                return true;
            var filed = disputes[0].Figure.Filed;
            var others = disputes
                .SelectMany(dispute => dispute.Against)
                .DistinctBy(other => other.Accession)
                .ToList();
            return others.Any(other => other.Filed < filed)
                && others.Any(other => other.Filed > filed)
                // The factor must hold at two dates or against two filings that are not one report and its amendment.
                && (
                    disputes.Select(dispute => dispute.Figure.Date).Distinct().Skip(1).Any()
                    || others.Any(other => Independent(other, others[0]))
                )
                && disputes.Any(dispute => BornOutInside(dispute, disputes));
        }

        // Recorded case: Kaanapali Land's only filing in dollars, bracketed by filings in unscaled thousands that a
        // later 10-K in dollars contradicts.
        private bool AnchorsContested(
            string accession,
            List<Dispute> disputes,
            Dictionary<string, List<Dispute>> byFiling,
            Relation scale
        ) =>
            disputes
                .SelectMany(dispute => dispute.Against)
                .Select(other => other.Accession)
                .Distinct()
                .Any(counterparty =>
                    byFiling.TryGetValue(counterparty, out var theirs)
                    && theirs.Any(dispute =>
                        dispute.Against.Any(third =>
                            third.Accession != accession
                            && !_misscaled.ContainsKey(third.Accession)
                            && Relate(third.Value, dispute.Figure.Value).IsScaled(scale)
                        )
                    )
                );

        // Whether a disputed figure fits its neighbouring sheets while a counterparty's does not, read from filings
        // outside the dispute: a filing off scale throughout would otherwise vouch for itself.
        private bool NeighboursFavour(
            List<Dispute> disputes,
            HashSet<BalanceSheetFigure> refused
        ) =>
            disputes.Any(dispute =>
            {
                var parties = dispute
                    .Against.Select(other => other.Accession)
                    .Append(dispute.Figure.Accession)
                    .ToHashSet();
                return Neighbours(dispute.Figure, refused, parties).Relation.Kind == Kind.Same
                    && dispute
                        .Against.DistinctBy(other => other.Value)
                        .Any(other =>
                            Neighbours(other, refused, parties).Relation.Kind == Kind.Scaled
                        );
            });

        // Whether the filing's own sheet contradicts the disputed figure and bears out what the other filings state:
        // the rest of its identity or an equivalent balance gives their figure and not its own, or a line other
        // filings repeat unchanged cannot stand beside the disputed total.
        private bool BornOutInside(Dispute dispute, List<Dispute> disputes)
        {
            var figure = dispute.Figure;
            var disputed = Figures(disputes.Select(other => other.Figure));
            var column = _columns[(figure.Accession, figure.Date, figure.Unit)]
                .Where(other => !disputed.Contains(other) && !Refused.ContainsKey(other))
                .ToList();
            var stated = dispute.Against.Select(other => other.Value).Distinct().ToList();
            if (
                Implied(figure, column)
                    .Concat(Equivalents(figure, column))
                    .Any(other =>
                        !WithinRounding(figure.Value, other.Value)
                        && stated.Any(value => WithinRounding(other.Value, value))
                    )
            )
                return true;

            var (lines, limit) =
                TotalAssets.Contains(Key(figure)) ? (AssetLines, AssetLineLimit)
                : TotalLiabilities.Contains(Key(figure)) ? (LiabilityLines, LiabilityLineLimit)
                : (null, 0m);
            return lines != null
                && figure.Value > 0
                && column.Any(line =>
                    lines.Contains(Key(line))
                    && line.Value > limit * figure.Value
                    && Witnessed(line)
                );
        }

        // Whether enough independent filings state the line alike for its date, and none a scale factor apart.
        private bool Witnessed(BalanceSheetFigure line)
        {
            var others = _statementsOf[line]
                .Figures.Where(other => Independent(other, line) && !Refused.ContainsKey(other))
                .ToList();
            return others.All(other => Relate(line.Value, other.Value).Kind == Kind.Same)
                && others.Count(other => WithinRounding(other.Value, line.Value))
                    >= MinimumLineWitnesses;
        }

        // Transition filings counted as Other when these balances were judged. Recognizing
        // their lineage must not merge two witnesses and bring a refused figure back.
        private static DocumentType WitnessForm(DocumentType form) =>
            SecForms.Find(form)?.Family == SecFormFamily.Transition ? DocumentType.Other : form;

        // An amendment of a report repeats that report's tagging: the two are one witness.
        private bool Independent(BalanceSheetFigure left, BalanceSheetFigure right)
        {
            if (left.Accession == right.Accession)
                return false;
            var (leftForm, leftDate) = _reports[left.Accession];
            var (rightForm, rightDate) = _reports[right.Accession];
            return leftDate != rightDate
                || BaseForm(leftForm) != BaseForm(rightForm)
                || (!IsAmendment(leftForm) && !IsAmendment(rightForm));
        }

        private static bool IsAmendment(DocumentType form) =>
            form?.DisplayName.EndsWith("/A", StringComparison.Ordinal) == true;

        private static string BaseForm(DocumentType form) =>
            IsAmendment(form) ? form.DisplayName[..^2] : form?.DisplayName;

        // What the rest of the sheet's identity, assets less liabilities less equity, gives for a total.
        private static IEnumerable<(BalanceSheetFigure Source, decimal Value)> Implied(
            BalanceSheetFigure total,
            List<BalanceSheetFigure> column
        )
        {
            var key = Key(total);
            var assets = column.Where(figure => TotalAssets.Contains(Key(figure)));
            var liabilities = column.Where(figure => TotalLiabilities.Contains(Key(figure)));
            if (TotalAssets.Contains(key))
                return liabilities.SelectMany(stated =>
                    WholeEquity(column).Select(equity => (stated, stated.Value + equity))
                );
            if (TotalLiabilities.Contains(key))
                return assets.SelectMany(stated =>
                    WholeEquity(column).Select(equity => (stated, stated.Value - equity))
                );
            if (!Equity.Contains(key))
                return [];
            var minority = ParentEquity.Contains(key)
                ? column.Find(figure => MinorityInterest.Contains(Key(figure)))?.Value ?? 0
                : 0;
            return assets.SelectMany(stated =>
                liabilities.Select(owed => (stated, stated.Value - owed.Value - minority))
            );
        }

        // The equity the identity needs: the figure including minority interest, else the parent's with it.
        private static IEnumerable<decimal> WholeEquity(List<BalanceSheetFigure> column)
        {
            var equities = column.Where(figure => Equity.Contains(Key(figure))).ToList();
            var whole = equities.Where(figure => !ParentEquity.Contains(Key(figure))).ToList();
            if (whole.Count > 0)
                return whole.Select(figure => figure.Value);
            var minority =
                column.Find(figure => MinorityInterest.Contains(Key(figure)))?.Value ?? 0;
            return equities.Select(figure => figure.Value + minority);
        }

        // The column's other statements of the same balance, as the values this figure should have. The parent's
        // equity and total equity are one balance only where the minority interest between them is stated.
        private static IEnumerable<(BalanceSheetFigure Source, decimal Value)> Equivalents(
            BalanceSheetFigure figure,
            List<BalanceSheetFigure> column
        )
        {
            var key = Key(figure);
            var same = EquivalentBalances
                .Where(group => group.Contains(key))
                .SelectMany(group => column.Where(other => group.Contains(Key(other))))
                .Where(other => other != figure)
                .Select(other => (other, other.Value));
            if (
                !Equity.Contains(key)
                || column.Find(other => MinorityInterest.Contains(Key(other))) is not { } minority
            )
                return same;
            var parent = ParentEquity.Contains(key);
            return column
                .Where(other =>
                    Equity.Contains(Key(other)) && ParentEquity.Contains(Key(other)) != parent
                )
                .Select(other =>
                    (other, parent ? other.Value - minority.Value : other.Value + minority.Value)
                );
        }

        // A filing's lines against its own totals at one date. A line far above them is refused once the totals are
        // shown to be on scale; totals the sheet shows off scale go instead, and the line, no longer judged by them,
        // stays. Anything less is a suspicion.
        private void JudgeOwnSheet(
            (string Accession, DateOnly Date, string Unit) key,
            bool untrusted,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var column = _columns[key].Where(figure => !refused.Contains(figure)).ToList();
            var assetTotals = column
                .Where(figure => TotalAssets.Contains(Key(figure)) && figure.Value > 0)
                .ToList();
            var liabilities = column
                .Where(figure => TotalLiabilities.Contains(Key(figure)) && figure.Value > 0)
                .MaxBy(figure => figure.Value);
            var equity = column
                .Where(figure => Equity.Contains(Key(figure)))
                .MinBy(figure => figure.Value);
            if (
                assetTotals.Any(left =>
                    assetTotals.Any(right => Relate(left.Value, right.Value).Kind == Kind.Scaled)
                )
            )
            {
                // Total assets and total liabilities and equity a scale factor apart: one of them is off.
                if (!untrusted)
                    SettleOwnTotals(assetTotals, refused);
                foreach (var line in column.Where(_aboveOwnLimit.Contains))
                    Suspect(line, BalanceSheetRule.UnresolvedIdentity, assetTotals);
                return;
            }

            var assets = assetTotals.MaxBy(figure => figure.Value);
            var over = new List<(BalanceSheetFigure Line, List<BalanceSheetFigure> Totals)>();
            foreach (var line in column.Where(figure => figure.Value > 0))
            {
                if (
                    AssetLines.Contains(Key(line))
                    && assets != null
                    && line.Value > AssetLineLimit * assets.Value
                )
                    over.Add((line, [assets]));
                else if (
                    LiabilityLines.Contains(Key(line))
                    && IsAboveTotals(line, assets, liabilities, equity)
                )
                    over.Add((line, StatedOf(assets, liabilities, equity)));
            }
            var aboveLimit = column
                .Where(line =>
                    _aboveOwnLimit.Contains(line) && !over.Exists(item => item.Line == line)
                )
                .ToList();
            if (over.Count == 0 && aboveLimit.Count == 0)
                return;

            var balanced = Balances(column);
            if (!untrusted && RefuseTotalsBelow(over, column, balanced, refused))
                return;
            var provable =
                !untrusted
                && balanced
                && IsVouched(key.Accession, key.Unit)
                && !NeighboursVeto(column, assets, liabilities, equity, refused);
            var anotherCompanys = provable ? FilingsOfAnotherCompany(column) : [];
            foreach (
                var (line, totals) in over.Concat(
                    aboveLimit.Select(line => (line, StatedOf(assets, liabilities, equity)))
                )
            )
            {
                var widest = provable
                    ? WidestTotalsOf(
                        column,
                        [.. anotherCompanys.Where(accession => !StatesAlike(accession, line))]
                    )
                    : null;
                if (
                    widest != null
                    && IsImpossible(line, assets, liabilities, equity, widest)
                    && !FitsFarLargerPriorAssets(line, assets, refused)
                )
                    Refuse(
                        line,
                        BalanceSheetRule.LineAboveOwnTotal,
                        widest.Contradicted || aboveLimit.Contains(line)
                            ? [.. totals, .. widest.Bounds]
                            : totals
                    );
                else
                    Suspect(line, BalanceSheetRule.UnresolvedIdentity, totals);
            }
        }

        private static List<BalanceSheetFigure> StatedOf(params BalanceSheetFigure[] totals) =>
            totals.Where(figure => figure != null).ToList();

        // The widest bounds the standing filings' totals of one date and currency leave a line: the largest assets and
        // liabilities and the smallest equity any of them states. Contradicted when one states a total at another
        // size; a total it leaves out neither supports this sheet's nor vetoes anything.
        private sealed record WidestTotals(
            BalanceSheetFigure Assets,
            BalanceSheetFigure Liabilities,
            BalanceSheetFigure Equity,
            bool Contradicted
        )
        {
            public IEnumerable<BalanceSheetFigure> Bounds => StatedOf(Assets, Liabilities, Equity);

            public decimal LargestLiabilities =>
                Math.Max(Liabilities.Value, Assets.Value - Equity.Value);
        }

        private WidestTotals WidestTotalsOf(
            List<BalanceSheetFigure> column,
            HashSet<string> excluded
        )
        {
            var own = column
                .Where(figure => Totals.Contains(Key(figure)) && figure.Value != 0)
                .ToList();
            var stated = _totals[(column[0].Date, column[0].Unit)]
                .Where(figure =>
                    !Refused.ContainsKey(figure) && !excluded.Contains(figure.Accession)
                )
                .ToList();
            return new WidestTotals(
                stated
                    .Where(figure => TotalAssets.Contains(Key(figure)))
                    .MaxBy(figure => figure.Value),
                stated
                    .Where(figure => TotalLiabilities.Contains(Key(figure)))
                    .MaxBy(figure => figure.Value),
                stated.Where(figure => Equity.Contains(Key(figure))).MinBy(figure => figure.Value),
                stated.Exists(other =>
                    other.Accession != column[0].Accession
                    && own.Exists(total =>
                        IsSameTotal(total, other)
                        && Relate(total.Value, other.Value).Kind != Kind.Same
                    )
                )
            );

            // The two asset totals are one balance, so either contradicts the other across filings.
            static bool IsSameTotal(BalanceSheetFigure left, BalanceSheetFigure right) =>
                Key(left) == Key(right)
                || (TotalAssets.Contains(Key(left)) && TotalAssets.Contains(Key(right)));
        }

        // The filings whose totals for this sheet's date are another company's. A shell and the group it merged into
        // report under one filer, each its own sheet of one date (CoinShares' annual report states the shell's assets
        // of 60,422,000 where its later reports state the group's 5,382,278,000), and the group's bounds then excuse
        // any line of the shell's. Both sheets must balance, with all three totals apart and none by a scale factor:
        // one total apart is a mistag. An independent filing must state this sheet alike, and one of the two must have
        // it as its own sheet: a comparative column repeated under a wrong date is confirmed by every filing that
        // copies it.
        private HashSet<string> FilingsOfAnotherCompany(List<BalanceSheetFigure> column)
        {
            if (CompleteSheetOf(column) is not { } own)
                return [];
            var others = _totals[(own.Assets.Date, own.Assets.Unit)]
                .Where(figure => figure.Accession != own.Assets.Accession)
                .GroupBy(figure => figure.Accession)
                .Select(filing => CompleteSheetOf([.. filing]))
                .OfType<CompleteSheet>()
                .ToList();
            var confirmed = others.Exists(other =>
                Independent(other.Assets, own.Assets)
                && own.All(other, WithinRounding)
                && (IsOwnSheet(own) || IsOwnSheet(other))
            );
            return confirmed
                ? others
                    .Where(other => own.All(other, IsAnotherAmount))
                    .Select(other => other.Assets.Accession)
                    .ToHashSet()
                : [];

            bool IsOwnSheet(CompleteSheet sheet) =>
                _ownSheetDates[(sheet.Assets.Accession, sheet.Assets.Unit)] == sheet.Assets.Date;

            // By magnitude: a small equity restated across zero is still one company's. A zero may be an empty tag and
            // sets nothing apart.
            static bool IsAnotherAmount(decimal left, decimal right) =>
                left != 0
                && right != 0
                && Relate(Math.Abs(left), Math.Abs(right)).Kind == Kind.Moved;
        }

        private sealed record CompleteSheet(
            BalanceSheetFigure Assets,
            BalanceSheetFigure Liabilities,
            BalanceSheetFigure Equity
        )
        {
            public bool All(CompleteSheet other, Func<decimal, decimal, bool> relation) =>
                relation(Assets.Value, other.Assets.Value)
                && relation(Liabilities.Value, other.Liabilities.Value)
                && relation(Equity.Value, other.Equity.Value);
        }

        // A filing's standing total assets, total liabilities and equity at one date, where they balance.
        private CompleteSheet CompleteSheetOf(List<BalanceSheetFigure> column)
        {
            var standing = column.Where(figure => !Refused.ContainsKey(figure)).ToList();
            var assets = standing
                .Where(figure => StatedAssets.Contains(Key(figure)))
                .MaxBy(figure => figure.Value);
            var liabilities = standing
                .Where(figure => TotalLiabilities.Contains(Key(figure)))
                .MaxBy(figure => figure.Value);
            if (assets == null || liabilities == null)
                return null;
            var equity = standing.Find(figure =>
                Equity.Contains(Key(figure))
                && WithinRounding(liabilities.Value + figure.Value, assets.Value)
            );
            return equity == null ? null : new CompleteSheet(assets, liabilities, equity);
        }

        // Whether the filing states the line's amount for its date on the same side of the sheet, under any concept:
        // its totals then bear on the line, whichever company they are (U.S. Gold's report and the annual report of
        // the company it merged into both state borrowings of 1,340,000, as two different concepts).
        private bool StatesAlike(string accession, BalanceSheetFigure line)
        {
            var side = AssetLines.Contains(Key(line)) ? AssetLines : LiabilityLines;
            return _columns[(accession, line.Date, line.Unit)]
                .Exists(figure =>
                    side.Contains(Key(figure)) && WithinRounding(figure.Value, line.Value)
                );
        }

        // Whether a line passes its limit under its own sheet's totals and, where a filing contradicts them, under the
        // widest bounds any filing leaves.
        // A liability line needs both total liabilities and equity stated: assets less a mistagged equity understates
        // the liabilities by any amount, and filings copy such a tag (Microelectronics Technology's equity of 110,400,
        // printed as a deficit of 181,606, stands in five of them beside its correct liabilities of 308,106).
        private bool IsImpossible(
            BalanceSheetFigure line,
            BalanceSheetFigure assets,
            BalanceSheetFigure liabilities,
            BalanceSheetFigure equity,
            WidestTotals widest
        )
        {
            if (AssetLines.Contains(Key(line)))
                return line.Value > AssetLineLimit * assets.Value
                    && (!widest.Contradicted || line.Value > AssetLineLimit * widest.Assets.Value);
            if (assets == null || liabilities == null || equity == null)
                return false;
            if (
                IsAboveTotals(line, assets, liabilities, equity)
                && (
                    !widest.Contradicted
                    || line.Value > LiabilityLineLimit * widest.LargestLiabilities
                )
            )
                return true;
            // The sheet's identity proves the liabilities total, so the import's own, lower limit is enough, read
            // against the widest bounds any filing leaves.
            return _aboveOwnLimit.Contains(line)
                && WithinRounding(liabilities.Value, assets.Value - equity.Value)
                && OwnSheetLiabilityLimit.Exceeds(
                    line.Value,
                    widest.LargestLiabilities,
                    widest.Assets.Value
                );
        }

        // Whether two independent filings agree exactly on a prior sheet's total assets, hundreds of times this
        // sheet's, and the line is of their size: the totals may then be the figures off (assets of 24,000,000, then
        // 60,000,000 tagged 60,000 beside cash of 20,000,000) though the gap is no scale factor.
        private bool FitsFarLargerPriorAssets(
            BalanceSheetFigure line,
            BalanceSheetFigure assets,
            HashSet<BalanceSheetFigure> refused
        ) =>
            _totals
                .Where(sheet =>
                    sheet.Key.Item2 == assets.Unit
                    && sheet.Key.Item1 < assets.Date
                    && assets.Date.DayNumber - sheet.Key.Item1.DayNumber <= NeighbourReachDays
                )
                .SelectMany(sheet =>
                    sheet
                        .Where(total =>
                            TotalAssets.Contains(Key(total))
                            && !refused.Contains(total)
                            && total.Value >= LowestUnprovenGap * assets.Value
                            && total.Value <= HighestUnprovenGap * assets.Value
                            && Within(line.Value / total.Value, 1m)
                        )
                        .GroupBy(total => total.Value)
                )
                .Any(alike => alike.Any(left => alike.Any(right => Independent(left, right))));

        // Whether the neighbouring sheets put a total this sheet judges by off scale. Liabilities and equity also move
        // a thousand-fold in truth (a shell's first loan, equity crossing zero), so a warning on them alone is
        // disregarded where the two bounding the sheet add up to its total assets, which nothing puts off scale, and
        // every other statement of either fits that sum too.
        private bool NeighboursVeto(
            List<BalanceSheetFigure> column,
            BalanceSheetFigure assets,
            BalanceSheetFigure liabilities,
            BalanceSheetFigure equity,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var warned = column
                .Where(figure =>
                    Totals.Contains(Key(figure))
                    && figure.Value != 0
                    && NeighboursScale(figure, refused)
                )
                .ToList();
            if (warned.Count == 0)
                return false;
            if (
                warned.Exists(total => TotalAssets.Contains(Key(total)))
                || liabilities == null
                || equity == null
                || !column.Exists(figure => StatedAssets.Contains(Key(figure)))
            )
                return true;
            var minority =
                column.Find(figure => MinorityInterest.Contains(Key(figure)))?.Value ?? 0;
            return !WithinRounding(liabilities.Value + equity.Value, assets.Value)
                || _totals[(assets.Date, assets.Unit)]
                    .Where(total => !Refused.ContainsKey(total))
                    .Any(total =>
                        !(
                            TotalAssets.Contains(Key(total))
                                ? WithinRounding(total.Value, assets.Value)
                            : TotalLiabilities.Contains(Key(total))
                                ? WithinRounding(total.Value + equity.Value, assets.Value)
                            : WithinRounding(liabilities.Value + total.Value, assets.Value)
                                || (
                                    ParentEquity.Contains(Key(total))
                                    && WithinRounding(
                                        liabilities.Value + total.Value + minority,
                                        assets.Value
                                    )
                                )
                        )
                    );
        }

        // Refuses each total a line stands far above when the line fits its neighbouring sheets, the total's put it a
        // scale factor low, and the sheet itself mixes the two scales (Hill-Rom's cash of 271.8 and 271,800,000) or
        // states no balancing total while both neighbouring sheets put the total off. Neighbours alone never refuse a
        // total: a company also writes its assets off, and a shell lists. Nor does one total's factor refuse another:
        // each needs a line of its own above it, and equity, which no line bounds, the identity with the two totals
        // refused. Only an asset line opens the question, since a blank-check company's sponsor loan also stands
        // above its totals before its listing.
        private bool RefuseTotalsBelow(
            List<(BalanceSheetFigure Line, List<BalanceSheetFigure> Totals)> over,
            List<BalanceSheetFigure> column,
            bool balanced,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var off =
                new Dictionary<BalanceSheetFigure, (Relation Scale, BalanceSheetFigure Line)>();
            foreach (var total in column.Where(figure => TotalAssets.Contains(Key(figure))))
                Judge(total, AssetLines, AssetLineLimit);
            if (off.Count == 0)
                return false;
            foreach (var total in column.Where(figure => TotalLiabilities.Contains(Key(figure))))
                Judge(total, LiabilityLines, LiabilityLineLimit);

            var offAssets = off.Keys.First(total => TotalAssets.Contains(Key(total)));
            var offLiabilities = off.Keys.FirstOrDefault(total =>
                TotalLiabilities.Contains(Key(total))
            );
            if (offLiabilities != null)
            {
                var scale = off[offAssets].Scale;
                foreach (
                    var equity in column.Where(figure =>
                        Equity.Contains(Key(figure))
                        && off[offLiabilities].Scale.IsScaled(scale)
                        && WithinRounding(figure.Value, offAssets.Value - offLiabilities.Value)
                    )
                )
                {
                    var (relation, references) = Neighbours(equity, refused);
                    if (relation.IsScaled(scale))
                        Refuse(
                            equity,
                            BalanceSheetRule.TotalBelowOwnLine,
                            [offAssets, offLiabilities, .. references]
                        );
                }
            }
            foreach (var (total, (_, line)) in off)
                Refuse(
                    total,
                    BalanceSheetRule.TotalBelowOwnLine,
                    [line, .. Neighbours(total, refused).References]
                );
            return true;

            void Judge(
                BalanceSheetFigure total,
                HashSet<(FactTaxonomy, string)> lines,
                decimal limit
            )
            {
                if (total.Value <= 0)
                    return;
                var (scale, references) = Neighbours(total, refused);
                if (scale is not { Kind: Kind.Scaled, High: false })
                    return;
                var line = over.Select(item => item.Line)
                    .FirstOrDefault(line =>
                        lines.Contains(Key(line))
                        && line.Value > limit * total.Value
                        && Neighbours(line, refused).Relation.Kind != Kind.Scaled
                    );
                if (line == null)
                    return;
                var bothSides =
                    references.Count == 2
                    && references.All(other => Relate(total.Value, other.Value).IsScaled(scale));
                if (MixesScales(column, scale) || (!balanced && bothSides))
                    off[total] = (scale, line);
            }
        }

        // Whether the sheet tags one balance at both scales.
        private static bool MixesScales(List<BalanceSheetFigure> column, Relation scale) =>
            column.Any(figure =>
                Equivalents(figure, column)
                    .Any(other =>
                        Relate(figure.Value, other.Value).IsScaled(scale)
                        && ExactlyScaled(figure.Value, other.Value, scale)
                    )
            );

        // Whether an independent filing states one of this filing's totals alike, at any date, and no filing states
        // any of them a scale factor apart: the filing's totals are then on the issuer's scale. A filer whose every
        // filing is off by one factor vouches for itself all the same; nothing in the facts shows that.
        private bool IsVouched(string accession, string unit)
        {
            if (_contradicted.Contains(accession))
                return false;
            if (_vouched.TryGetValue((accession, unit), out var known))
                return known;
            return _vouched[(accession, unit)] = _figures.Any(total =>
                total.Accession == accession
                && total.Unit == unit
                && total.Value != 0
                && Totals.Contains(Key(total))
                && IsRestated(total)
            );
        }

        // Whether an independent filing states the figure alike for its date.
        private bool IsRestated(BalanceSheetFigure figure) =>
            _statementsOf[figure]
                .Figures.Any(other =>
                    Independent(other, figure)
                    && !Refused.ContainsKey(other)
                    && WithinRounding(other.Value, figure.Value)
                );

        private bool NeighboursScale(
            BalanceSheetFigure total,
            HashSet<BalanceSheetFigure> refused
        ) =>
            Neighbours(total, refused)
                .References.Any(other => Relate(total.Value, other.Value).Kind == Kind.Scaled);

        // Whether two independent statements of the sheet's total agree: total assets, total liabilities and equity,
        // and the sum of total liabilities and equity.
        private static bool Balances(List<BalanceSheetFigure> column)
        {
            var stated = column.Where(figure => StatedAssets.Contains(Key(figure))).ToList();
            var claims = column
                .Where(figure => TotalAssets.Contains(Key(figure)) && !stated.Contains(figure))
                .ToList();
            var sums = column
                .Where(figure => TotalLiabilities.Contains(Key(figure)))
                .SelectMany(liabilities =>
                    column
                        .Where(figure => Equity.Contains(Key(figure)))
                        .Select(equity => liabilities.Value + equity.Value)
                )
                .ToList();
            return stated.Any(assets =>
                    claims.Any(claim => WithinRounding(claim.Value, assets.Value))
                )
                || stated
                    .Concat(claims)
                    .Any(total => sums.Any(sum => WithinRounding(sum, total.Value)));
        }

        // Whether a liability line passes what the sheet's totals allow. Where the sheet states only one of total
        // liabilities and equity this raises a suspicion and refuses nothing.
        private static bool IsAboveTotals(
            BalanceSheetFigure line,
            BalanceSheetFigure assets,
            BalanceSheetFigure liabilities,
            BalanceSheetFigure equity
        )
        {
            if (assets == null)
                return false;
            if (equity == null)
                return liabilities != null
                    && OwnSheetLiabilityLimit.Exceeds(line.Value, liabilities.Value, assets.Value);
            // Assets less equity alone is a difference a wrong equity figure throws off by any amount: the line must
            // then also stand above what bounds an asset line.
            var limit = Math.Max(liabilities?.Value ?? 0, assets.Value - equity.Value);
            return limit > 0
                && line.Value > LiabilityLineLimit * limit
                && (liabilities != null || line.Value > AssetLineLimit * assets.Value);
        }

        // Total assets against total liabilities and equity exactly a scale factor apart: the one its neighbouring
        // sheets show off scale goes when the other's show it right. The sheet's other totals are no part of it.
        private void SettleOwnTotals(
            List<BalanceSheetFigure> assetTotals,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var verdicts = assetTotals.ToDictionary(
                figure => figure,
                figure => Neighbours(figure, refused)
            );
            var right = assetTotals
                .Where(figure => verdicts[figure].Relation.Kind == Kind.Same)
                .ToList();
            foreach (var total in assetTotals.Except(right))
            {
                var named = right
                    .Where(other =>
                        Relate(total.Value, other.Value).IsScaled(verdicts[total].Relation)
                        && ExactlyScaled(total.Value, other.Value)
                    )
                    .ToList();
                if (named.Count > 0)
                    Refuse(
                        total,
                        BalanceSheetRule.TotalBelowOwnLine,
                        [.. named, .. verdicts[total].References]
                    );
                else
                    Suspect(
                        total,
                        BalanceSheetRule.UnresolvedIdentity,
                        assetTotals.Where(other => other != total)
                    );
            }
        }

        // A thousand- or million-fold move against the previous sheet, refused only when a second contradiction
        // names the figure.
        private void JudgeJump(BalanceSheetFigure figure, HashSet<BalanceSheetFigure> settled)
        {
            var previous = Reference(figure, settled, before: true);
            if (previous == null)
                return;
            var jump = Relate(figure.Value, previous.Value);
            if (jump.Kind != Kind.Scaled)
                return;
            var column = _columns[(figure.Accession, figure.Date, figure.Unit)]
                .Where(other => other != figure && !settled.Contains(other))
                .ToList();

            // An equivalent balance that held steady names the jump only at the exact factor: cash may fall a
            // thousandfold beside steady restricted cash (AAON's 13,000 beside 12,078,000), and a filer may leave the
            // previous sheet's figure tagged on the equivalent.
            var equivalent = Equivalents(figure, column)
                .Where(other =>
                    Relate(other.Value, previous.Value).Kind == Kind.Same
                    && Relate(figure.Value, other.Value).IsScaled(jump)
                    && ExactlyScaled(figure.Value, other.Value)
                )
                .Select(other => other.Source)
                .FirstOrDefault();
            if (
                equivalent != null
                && !IsCashRiseWithinAssets(figure, jump, column)
                && IsScaleSupported(previous, figure, settled)
            )
            {
                Refuse(
                    figure,
                    BalanceSheetRule.JumpAgainstEquivalentBalance,
                    [previous, equivalent]
                );
                return;
            }

            // Other filings show the filing off only at other dates, which never refuses a total.
            if (
                !Totals.Contains(Key(figure))
                && _misscaled.TryGetValue(figure.Accession, out var misscaled)
                && misscaled.Scale.IsScaled(jump)
            )
            {
                Refuse(
                    figure,
                    BalanceSheetRule.JumpInMisscaledFiling,
                    [
                        previous,
                        .. misscaled.Disputes.SelectMany(dispute =>
                            dispute.Against.Prepend(dispute.Figure)
                        ),
                    ]
                );
                return;
            }

            Suspect(figure, BalanceSheetRule.UnprovenJump, [previous]);
        }

        // Cash that rose a thousand-fold and still fits the sheet's assets may be right, after a previous sheet and
        // beside an equivalent both tagged a thousand-fold low.
        private static bool IsCashRiseWithinAssets(
            BalanceSheetFigure figure,
            Relation jump,
            List<BalanceSheetFigure> column
        ) =>
            jump.High
            && Cash.Contains(Key(figure))
            && column.Exists(other =>
                TotalAssets.Contains(Key(other)) && figure.Value <= other.Value
            );

        // Whether a third filing bears out the previous figure's scale, stating its balance alike for its date or at
        // its scale for the next sheet before it, and none states it a scale factor apart at either: the previous
        // figure may itself be the one off.
        private bool IsScaleSupported(
            BalanceSheetFigure previous,
            BalanceSheetFigure judged,
            HashSet<BalanceSheetFigure> settled
        )
        {
            var date = _statementsOf[previous];
            var beyond = date
                .Series.Take(date.Index)
                .LastOrDefault(earlier => earlier.ByAuthority.Exists(Stands));
            if (
                beyond != null
                && previous.Date.DayNumber - beyond.Date.DayNumber > NeighbourReachDays
            )
                beyond = null;
            return (
                    date.ByAuthority.Exists(other =>
                        IsThird(other) && WithinRounding(other.Value, previous.Value)
                    )
                    || beyond?.ByAuthority.Exists(other =>
                        IsThird(other) && Relate(other.Value, previous.Value).Kind == Kind.Same
                    ) == true
                )
                && !StatedByThirds(previous.Date)
                    .Concat(beyond == null ? [] : StatedByThirds(beyond.Date))
                    .Any(value => Relate(value, previous.Value).Kind == Kind.Scaled);

            bool Stands(BalanceSheetFigure other) => !settled.Contains(other);

            bool IsThird(BalanceSheetFigure other) =>
                Stands(other)
                && other.Accession != previous.Accession
                && other.Accession != judged.Accession;

            // What every third filing states the balance as at a date, under its own concept or an equivalent one.
            IEnumerable<decimal> StatedByThirds(DateOnly at) =>
                _figures
                    .Where(other =>
                        other.Date == at && other.Unit == previous.Unit && IsThird(other)
                    )
                    .GroupBy(other => other.Accession)
                    .SelectMany(filing =>
                    {
                        var sheet = filing.ToList();
                        return sheet
                            .Where(other => Key(other) == Key(previous))
                            .Select(other => other.Value)
                            .Concat(Equivalents(previous, sheet).Select(other => other.Value));
                    });
        }

        // How a figure stands against its nearest earlier and later sheets within reach: a scale factor off when one
        // says so and neither shows it right, right when one shows it right and neither off.
        private (Relation Relation, List<BalanceSheetFigure> References) Neighbours(
            BalanceSheetFigure figure,
            HashSet<BalanceSheetFigure> refused,
            IReadOnlySet<string> excluded = null
        )
        {
            var references = new[]
            {
                Reference(figure, refused, before: true, excluded),
                Reference(figure, refused, before: false, excluded),
            }
                .Where(reference => reference != null)
                .ToList();
            var relations = references
                .Select(reference => Relate(figure.Value, reference.Value))
                .ToList();
            var scaled = relations.Where(relation => relation.Kind == Kind.Scaled).ToList();
            var same = relations.Any(relation => relation.Kind == Kind.Same);
            if (scaled.Count > 0 && !same && scaled.All(relation => relation.IsScaled(scaled[0])))
                return (scaled[0], references);
            if (same && scaled.Count == 0)
                return (new Relation(Kind.Same), references);
            return (new Relation(Kind.Unknown), references);
        }

        // The balance of the nearest sheet before or after the figure's date within reach, read from its most
        // authoritative filing; none when the filings of that date disagree by a scale factor among themselves.
        private BalanceSheetFigure Reference(
            BalanceSheetFigure figure,
            HashSet<BalanceSheetFigure> refused,
            bool before,
            IReadOnlySet<string> excluded = null
        )
        {
            var statements = _statementsOf[figure];
            var step = before ? -1 : 1;
            for (
                var index = statements.Index + step;
                index >= 0 && index < statements.Series.Count;
                index += step
            )
            {
                var date = statements.Series[index];
                if (Math.Abs(date.Date.DayNumber - figure.Date.DayNumber) > NeighbourReachDays)
                    return null;
                var (empty, reference) = DateReference(date, refused, excluded);
                if (!empty)
                    return reference;
            }
            return null;
        }

        // One date's reference figure, read once per refusal snapshot and exclusion: the figure of the best form,
        // then the latest filed, or none when the date's figures disagree by a scale factor among themselves. Empty
        // when nothing is stated there.
        private (bool Empty, BalanceSheetFigure Reference) DateReference(
            Statements date,
            HashSet<BalanceSheetFigure> refused,
            IReadOnlySet<string> excluded
        )
        {
            var key = (date, refused, excluded);
            if (_references.TryGetValue(key, out var known))
                return known;
            var reference = date.ByAuthority.Find(Stands);
            var result =
                reference == null ? (true, null)
                : date.Scaled.Any(pair => pair.Left.Exists(Stands) && pair.Right.Exists(Stands))
                    ? (false, null)
                : (false, reference);
            _references[key] = result;
            return result;

            bool Stands(BalanceSheetFigure figure) =>
                !refused.Contains(figure) && excluded?.Contains(figure.Accession) != true;
        }

        private void Refuse(
            BalanceSheetFigure figure,
            BalanceSheetRule rule,
            IEnumerable<BalanceSheetFigure> evidence
        ) => Refused.TryAdd(figure, Verdict(figure, rule, evidence));

        private void Suspect(
            BalanceSheetFigure figure,
            BalanceSheetRule rule,
            IEnumerable<BalanceSheetFigure> evidence
        ) => Suspected.Add(Verdict(figure, rule, evidence));

        private static BalanceSheetVerdict Verdict(
            BalanceSheetFigure figure,
            BalanceSheetRule rule,
            IEnumerable<BalanceSheetFigure> evidence
        ) =>
            new(
                figure,
                rule,
                [
                    .. evidence
                        .Distinct<BalanceSheetFigure>(ReferenceEqualityComparer.Instance)
                        .Where(other => other != figure),
                ]
            );
    }
}
