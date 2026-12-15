using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Judges an issuer's consolidated balances, every date of every filing, and refuses the figures that cannot be true:
/// a figure is refused only when a contradiction names it, and every other disagreement stays served as a counted
/// suspicion. Nothing is rescaled or replaced. Pure: the verdicts depend only on the set of figures, never on their
/// order, so the facts that survive do not depend on which filing or lane arrived first.
/// </summary>
/// <remarks>
/// Totals are judged first, each only on a same-date contradiction: another filing stating the date a scale factor
/// apart, once the filing is identified as the off side, or its own line standing far above it while its own sheet and
/// its neighbouring ones show the total is the figure off scale (Hill-Rom's FY2021 10-K tagged total assets of
/// 4,999.1 beside cash of 271,800,000 and a previous sheet of 4,572,700,000). Lines are then judged by their own
/// filing's trusted totals, and last against other filings and their previous sheet, where a thousand- or
/// million-fold jump is refused only with a second contradiction that names the figure.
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

    // Without equity, assets less equity is unknown: a liability line must then pass twice total liabilities and ten
    // times total assets, so an insolvent filer's debt and a line beside a mis-tagged total stay.
    private const decimal LiabilityToLiabilitiesWithoutEquity = 2m;
    private const decimal LiabilityToAssetsWithoutEquity = 10m;

    // Two figures are the same balance within this factor, and a scale factor apart within it of the factor: a
    // balance also moves between two sheets, and filings restate.
    private const decimal Band = 2m;

    // How far two same-date figures may sit from an exact scale factor, beyond rounding, and still be one balance.
    private const decimal ExactScaleTolerance = 0.01m;

    // A sheet more than about a year from another is too far to compare with it.
    private const int NeighbourReachDays = 400;

    // A statement column shows its rounding only when enough other lines state it.
    private const int MinimumGridFigures = 4;
    private const int SmallestGridExponent = 3;
    private const int LargestGridExponent = 9;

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

    private static readonly (FactTaxonomy, string) CashIncludingRestricted = (
        FactTaxonomy.UsGaap,
        "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents"
    );

    // Concepts that state one balance, so a filing's two of them agree. A total and a part of it never do: total
    // borrowings and their current portion, or long-term debt with and without its current portion.
    private static readonly IReadOnlyList<HashSet<(FactTaxonomy, string)>> EquivalentBalances =
    [
        [
            (FactTaxonomy.UsGaap, "CashAndCashEquivalentsAtCarryingValue"),
            CashIncludingRestricted,
            (FactTaxonomy.IfrsFull, "CashAndCashEquivalents"),
        ],
        TotalAssets,
        Equity,
    ];

    /// <summary>The figures refused and the suspicions left served.</summary>
    public static BalanceSheetJudgement Evaluate(IEnumerable<BalanceSheetFigure> figures)
    {
        var judgement = new Judgement(
            figures
                .Where(figure => figure != null && CurrencyUnits.IsCurrency(figure.Unit))
                .GroupBy(figure =>
                    (figure.Taxonomy, figure.Tag, figure.Unit, figure.Date, figure.Accession)
                )
                .Select(same => same.OrderBy(Order, StringComparer.Ordinal).First())
                // The verdicts and their evidence follow this order, never the caller's.
                .OrderBy(Order, StringComparer.Ordinal)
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

    /// <summary>Every concept the evaluator judges or reads a statement column's rounding from.</summary>
    public static IReadOnlyCollection<(FactTaxonomy Taxonomy, string Tag)> ConceptsRead => Judged;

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

    // Two filings stating one date's balance a scale factor apart show the factor exactly, up to the smaller
    // figure's rounding: a merger's restated history or a different balance only lands near one.
    private static bool ExactlyScaled(decimal value, decimal other, Relation relation)
    {
        var (small, large) = relation.High
            ? (Math.Abs(other), Math.Abs(value))
            : (Math.Abs(value), Math.Abs(other));
        var gap = Math.Abs(small * relation.Factor - large);
        return gap <= Math.Max(relation.Factor, large * ExactScaleTolerance);
    }

    private sealed record Dispute(
        BalanceSheetFigure Figure,
        Relation Scale,
        List<BalanceSheetFigure> Against,
        List<BalanceSheetFigure> Agreeing
    );

    private sealed class Judgement(List<BalanceSheetFigure> figures)
    {
        public Dictionary<BalanceSheetFigure, BalanceSheetVerdict> Refused { get; } = [];
        public List<BalanceSheetVerdict> Suspected { get; } = [];

        private readonly Dictionary<
            (FactTaxonomy, string, string),
            SortedDictionary<DateOnly, List<BalanceSheetFigure>>
        > _series = figures
            .GroupBy(figure => (figure.Taxonomy, figure.Tag, figure.Unit))
            .ToDictionary(
                series => series.Key,
                series => new SortedDictionary<DateOnly, List<BalanceSheetFigure>>(
                    series
                        .GroupBy(figure => figure.Date)
                        .ToDictionary(
                            date => date.Key,
                            date => date.OrderBy(Order, StringComparer.Ordinal).ToList()
                        )
                )
            );

        private readonly Dictionary<(string, DateOnly, string), List<BalanceSheetFigure>> _columns =
            figures
                .GroupBy(figure => (figure.Accession, figure.Date, figure.Unit))
                .ToDictionary(
                    column => column.Key,
                    column => column.OrderBy(Order, StringComparer.Ordinal).ToList()
                );

        private readonly Dictionary<
            (List<BalanceSheetFigure>, HashSet<BalanceSheetFigure>, IReadOnlySet<string>),
            (bool, BalanceSheetFigure)
        > _references = [];

        // The filings identified as off by a scale factor, with that factor.
        private readonly Dictionary<string, (Relation Scale, List<Dispute> Disputes)> _misscaled =
        [];

        public void Run()
        {
            // Totals first: other filings, then each filing's own sheet, whose trusted totals then judge its lines.
            var totalDisputes = Disputes(figure => Totals.Contains(Key(figure)));
            var untrusted = Settle(totalDisputes, BalanceSheetRule.TotalAgainstOtherFilings);
            var refusedBefore = new HashSet<BalanceSheetFigure>(Refused.Keys);
            foreach (var column in _columns.Keys.OrderBy(key => key))
            {
                if (!untrusted.Contains(column.Item1) && !_misscaled.ContainsKey(column.Item1))
                    JudgeOwnSheet(column, refusedBefore);
            }

            // Lines last: other filings, then their previous sheet.
            var lineDisputes = Disputes(figure =>
                !Totals.Contains(Key(figure)) && !Refused.ContainsKey(figure)
            );
            Settle(lineDisputes, BalanceSheetRule.LineAgainstOtherFilings);
            var settled = new HashSet<BalanceSheetFigure>(Refused.Keys);
            foreach (var figure in figures.OrderBy(Order, StringComparer.Ordinal))
            {
                if (Judged.Contains(Key(figure)) && !settled.Contains(figure) && figure.Value != 0)
                    JudgeJump(figure, settled);
            }
        }

        private static (FactTaxonomy, string) Key(BalanceSheetFigure figure) =>
            (figure.Taxonomy, figure.Tag);

        // Each filing whose figure for a date another filing states a scale factor apart.
        private List<Dispute> Disputes(Func<BalanceSheetFigure, bool> judged)
        {
            var disputes = new List<Dispute>();
            foreach (var date in _series.Values.SelectMany(series => series.Values))
            {
                var stated = date.Where(figure =>
                        judged(figure)
                        && Judged.Contains(Key(figure))
                        && figure.Value != 0
                        && !Refused.ContainsKey(figure)
                    )
                    .ToList();
                // Sorted by size, so each figure looks only at the figures a scale factor or the same size away: a
                // filer whose hundreds of filings restate one date is read in n log n, not every pair.
                var bySize = stated
                    .Select((figure, index) => (Size: Math.Abs(figure.Value), Index: index))
                    .OrderBy(entry => entry.Size)
                    .ToArray();
                for (var index = 0; index < stated.Count; index++)
                {
                    var figure = stated[index];
                    var size = Math.Abs(figure.Value);
                    var scaled = ScaleFactors
                        .SelectMany(factor =>
                            Near(bySize, size * factor / Band, size * factor * Band)
                                .Concat(Near(bySize, size / factor / Band, size / factor * Band))
                        )
                        .Distinct()
                        .Order()
                        .Select(other => stated[other])
                        .Where(other => other.Accession != figure.Accession)
                        .Select(other =>
                            (Other: other, Relation: Relate(figure.Value, other.Value))
                        )
                        .Where(pair =>
                            pair.Relation.Kind == Kind.Scaled
                            && ExactlyScaled(figure.Value, pair.Other.Value, pair.Relation)
                        )
                        .ToList();
                    if (scaled.Count == 0)
                        continue;
                    var scale = scaled[0].Relation;
                    disputes.Add(
                        new Dispute(
                            figure,
                            scaled.All(pair => pair.Relation.IsScaled(scale))
                                ? scale
                                : new Relation(Kind.Unknown),
                            [.. scaled.Select(pair => pair.Other)],
                            [
                                .. Near(bySize, size / Band, size * Band)
                                    .Order()
                                    .Select(other => stated[other])
                                    .Where(other =>
                                        other.Accession != figure.Accession
                                        && Relate(figure.Value, other.Value).Kind == Kind.Same
                                    ),
                            ]
                        )
                    );
                }
            }
            return disputes;
        }

        // The positions in stated order of the figures whose size lies within [low, high].
        private static IEnumerable<int> Near(
            (decimal Size, int Index)[] bySize,
            decimal low,
            decimal high
        )
        {
            // A hair wider than the bands, so a figure on an edge is left to Relate, which has the last word.
            low *= 0.999m;
            high *= 1.001m;
            var lo = 0;
            var hi = bySize.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (bySize[mid].Size < low)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            for (var at = lo; at < bySize.Length && bySize[at].Size <= high; at++)
                yield return bySize[at].Index;
        }

        // Refuses the disputed figures of each filing the disputes identify as the off side, and returns the filings
        // left in a disagreement nothing settles.
        private HashSet<string> Settle(List<Dispute> disputes, BalanceSheetRule rule)
        {
            var byFiling = disputes
                .GroupBy(dispute => dispute.Figure.Accession)
                .ToDictionary(filing => filing.Key, filing => filing.ToList());
            var refused = new HashSet<BalanceSheetFigure>(Refused.Keys);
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

            foreach (var (accession, filingDisputes) in identified.OrderBy(filing => filing.Key))
            {
                var scale = filingDisputes[0].Scale;
                if (_misscaled.TryGetValue(accession, out var known))
                    _misscaled[accession] = (known.Scale, [.. known.Disputes, .. filingDisputes]);
                else
                    _misscaled[accession] = (scale, filingDisputes);
                foreach (var dispute in filingDisputes)
                    Refuse(dispute.Figure, rule, dispute.Against);
            }

            var unsettled = new HashSet<string>();
            foreach (var (accession, filingDisputes) in byFiling)
            {
                if (identified.ContainsKey(accession))
                    continue;
                // A dispute with a filing identified as the off side is settled for this one too.
                var open = filingDisputes
                    .Where(dispute =>
                        !dispute.Against.Any(other => identified.ContainsKey(other.Accession))
                    )
                    .ToList();
                if (open.Count == 0)
                    continue;
                unsettled.Add(accession);
                foreach (var dispute in open)
                    Suspect(
                        dispute.Figure,
                        BalanceSheetRule.UnresolvedDisagreement,
                        dispute.Against
                    );
            }
            return unsettled;
        }

        // A filing is the off side when its disputes agree on one factor, no filing agrees with it, and filings on the
        // other scale were filed both before and after it: an outlier in its own history. Filings that changed scale
        // at some point and kept it are a change of regime, which no count of filings on either side settles: older
        // filings tagged in thousands outnumber the correct one that follows them as often as the reverse. A filing
        // whose neighbouring sheets show it right while the other side's show that side off is never the off side,
        // and one its totals already showed off by this factor needs nothing more for its lines. Nor is one whose
        // counterparties a third filing puts off by the same factor at another date: the anchors then disagree.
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
            )
                return false;
            var known =
                _misscaled.TryGetValue(accession, out var misscaled)
                && misscaled.Scale.IsScaled(scale);
            var verdicts = NeighbourVerdicts(disputes, refused);
            var contradicted = verdicts.Any(verdict =>
                verdict.Own.Kind == Kind.Same
                && verdict.Others.Any(other => other.Kind == Kind.Scaled)
            );
            if (contradicted)
                return false;
            if (known)
                return true;
            // Another filing stating the same figure makes it group against group, which no count settles.
            if (disputes.Any(dispute => dispute.Agreeing.Count > 0))
                return false;
            var filed = disputes[0].Figure.Filed;
            var others = disputes.SelectMany(dispute => dispute.Against).ToList();
            // Recorded case: Kaanapali Land's only filing in dollars, bracketed by filings in unscaled thousands that a
            // later 10-K in dollars contradicts.
            var anchorsContested = others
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
            if (anchorsContested)
                return false;
            return others.Any(other => other.Filed < filed)
                && others.Any(other => other.Filed > filed);
        }

        // Each disputed figure and its counterparties against their neighbouring sheets, read from filings outside
        // the dispute: a filing off scale throughout would otherwise vouch for itself.
        private List<(Relation Own, List<Relation> Others)> NeighbourVerdicts(
            List<Dispute> disputes,
            HashSet<BalanceSheetFigure> refused
        ) =>
            disputes
                .Select(dispute =>
                {
                    var parties = dispute
                        .Against.Select(other => other.Accession)
                        .Append(dispute.Figure.Accession)
                        .ToHashSet();
                    return (
                        Own: Neighbours(dispute.Figure, refused, parties).Relation,
                        Others: dispute
                            .Against.Select(other => Neighbours(other, refused, parties).Relation)
                            .ToList()
                    );
                })
                .ToList();

        // A filing's lines against its own totals at one date. A line far above them is refused, unless the
        // neighbouring sheets show the totals are the figures off scale while the line is not: then the totals are
        // refused, and the line, no longer judged by them, stays.
        private void JudgeOwnSheet(
            (string, DateOnly, string) key,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var column = _columns[key].Where(figure => !refused.Contains(figure)).ToList();
            var assetTotals = column
                .Where(figure => TotalAssets.Contains(Key(figure)) && figure.Value > 0)
                .ToList();
            var liabilityTotals = column
                .Where(figure => TotalLiabilities.Contains(Key(figure)) && figure.Value > 0)
                .ToList();
            var equities = column.Where(figure => Equity.Contains(Key(figure))).ToList();
            if (
                assetTotals.Any(left =>
                    assetTotals.Any(right => Relate(left.Value, right.Value).Kind == Kind.Scaled)
                )
            )
            {
                // Total assets and total liabilities and equity a scale factor apart: one of them is off.
                SettleOwnTotals(assetTotals, column, refused);
                return;
            }

            var assets = assetTotals.MaxBy(figure => figure.Value);
            var liabilities = liabilityTotals.MaxBy(figure => figure.Value);
            var equity = equities.MinBy(figure => figure.Value);
            var over =
                new List<(
                    BalanceSheetFigure Line,
                    BalanceSheetFigure Total,
                    List<BalanceSheetFigure> Totals
                )>();
            foreach (var line in column.Where(figure => figure.Value > 0))
            {
                if (
                    AssetLines.Contains(Key(line))
                    && assets != null
                    && line.Value > AssetLineLimit * assets.Value
                )
                    over.Add((line, assets, [assets]));
                else if (
                    LiabilityLines.Contains(Key(line))
                    && LiabilityAboveTotals(line, assets, liabilities, equity) is { } total
                )
                    over.Add(
                        (
                            line,
                            total,
                            [
                                .. new[] { assets, liabilities, equity }.Where(figure =>
                                    figure != null
                                ),
                            ]
                        )
                    );
            }
            if (over.Count == 0)
                return;

            // The totals are off when their neighbouring sheets put them a scale factor low and the line's do not. Only
            // an asset line shows it: a blank-check company's sponsor loan also stands above its totals before its
            // listing, and those grow a thousandfold the next quarter.
            var offTotals = over.Where(item =>
                    AssetLines.Contains(Key(item.Line))
                    && Neighbours(item.Total, refused).Relation
                        is { Kind: Kind.Scaled, High: false }
                    && Neighbours(item.Line, refused).Relation.Kind != Kind.Scaled
                )
                .ToList();
            var balanced = Balances(column);
            if (
                offTotals.Count > 0
                && TotalIsProvenOff(offTotals[0].Total, column, balanced, refused)
            )
            {
                var scale = Neighbours(offTotals[0].Total, refused).Relation;
                foreach (var total in column.Where(figure => Totals.Contains(Key(figure))))
                {
                    var neighbours = Neighbours(total, refused);
                    if (neighbours.Relation.IsScaled(scale))
                        Refuse(
                            total,
                            BalanceSheetRule.TotalBelowOwnLine,
                            [offTotals[0].Line, .. neighbours.References]
                        );
                }
                return;
            }
            foreach (var (line, total, totals) in over)
            {
                // A total its neighbouring sheets put off scale names neither itself nor the line. One no second
                // total balances may be a part of the sheet (Cambell's 10-K tags its non-current 2,625 as assets
                // beside cash of 37,978), and one another filing contradicts may be a slip (Gold Rock's 10-K states
                // 52,121 where another filing states 152,121).
                if (
                    !balanced
                    || totals.Any(ContradictedElsewhere)
                    || Neighbours(total, refused).Relation.Kind == Kind.Scaled
                )
                    Suspect(line, BalanceSheetRule.UnresolvedIdentity, totals);
                else
                    Refuse(line, BalanceSheetRule.LineAboveOwnTotal, totals);
            }
        }

        // Neighbouring dates alone never refuse a total: a company also writes its assets off, and a shell lists.
        // The total must also break its statement's rounding, stand in a sheet that tags one balance at both scales
        // (Hill-Rom's cash of 271.8 and 271,800,000), or break a sheet that states no balancing total while both
        // neighbouring sheets put it off.
        private bool TotalIsProvenOff(
            BalanceSheetFigure total,
            List<BalanceSheetFigure> column,
            bool balanced,
            HashSet<BalanceSheetFigure> refused
        )
        {
            var (scale, references) = Neighbours(total, refused);
            var bothSides =
                references.Count == 2
                && references.All(other => Relate(total.Value, other.Value).IsScaled(scale));
            return OffGrid(total, column.Where(other => !Totals.Contains(Key(other))).ToList())
                    != null
                || EquivalentBalances.Any(group =>
                {
                    var same = column.Where(figure => group.Contains(Key(figure))).ToList();
                    return same.Any(left =>
                        same.Any(right =>
                            Relate(left.Value, right.Value).IsScaled(scale)
                            && ExactlyScaled(left.Value, right.Value, scale)
                        )
                    );
                })
                || (!balanced && bothSides);
        }

        // Whether another filing states a total of the same date at a different size.
        private bool ContradictedElsewhere(BalanceSheetFigure total) =>
            _series[(total.Taxonomy, total.Tag, total.Unit)]
                [total.Date]
                .Any(other =>
                    other.Accession != total.Accession
                    && !Refused.ContainsKey(other)
                    && Relate(total.Value, other.Value).Kind != Kind.Same
                );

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

        private static bool WithinRounding(decimal value, decimal other) =>
            Math.Abs(value - other) <= Math.Abs(other) * ExactScaleTolerance;

        // The total a liability line passes, or null when it stays within its limit.
        private static BalanceSheetFigure LiabilityAboveTotals(
            BalanceSheetFigure line,
            BalanceSheetFigure assets,
            BalanceSheetFigure liabilities,
            BalanceSheetFigure equity
        )
        {
            if (assets != null && equity != null)
            {
                var assetsLessEquity = assets.Value - equity.Value;
                var stated = liabilities?.Value ?? 0;
                var limit = Math.Max(stated, assetsLessEquity);
                if (limit <= 0 || line.Value <= LiabilityLineLimit * limit)
                    return null;
                // Without stated total liabilities, assets less equity is a difference a wrong equity figure throws
                // off by any amount: the line must then also stand above what bounds an asset line.
                if (liabilities == null && line.Value <= AssetLineLimit * assets.Value)
                    return null;
                return liabilities != null && stated >= assetsLessEquity ? liabilities : assets;
            }
            return
                assets != null
                && liabilities != null
                && line.Value > LiabilityToLiabilitiesWithoutEquity * liabilities.Value
                && line.Value > LiabilityToAssetsWithoutEquity * assets.Value
                ? liabilities
                : null;
        }

        // Total assets against total liabilities and equity a scale factor apart: the one its neighbouring sheets
        // show off scale goes when the other's show it right.
        private void SettleOwnTotals(
            List<BalanceSheetFigure> assetTotals,
            List<BalanceSheetFigure> column,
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
            var off = assetTotals
                .Where(figure => verdicts[figure].Relation.Kind == Kind.Scaled)
                .ToList();
            if (right.Count == 0 || off.Count == 0)
            {
                foreach (var figure in assetTotals)
                    Suspect(
                        figure,
                        BalanceSheetRule.UnresolvedIdentity,
                        assetTotals.Where(other => other != figure).ToList()
                    );
                return;
            }
            var scale = verdicts[off[0]].Relation;
            foreach (var total in column.Where(figure => Totals.Contains(Key(figure))))
            {
                var neighbours = verdicts.TryGetValue(total, out var known)
                    ? known
                    : Neighbours(total, refused);
                if (
                    neighbours.Relation.IsScaled(scale)
                    && Relate(total.Value, right[0].Value).Kind != Kind.Same
                )
                    Refuse(
                        total,
                        BalanceSheetRule.TotalBelowOwnLine,
                        [.. right, .. neighbours.References]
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

            var equivalent = EquivalentBalances
                .Where(group => group.Contains(Key(figure)))
                .SelectMany(group => column.Where(other => group.Contains(Key(other))))
                .FirstOrDefault(other => Relate(other.Value, previous.Value).Kind == Kind.Same);
            if (equivalent != null && NamesTheJump(figure, equivalent, column))
            {
                Refuse(
                    figure,
                    BalanceSheetRule.JumpAgainstEquivalentBalance,
                    [previous, equivalent]
                );
                return;
            }

            // The previous sheet may be the one off: the balance it implies must fit this sheet's own assets.
            var sheetTotals = column.Where(other => TotalAssets.Contains(Key(other))).ToList();
            var fits =
                sheetTotals.Count == 0
                || Math.Abs(figure.Value) * jump.Factor <= sheetTotals.Max(other => other.Value);
            if (!jump.High && fits && OffGrid(figure, column) is { } grid)
            {
                Refuse(figure, BalanceSheetRule.JumpOffStatementPrecision, [previous, .. grid]);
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
                        .. misscaled
                            .Disputes.SelectMany(dispute => dispute.Against.Prepend(dispute.Figure))
                            .Distinct(),
                    ]
                );
                return;
            }

            Suspect(figure, BalanceSheetRule.UnprovenJump, [previous]);
        }

        // An equivalent balance that held steady names the jump only where the two cannot both be true. Cash may fall
        // a thousandfold beside steady restricted cash (AAON's 13,000 beside 12,078,000), and equity may be raised
        // for one class of holder: the gap must be the exact factor, an order the two can never take, or a figure off
        // its statement's rounding.
        private static bool NamesTheJump(
            BalanceSheetFigure figure,
            BalanceSheetFigure equivalent,
            List<BalanceSheetFigure> column
        )
        {
            var relation = Relate(figure.Value, equivalent.Value);
            return TotalAssets.Contains(Key(figure))
                || (
                    relation.Kind == Kind.Scaled
                    && ExactlyScaled(figure.Value, equivalent.Value, relation)
                )
                || (Key(figure) == CashIncludingRestricted && figure.Value < equivalent.Value)
                || (
                    Math.Abs(figure.Value) < Math.Abs(equivalent.Value)
                    && OffGrid(figure, column) != null
                );
        }

        // The column's other statement lines when every one of them is rounded to a power of ten of a thousand or
        // more and the figure is not: a statement presents all its lines at one rounding.
        private static List<BalanceSheetFigure> OffGrid(
            BalanceSheetFigure figure,
            List<BalanceSheetFigure> column
        )
        {
            var lines = column
                .Where(other => StatementConcepts.Contains(Key(other)) && other.Value != 0)
                .ToList();
            if (lines.Count < MinimumGridFigures)
                return null;
            for (var exponent = LargestGridExponent; exponent >= SmallestGridExponent; exponent--)
            {
                var step = Pow10(exponent);
                if (lines.All(other => other.Value % step == 0))
                    return figure.Value % step != 0 ? lines : null;
            }
            return null;
        }

        private static decimal Pow10(int exponent)
        {
            var result = 1m;
            for (var i = 0; i < exponent; i++)
                result *= 10m;
            return result;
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
            var series = _series[(figure.Taxonomy, figure.Tag, figure.Unit)];
            var dates = before
                ? series.Keys.Where(date => date < figure.Date).Reverse()
                : series.Keys.Where(date => date > figure.Date);
            foreach (var date in dates)
            {
                if (Math.Abs(date.DayNumber - figure.Date.DayNumber) > NeighbourReachDays)
                    return null;
                var (empty, reference) = DateReference(series[date], refused, excluded);
                if (!empty)
                    return reference;
            }
            return null;
        }

        // One date's reference figure, read once per refusal snapshot and exclusion: the figure of the best form,
        // then the latest filed, or none when the date's figures disagree by a scale factor among themselves. Empty
        // when nothing is stated there.
        private (bool Empty, BalanceSheetFigure Reference) DateReference(
            List<BalanceSheetFigure> date,
            HashSet<BalanceSheetFigure> refused,
            IReadOnlySet<string> excluded
        )
        {
            var key = (date, refused, excluded);
            if (_references.TryGetValue(key, out var known))
                return known;
            var stated = date.Where(other =>
                    !refused.Contains(other)
                    && other.Value != 0
                    && excluded?.Contains(other.Accession) != true
                )
                .ToList();
            var bySize = stated
                .Select((figure, index) => (Size: Math.Abs(figure.Value), Index: index))
                .OrderBy(entry => entry.Size)
                .ToArray();
            var disagree = stated.Any(left =>
                ScaleFactors
                    .SelectMany(factor =>
                        Near(
                            bySize,
                            Math.Abs(left.Value) * factor / Band,
                            Math.Abs(left.Value) * factor * Band
                        )
                    )
                    .Any(right => Relate(left.Value, stated[right].Value).Kind == Kind.Scaled)
            );
            var result =
                stated.Count == 0 ? (true, null)
                : disagree ? (false, null)
                : (
                    false,
                    stated
                        .OrderBy(other => FinancialFactSourcePriority.Rank(other.Form))
                        .ThenByDescending(other => other.Filed)
                        .ThenByDescending(other => other.Accession, StringComparer.Ordinal)
                        .First()
                );
            _references[key] = result;
            return result;
        }

        private void Refuse(
            BalanceSheetFigure figure,
            BalanceSheetRule rule,
            IEnumerable<BalanceSheetFigure> evidence
        )
        {
            if (!Refused.ContainsKey(figure))
                Refused[figure] = new BalanceSheetVerdict(
                    figure,
                    rule,
                    [.. evidence.Distinct().Where(other => other != figure)]
                );
        }

        private void Suspect(
            BalanceSheetFigure figure,
            BalanceSheetRule rule,
            IEnumerable<BalanceSheetFigure> evidence
        ) =>
            Suspected.Add(
                new BalanceSheetVerdict(
                    figure,
                    rule,
                    [.. evidence.Distinct().Where(other => other != figure)]
                )
            );
    }
}
