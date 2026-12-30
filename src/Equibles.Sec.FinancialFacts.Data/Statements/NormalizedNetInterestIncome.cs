using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Normalized net interest income selection for the <c>net-interest-income</c> alias. Reuses the exact
/// <see cref="BankSumEvidence"/> gross-as-net veto and disproved-repeat exclusion: when a filing tags gross
/// interest income under <c>InterestIncomeExpenseNet</c>, prefers an eligible direct net figure matching the
/// exact span and reconciled amount; otherwise derives and marks normalized net solely from that same filing's
/// complete, unambiguous arithmetic. An annual partition veto requires separate proof for each replacement.
/// </summary>
public static class NormalizedNetInterestIncome
{
    public const string Alias = BankTopLine.NetInterestIncomeAlias;

    /// <summary>Basis shown on statement tables for a filing's normalized net derived from gross less interest expense.</summary>
    public const string DerivedBasis = "Calculated";

    /// <summary>Marker shown beside a derived normalized net figure in fact histories and comparisons.</summary>
    public const string DerivedMarker = "(calculated)";

    /// <summary>Footnote explaining a derived normalized net interest figure.</summary>
    public const string DerivedNote =
        "Net interest income is derived from the same filing's tagged interest income less interest expense, "
        + "confirmed by interest income after provision plus provision for credit losses.";

    /// <summary>Shorter note for summary cards.</summary>
    public const string DerivedCardNote =
        "Net interest income is derived from the same filing's interest income less interest expense.";

    /// <summary>Explanation of a fourth quarter confirmed against the annual and nine-month figures.</summary>
    public const string AnnualPartitionNote =
        "Fourth-quarter net interest income is calculated as annual net interest income less the first nine months. "
        + "That amount agrees with fourth-quarter interest income less interest expense.";

    /// <summary>Shorter note for the calculated fourth quarter.</summary>
    public const string AnnualPartitionCardNote =
        "Fourth-quarter net interest income is calculated from the annual and nine-month figures.";

    /// <summary>The seven us-gaap tags whose consolidated facts prove or veto a mistagged net interest column.</summary>
    public static IReadOnlyList<string> EvidenceTags => BankSumEvidence.NetInterestEvidenceTags;

    /// <summary>The (taxonomy, tag) pairs for callers that resolve concepts by pair.</summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> EvidencePairs { get; } =
    [.. BankSumEvidence.NetInterestEvidenceTags.Select(tag => (FactTaxonomy.UsGaap, tag))];

    /// <summary>True when <paramref name="concepts"/> is the net-interest-income alias.</summary>
    public static bool IsNetInterestIncome(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    ) =>
        FinancialConceptAliases.TryResolve(Alias, out var netInterest)
        && ReferenceEquals(netInterest, concepts);

    /// <summary>
    /// True when <paramref name="fact"/> (or a copy restamped from it at the same value) is a normalized net
    /// interest figure derived from a filing's gross interest less interest expense.
    /// </summary>
    public static bool IsDerived(FinancialFact fact) => fact is { IsNormalizedNetInterest: true };

    /// <summary>Whether the normalized net is a fourth quarter verified using several filings.</summary>
    public static bool IsAnnualPartitionCalculation(FinancialFact fact) =>
        IsDerived(fact) && fact.WorkedOutFrom != null;

    internal static bool UsesCalculation(FinancialFact fact) =>
        IsDerived(fact) || fact?.WorkedOutFrom?.Any(UsesCalculation) == true;

    /// <summary>
    /// Normalize <paramref name="lineFacts"/> using the issuer's consolidated <paramref name="evidence"/> over
    /// <see cref="EvidenceTags"/> (scoped to the caller's knowledge date). Non-net-interest facts and
    /// dimensional facts pass through untouched.
    /// </summary>
    public static Reading Read(
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> evidence,
        IReadOnlySet<Guid> netInterestConceptIds = null,
        DocumentType formFilter = null
    )
    {
        if (lineFacts == null || lineFacts.Count == 0)
            return Unchanged([]);
        if (evidence == null || evidence.Count == 0)
            return Unchanged(lineFacts);
        return ReadCore(
            lineFacts,
            new BankSumEvidence(evidence),
            netInterestConceptIds,
            formFilter
        );
    }

    /// <summary>
    /// Overload for callers holding evidence facts keyed by concept id (such as chart, matrix, series and
    /// screener providers).
    /// </summary>
    public static Reading Read(
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> evidenceConcepts,
        IReadOnlySet<Guid> netInterestConceptIds = null,
        DocumentType formFilter = null
    )
    {
        if (lineFacts == null || lineFacts.Count == 0)
            return Unchanged([]);
        if (
            evidence == null
            || evidence.Count == 0
            || evidenceConcepts == null
            || evidenceConcepts.Count == 0
        )
            return Unchanged(lineFacts);
        var tagged = new List<(string Tag, FinancialFact Fact)>();
        foreach (var fact in evidence)
            if (
                evidenceConcepts.TryGetValue(fact.FinancialConceptId, out var concept)
                && concept.Taxonomy == FactTaxonomy.UsGaap
                && !IsDerived(fact)
            )
                tagged.Add((concept.Tag, fact));
        return tagged.Count == 0
            ? Unchanged(lineFacts)
            : ReadCore(lineFacts, new BankSumEvidence(tagged), netInterestConceptIds, formFilter);
    }

    /// <summary>
    /// Normalize <paramref name="lineFacts"/> using a <see cref="BankSumProof"/> already loaded for the same
    /// issuer(s) and knowledge date, avoiding a duplicate evidence query.
    /// </summary>
    public static Reading Read(
        IReadOnlyCollection<FinancialFact> lineFacts,
        BankSumProof proof,
        IReadOnlySet<Guid> netInterestConceptIds = null,
        DocumentType formFilter = null
    ) =>
        lineFacts == null || lineFacts.Count == 0 ? Unchanged([])
        : proof?.RawEvidence is not { GrossColumns.Count: > 0 } evidence ? Unchanged(lineFacts)
        : ReadCore(lineFacts, evidence, netInterestConceptIds, formFilter);

    /// <summary>A reading that changed nothing.</summary>
    public static Reading Unchanged(IReadOnlyCollection<FinancialFact> facts)
    {
        var list = facts == null ? new List<FinancialFact>() : [.. facts];
        var derived = list.Where(IsDerived)
            .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        return new Reading(list, derived, new HashSet<RevenuePeriod>());
    }

    /// <summary>
    /// The line's facts after normalization, the derived normalized net copies among them (by reference),
    /// and the exact spans withheld due to irresolvable conflict or missing proof for a vetoed number.
    /// </summary>
    public sealed record Reading(
        List<FinancialFact> Facts,
        IReadOnlySet<FinancialFact> Derived,
        IReadOnlySet<RevenuePeriod> WithheldPeriods
    )
    {
        /// <summary>
        /// Concept ids governed by this reading; null when a caller did not scope by concept id.
        /// When populated, <see cref="WithholdsDerivedPeriod"/> withholds only derived rows belonging
        /// to those concepts so unrelated lines on a mixed statement remain untouched.
        /// </summary>
        public IReadOnlySet<Guid> ConceptIds { get; init; }

        /// <summary>
        /// True when <paramref name="fact"/> is a derived normalized net copy, restamped from one, or a
        /// worked-out quarter/half-year that used one as an input (<see cref="FinancialFact.WorkedOutFrom"/>).
        /// </summary>
        public bool IncludesDerived(FinancialFact fact)
        {
            if (fact == null)
                return false;
            if (IsDerived(fact) || Derived.Contains(fact))
                return true;
            return fact.WorkedOutFrom is { } inputs && inputs.Any(IncludesDerived);
        }

        /// <summary>
        /// True when <paramref name="fact"/> is a worked-out (derived-quarter/half-year) row covering a
        /// period withheld by this reading (or derived from a withheld intermediate row).
        /// </summary>
        public bool WithholdsDerivedPeriod(FinancialFact fact)
        {
            if (fact == null || WithheldPeriods.Count == 0)
                return false;
            if (
                ConceptIds is { Count: > 0 } concepts
                && !concepts.Contains(fact.FinancialConceptId)
                && !concepts.Contains(fact.AliasRankConceptId)
            )
                return false;
            if (fact.WorkedOutFrom == null && !StatementQuarterDerivation.IsDerived(fact))
                return false;
            var period = RevenuePeriod.Of(fact);
            if (WithheldPeriods.Any(withheld => withheld.IsSamePeriodAs(period)))
                return true;
            return fact.WorkedOutFrom is { } inputs && inputs.Any(WithholdsDerivedPeriod);
        }

        /// <summary>Drops worked-out rows that would silently fill a period withheld by this reading.</summary>
        public List<FinancialFact> FilterDerived(List<FinancialFact> rows) =>
            WithheldPeriods.Count == 0 || rows == null
                ? rows
                : rows.FindAll(row => !WithholdsDerivedPeriod(row));
    }

    private enum ColumnDecision
    {
        Direct,
        DropForDirect,
        Derive,
        DropUnproved,
        DropRepeat,
        DropConflict,
    }

    private sealed record EvaluatedColumn(
        Column Column,
        ColumnDecision Decision,
        decimal? Amount,
        decimal? ExpectedNet,
        bool RepeatContradicts,
        IReadOnlyList<FinancialFact> DirectWitnesses,
        ProvenGrossColumn Proven
    )
    {
        public IReadOnlyList<FinancialFact> PartitionInputs { get; init; }
    }

    private static Reading ReadCore(
        IReadOnlyCollection<FinancialFact> lineFacts,
        BankSumEvidence evidence,
        IReadOnlySet<Guid> netInterestConceptIds,
        DocumentType formFilter
    )
    {
        if (evidence.GrossColumns.Count == 0)
            return Unchanged(lineFacts);

        bool IsTarget(FinancialFact fact) =>
            (
                netInterestConceptIds == null
                || netInterestConceptIds.Contains(fact.FinancialConceptId)
            )
            && FiledBankRevenue.IsFiled(fact)
            && !IsDerived(fact);

        var targets = lineFacts.Where(IsTarget).ToList();
        if (targets.Count == 0)
            return Unchanged(lineFacts);

        bool MatchesForm(Column c) =>
            formFilter == null || StatementTableForms.Filed(c.Form) == formFilter;

        var partitionVersions =
            evidence.GrossInterestPartitions.Count == 0
                ? null
                : evidence.RawNetInterest.Keys.Where(MatchesForm).ToLookup(c => c.Period);

        // Eligible direct net columns indexed by EXACT (IssuerId, Unit, Start, End): a row starting one
        // day later has a different PeriodStart and is never treated as direct for this span.
        var directByExactPeriod =
            new Dictionary<
                RevenuePeriod,
                List<(Column Column, decimal Amount, List<FinancialFact> Facts)>
            >();
        var allDirect = new List<(Column Column, decimal Amount)>();
        foreach (var (column, facts) in evidence.RawNetInterest)
        {
            if (
                evidence.GrossColumns.Contains(column)
                || !CurrencyUnits.IsCurrency(column.Period.Unit)
                || !MatchesForm(column)
                || evidence.RawNetInterestAmount(column) is not { } amount
            )
                continue;
            allDirect.Add((column, amount));
            if (!directByExactPeriod.TryGetValue(column.Period, out var bucket))
            {
                bucket = [];
                directByExactPeriod[column.Period] = bucket;
            }
            bucket.Add((column, amount, facts));
        }

        bool HasInterveningDifferentDirect(
            Column directCol,
            Column grossCol,
            decimal expectedNet
        ) =>
            allDirect.Any(other =>
                other.Amount != expectedNet
                && other.Column.Period.IsSamePeriodAs(grossCol.Period)
                && StrictlyOutranks(other.Column, directCol)
                && StrictlyOutranks(grossCol, other.Column)
            );

        // Columns with >1 distinct NetInterest value where at least one value is a proven gross amount for the period.
        var conflictedColumns = new HashSet<Column>();
        foreach (var (column, facts) in evidence.RawNetInterest)
        {
            if (
                evidence.GrossColumns.Contains(column)
                || evidence.RawNetInterestAmount(column) != null
            )
                continue;
            if (
                facts.Any(f =>
                    evidence.ProvenGross.Values.Any(p =>
                        p.Column.Period.IsSamePeriodAs(column.Period) && p.Tagged == f.Value
                    )
                )
            )
                conflictedColumns.Add(column);
        }

        var evaluated = new Dictionary<Column, EvaluatedColumn>();
        foreach (var column in evidence.RawNetInterest.Keys.Where(MatchesForm))
        {
            if (conflictedColumns.Contains(column))
            {
                evaluated[column] = new(
                    column,
                    ColumnDecision.DropConflict,
                    null,
                    null,
                    true,
                    [],
                    null
                );
                continue;
            }
            if (evidence.ProvenGross.TryGetValue(column, out var proven))
            {
                // Only an exact-span direct figure filed on or before this column (with no intervening
                // disagreeing direct figure between them) can replace this filing without losing the
                // earliest provable date for as-originally-reported reads or letting an older figure win.
                var exactDirect = directByExactPeriod.TryGetValue(column.Period, out var matches)
                    ? matches
                        .Where(d =>
                            d.Amount == proven.ReconciledNet
                            && d.Column.Rank <= column.Rank
                            && d.Column.Filed <= column.Filed
                            && !HasInterveningDifferentDirect(
                                d.Column,
                                column,
                                proven.ReconciledNet
                            )
                        )
                        .SelectMany(d => d.Facts)
                        .ToList()
                    : [];
                if (exactDirect.Count > 0)
                    evaluated[column] = new(
                        column,
                        ColumnDecision.DropForDirect,
                        null,
                        proven.ReconciledNet,
                        false,
                        exactDirect,
                        proven
                    );
                else if (proven.CanDerive)
                    evaluated[column] = new(
                        column,
                        ColumnDecision.Derive,
                        proven.ReconciledNet,
                        proven.ReconciledNet,
                        false,
                        [],
                        proven
                    );
                else
                    // Multi-provision ambiguity or non-currency: preserve exclusion without deriving.
                    evaluated[column] = new(
                        column,
                        ColumnDecision.DropUnproved,
                        null,
                        proven.ReconciledNet,
                        false,
                        [],
                        proven
                    );
                continue;
            }
            if (evidence.DisprovedBy.TryGetValue(column, out var provers))
            {
                var impliedNets = provers.Select(p => p.ReconciledNet).Distinct().ToList();
                var expected = impliedNets.Count == 1 ? impliedNets[0] : (decimal?)null;
                var contradicts =
                    expected == null
                    || (
                        evidence.Amount(column, InterestExpense) is > 0m and var exp
                        && evidence.RawNetInterestAmount(column) - exp != expected.Value
                    )
                    || (
                        evidence.Amount(column, AfterProvision) is { } after
                        && evidence.Amount(column, Provision) is { } prov
                        && after + prov != expected.Value
                    );
                evaluated[column] = new(
                    column,
                    ColumnDecision.DropRepeat,
                    null,
                    expected,
                    contradicts,
                    [],
                    null
                );
                continue;
            }
            if (evidence.GrossInterestPartitions.TryGetValue(column, out var block))
            {
                evaluated[column] = EvaluatePartition(
                    evidence,
                    partitionVersions,
                    column,
                    block,
                    MatchesForm
                );
                continue;
            }
            if (evidence.RawNetInterestAmount(column) is { } direct)
                evaluated[column] = new(
                    column,
                    ColumnDecision.Direct,
                    direct,
                    null,
                    false,
                    [],
                    null
                );
        }

        // Group columns sharing (IssuerId, Unit) into connected period clusters via IsSamePeriodAs
        // so same-authority conflicts and superseding unproved vetoes are judged per period.
        var withheldColumns = new HashSet<Column>();
        var withheldPeriods = new HashSet<RevenuePeriod>();
        foreach (var cluster in PeriodClusters(evaluated.Values))
        {
            if (
                !cluster.Any(e =>
                    e.Decision
                        is ColumnDecision.DropForDirect
                            or ColumnDecision.Derive
                            or ColumnDecision.DropUnproved
                            or ColumnDecision.DropRepeat
                            or ColumnDecision.DropConflict
                )
            )
                continue;

            var survivors = cluster
                .Where(e => e.Decision is ColumnDecision.Direct or ColumnDecision.Derive)
                .ToList();
            if (survivors.Count == 0)
            {
                foreach (var item in cluster)
                    withheldPeriods.Add(item.Column.Period);
                continue;
            }

            // Include DropForDirect alongside Direct and Derive when judging authority and same-day
            // ties: a later filing reconciling to an earlier direct amount still carries its own filing
            // authority and must conflict with an equally authoritative filing stating a different amount.
            static decimal? ResolvedAmount(EvaluatedColumn item) =>
                item.Decision is ColumnDecision.Direct or ColumnDecision.Derive ? item.Amount
                : item.Decision == ColumnDecision.DropForDirect ? item.ExpectedNet
                : null;

            var authoritative = cluster.Where(e => ResolvedAmount(e) != null).ToList();
            var bestAuthority = authoritative
                .OrderBy(e => e.Column.Rank)
                .ThenByDescending(e => e.Column.Filed)
                .First();
            var bestAmount = ResolvedAmount(bestAuthority).Value;
            var tiedAtBest = authoritative
                .Where(e =>
                    e.Column.Rank == bestAuthority.Column.Rank
                    && e.Column.Filed == bestAuthority.Column.Filed
                )
                .ToList();
            // Irresolvable conflict: two different amounts at the same authoritative rank and filing date.
            var sameAuthorityConflict = tiedAtBest.Select(ResolvedAmount).Distinct().Count() > 1;
            var bestSurvivor = survivors
                .OrderBy(e => e.Column.Rank)
                .ThenByDescending(e => e.Column.Filed)
                .First();
            var survivorDisagrees = bestSurvivor.Amount != bestAmount;
            // Conflicted column or superseding unproved/repeat veto contradicting the winning authority.
            var supersedingConflict = cluster.Any(e =>
                e.Decision
                    is ColumnDecision.DropConflict
                        or ColumnDecision.DropRepeat
                        or ColumnDecision.DropUnproved
                && OutranksOrTies(e.Column, bestAuthority.Column)
                && (
                    e.Decision == ColumnDecision.DropConflict
                    || e.RepeatContradicts
                    || e.ExpectedNet != bestAmount
                )
            );
            if (sameAuthorityConflict || survivorDisagrees || supersedingConflict)
            {
                foreach (var item in cluster)
                {
                    withheldColumns.Add(item.Column);
                    withheldPeriods.Add(item.Column.Period);
                }
            }
        }

        // Materialize normalized output while preserving non-target and dimensional facts untouched.
        var presentDirectColumns = targets
            .Select(f => new Column(f))
            .Where(c =>
                evaluated.TryGetValue(c, out var e)
                && e.Decision == ColumnDecision.Direct
                && !withheldColumns.Contains(c)
            )
            .ToHashSet();

        var result = new List<FinancialFact>(lineFacts.Count);
        var derivedSet = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var addedDirectWitnesses =
            new HashSet<(Column Column, int FiscalYear, SecFiscalPeriod FiscalPeriod)>();
        var addedPartitionQuarters = new HashSet<Column>();

        foreach (var fact in lineFacts)
        {
            if (IsDerived(fact))
            {
                derivedSet.Add(fact);
                result.Add(fact);
                continue;
            }
            if (!IsTarget(fact))
            {
                result.Add(fact);
                continue;
            }
            var column = new Column(fact);
            if (withheldColumns.Contains(column))
                continue;
            if (!evaluated.TryGetValue(column, out var decision))
            {
                result.Add(fact);
                continue;
            }
            switch (decision.Decision)
            {
                case ColumnDecision.Direct:
                    result.Add(fact);
                    break;
                case ColumnDecision.Derive:
                {
                    if (decision.PartitionInputs != null && !addedPartitionQuarters.Add(column))
                        break;
                    var derived =
                        decision.PartitionInputs == null
                            ? MakeDerived(fact, decision.Proven)
                            : MakePartitionQuarter(
                                fact,
                                decision,
                                evidence.GrossInterestPartitions[column]
                            );
                    derivedSet.Add(derived);
                    result.Add(derived);
                    break;
                }
                case ColumnDecision.DropForDirect:
                    // If the caller's slice (e.g. single-year statement) did not already include any
                    // exact-span direct witness, include the matching direct witness(es) under this stamp.
                    if (
                        !decision.DirectWitnesses.Any(w =>
                            presentDirectColumns.Contains(new Column(w))
                        )
                    )
                    {
                        foreach (var witness in decision.DirectWitnesses)
                        {
                            var wCol = new Column(witness);
                            if (
                                !withheldColumns.Contains(wCol)
                                && addedDirectWitnesses.Add(
                                    (wCol, fact.FiscalYear, fact.FiscalPeriod)
                                )
                            )
                                result.Add(
                                    decision.Proven == null
                                        ? witness
                                        : witness.Restamped(fact.FiscalYear, fact.FiscalPeriod)
                                );
                        }
                    }
                    break;
                case ColumnDecision.DropUnproved:
                case ColumnDecision.DropRepeat:
                case ColumnDecision.DropConflict:
                    break;
            }
        }

        var governedConceptIds = new HashSet<Guid>();
        if (netInterestConceptIds != null)
            governedConceptIds.UnionWith(netInterestConceptIds);
        foreach (var rawFacts in evidence.RawNetInterest.Values)
        foreach (var rawFact in rawFacts)
            governedConceptIds.Add(rawFact.FinancialConceptId);

        return new Reading(result, derivedSet, withheldPeriods)
        {
            ConceptIds = governedConceptIds.Count > 0 ? governedConceptIds : null,
        };
    }

    private static EvaluatedColumn EvaluatePartition(
        BankSumEvidence evidence,
        ILookup<RevenuePeriod, Column> versions,
        Column column,
        BankGrossInterestPartition block,
        Func<Column, bool> matchesForm
    )
    {
        var expected = BankGrossInterestPartition.TaggedQuarter(evidence, column).Value;
        var direct = block
            .DirectQuarters(evidence, versions, column, expected)
            .SelectMany(c => evidence.RawNetInterest[c])
            .ToList();
        if (direct.Count > 0)
            return new(
                column,
                ColumnDecision.DropForDirect,
                null,
                expected.Net,
                false,
                direct,
                null
            );
        if (
            column == block.Quarters[3]
            && block.CalculateFourthQuarter(evidence, versions, expected, matchesForm)
                is { } calculation
        )
            return new(
                column,
                ColumnDecision.Derive,
                calculation.Net,
                expected.Net,
                false,
                [],
                null
            )
            {
                PartitionInputs = calculation.Sources,
            };
        // An older direct figure cannot fill this slot unless its own filing corroborates the exact quarter.
        return new(column, ColumnDecision.DropUnproved, null, expected.Net, true, [], null);
    }

    private static FinancialFact MakePartitionQuarter(
        FinancialFact fact,
        EvaluatedColumn decision,
        BankGrossInterestPartition block
    ) =>
        new()
        {
            EquityIssuerId = fact.EquityIssuerId,
            FinancialConceptId = fact.FinancialConceptId,
            Unit = fact.Unit,
            PeriodType = fact.PeriodType,
            PeriodStart = fact.PeriodStart,
            PeriodEnd = fact.PeriodEnd,
            FiscalYear = block.FiscalYear,
            FiscalPeriod = SecFiscalPeriod.Q4,
            FiledDate = decision.PartitionInputs.Max(f => f.FiledDate),
            Value = decision.Amount.Value,
            WorkedOutFrom = decision.PartitionInputs,
            IsNormalizedNetInterest = true,
        };

    private static bool StrictlyOutranks(Column candidate, Column incumbent) =>
        candidate.Rank < incumbent.Rank
        || (candidate.Rank == incumbent.Rank && candidate.Filed > incumbent.Filed);

    private static FinancialFact MakeDerived(FinancialFact fact, ProvenGrossColumn proven)
    {
        var copy = fact.RestampedAsComputed(fact.FiscalYear, fact.FiscalPeriod);
        copy.Value = proven.ReconciledNet;
        copy.Decimals = null;
        copy.IsNormalizedNetInterest = true;
        copy.DocumentId = UnanimousDocumentId(proven.EvidenceFacts);
        return copy;
    }

    // Cite a source document only when every required evidence fact in the column agrees on that one document.
    private static Guid? UnanimousDocumentId(IReadOnlyList<FinancialFact> evidenceFacts)
    {
        if (evidenceFacts.Count == 0)
            return null;
        var first = evidenceFacts[0].DocumentId;
        if (first == null)
            return null;
        for (var i = 1; i < evidenceFacts.Count; i++)
            if (evidenceFacts[i].DocumentId != first)
                return null;
        return first;
    }

    private static bool OutranksOrTies(Column candidate, Column incumbent) =>
        candidate.Rank < incumbent.Rank
        || (candidate.Rank == incumbent.Rank && candidate.Filed >= incumbent.Filed);

    private static List<List<EvaluatedColumn>> PeriodClusters(IEnumerable<EvaluatedColumn> items)
    {
        var clusters = new List<List<EvaluatedColumn>>();
        foreach (var group in items.GroupBy(e => (e.Column.Period.IssuerId, e.Column.Period.Unit)))
        {
            var list = group.ToList();
            var visited = new bool[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                if (visited[i])
                    continue;
                var cluster = new List<EvaluatedColumn>();
                var queue = new Queue<int>();
                visited[i] = true;
                queue.Enqueue(i);
                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    cluster.Add(list[current]);
                    for (var j = 0; j < list.Count; j++)
                        if (
                            !visited[j]
                            && list[current].Column.Period.IsSamePeriodAs(list[j].Column.Period)
                        )
                        {
                            visited[j] = true;
                            queue.Enqueue(j);
                        }
                }
                clusters.Add(cluster);
            }
        }
        return clusters;
    }
}
