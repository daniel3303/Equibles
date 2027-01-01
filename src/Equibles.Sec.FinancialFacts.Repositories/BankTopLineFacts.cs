using System.Text.Json.Serialization;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// One issuer's parts of a bank's top line over its whole history, for the readers of the revenue alias to
/// fold in (<see cref="BankTopLine"/>).
/// </summary>
public static class BankTopLineFacts
{
    /// <summary>What an issuer's filings prove of its sums, with the lines around its provision that the read also held.</summary>
    /// <param name="Proof">
    /// A proof that proves and withholds nothing for an ordinary bank, which can still have lines. It is
    /// <see cref="BankSumProof.None"/> itself only where no filing states a positive sum either, so read its content
    /// and never compare it with that object.
    /// </param>
    /// <param name="ProvisionLines">
    /// Every fetched row under <see cref="BankProvisionLines.Tags"/>, as stored: a filing's disagreeing amounts all stay.
    /// </param>
    public sealed record ProofReading(
        BankSumProof Proof,
        IReadOnlyList<(string Tag, FinancialFact Fact)> ProvisionLines
    );

    public sealed record Components(
        List<FinancialFact> NetInterestIncome,
        List<FinancialFact> NoninterestIncome,
        List<FinancialFact> InterestExpense
    )
    {
        /// <summary>Whether the issuer states both parts of the sum, so that revenue can read it at all.</summary>
        public bool StatesBothParts => NetInterestIncome.Count > 0 && NoninterestIncome.Count > 0;

        /// <summary>What the filings' other lines prove of the sums.</summary>
        public BankSumProof Proof { get; private init; } = BankSumProof.None;

        /// <summary>
        /// The rows of <see cref="ProofReading.ProvisionLines"/>. Only a load fills them, so parts put together by a
        /// caller have none.
        /// </summary>
        [JsonIgnore]
        public IReadOnlyList<(string Tag, FinancialFact Fact)> ProvisionLines
        {
            get;
            private init;
        } = [];

        internal Components WithProvisionLines(
            IReadOnlyList<(string Tag, FinancialFact Fact)> provisionLines
        ) => this with { ProvisionLines = provisionLines };

        /// <summary>Classify canonical annual revenue against these already loaded filing components.</summary>
        public Func<FinancialFact, BankRevenueBasis?> ReadAnnualBasis() =>
            BankTopLine.ReadAnnualBasis(NetInterestIncome, NoninterestIncome, InterestExpense);

        /// <summary>
        /// The same parts with what the filings prove of them. A net interest figure that holds interest before
        /// interest expense leaves every reading: no sum, first filed or later, may count it.
        /// </summary>
        public Components With(BankSumProof proof) =>
            this with
            {
                NetInterestIncome =
                [
                    .. NetInterestIncome
                        .Select(proof.RevenueInterest)
                        .OfType<FinancialFact>()
                        .Where(f => !proof.HoldsGrossInterest(f)),
                ],
                NoninterestIncome =
                [
                    .. NoninterestIncome.Select(proof.RevenueNoninterest).OfType<FinancialFact>(),
                ],
                Proof = proof,
            };

        /// <summary>Confirm a sum against the component filings behind the series, or by what else they prove.</summary>
        public FinancialFact Confirm(
            FinancialFact selected,
            FinancialConceptAliases.ConceptRef concept
        ) =>
            Proof.WithholdsRevenueComponent(selected, concept) ? Proof.For(selected)
            : BankTopLine.UsesFeeRemainder(selected, concept, NetInterestIncome, NoninterestIncome)
                ? null
            : Confirm(selected);

        public FinancialFact Confirm(FinancialFact selected)
        {
            if (
                selected != null
                && (
                    selected.WorkedOutFrom != null || StatementQuarterDerivation.IsDerived(selected)
                )
                && !Proof.AcceptsRevenueRemainder(selected)
            )
                return null;
            // A printed total filled after selection carries its separate filing proof.
            if (
                selected?.FinancialConceptId != BankTopLine.ConceptId
                || BankStatedTotals.IsStated(selected)
            )
                return selected;
            if (BankSumProof.IsVerifiedNegativeRevenue(selected))
                return Proof
                    .ReadVerifiedNegativeRevenue()
                    .Find(row =>
                        RevenueFiling.TryOf(row, out var signed)
                        && RevenueFiling.TryOf(selected, out var requested)
                        && signed == requested
                        && row.FiledDate == selected.FiledDate
                        && row.Form == selected.Form
                        && row.DocumentId == selected.DocumentId
                        && row.Value == selected.Value
                    );
            if (Proof.Refuses(selected))
                return null;
            var confirmed =
                Proof.For(selected)
                ?? FiledBankRevenue.Confirm(
                    selected,
                    NetInterestIncome.Concat(NoninterestIncome),
                    NetInterestIncome.FirstOrDefault()?.FinancialConceptId ?? Guid.Empty,
                    NoninterestIncome.FirstOrDefault()?.FinancialConceptId ?? Guid.Empty
                );
            return Proof.AcceptsRevenue(confirmed) ? confirmed : null;
        }

        /// <summary>
        /// The revenue series' own selection, shared by every reader of it: the fold, with the sums in the years that
        /// would show a fee (<see cref="BankFeeYears"/>), less the fee lines still left that cannot stand for a
        /// period. A year the filer totals on another basis keeps that one measure, so its quarters stay empty rather
        /// than show a sum the year does not add up to.
        /// </summary>
        public (
            List<FinancialFact> Facts,
            Dictionary<Guid, int> Priority,
            WithheldBankRevenue Withheld
        ) Read(
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyDictionary<Guid, int> revenuePriority,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            RevenueTotals totals
        )
        {
            var (folded, priority) = BankTopLine.Fold(
                revenue,
                NetInterestIncome,
                NoninterestIncome,
                revenuePriority,
                InterestExpense,
                totals,
                conceptsById,
                Proof,
                out var components
            );
            if (Proof.Sums.Count > 0)
                priority[BankTopLine.ConceptId] = int.MaxValue;
            var facts = BankFeeYears.Replace(
                folded,
                priority,
                conceptsById,
                NetInterestIncome,
                NoninterestIncome,
                InterestExpense
            );
            var withheld = WithheldBankRevenue.Of(
                facts,
                priority,
                conceptsById,
                NetInterestIncome,
                NoninterestIncome
            );
            var partial = facts.FindAll(f =>
                Proof.WithholdsFee(f, conceptsById.GetValueOrDefault(f.FinancialConceptId))
            );
            partial.AddRange(components.Where(f => !Proof.WithholdsFiledZero(f)));
            partial.AddRange(Proof.UnsupportedComponentQuarters);
            if (partial.Count > 0)
                withheld = withheld.And(partial);
            var zeros = components.FindAll(Proof.WithholdsFiledZero);
            if (zeros.Count > 0)
                withheld = withheld.AndFiledZeros(zeros);
            return (withheld.Without(facts), priority, withheld);
        }

        /// <summary>
        /// A history in which a period a later filing contradicts shows the sum its filings prove all the same
        /// (<see cref="BankSumProof"/>), or none. An unproven one is held back from derivation too: the figures
        /// around it still add up to the superseded amount. Where the newest filing holds, the versions before it
        /// stay: a restated year is still read as first filed.
        /// </summary>
        public (List<FinancialFact> Facts, WithheldBankRevenue Withheld) WithoutContradicted(
            List<FinancialFact> facts,
            WithheldBankRevenue withheld
        )
        {
            var sums = facts.FindAll(f => f.FinancialConceptId == BankTopLine.ConceptId);
            var contradicted = sums.GroupBy(f =>
                    (f.EquityIssuerId, f.Unit, f.PeriodStart, f.PeriodEnd)
                )
                .Where(period => Confirm(period.First()) is not { } sum || Proof.For(sum) != null)
                .SelectMany(period => period)
                .Where(sum => Proof.For(sum)?.Value != sum.Value)
                .ToList();
            var years = sums.Select(f => f.FiscalYear).ToHashSet();
            // The first proven quarter can be the year's only revenue. A year already
            // shown exclusively under a different tag still keeps its own basis.
            var proven = Proof
                .Sums.Where(sum =>
                    (
                        years.Contains(sum.FiscalYear)
                        || !facts.Exists(f => f.FiscalYear == sum.FiscalYear)
                    )
                    && Proof.AcceptsRevenue(sum)
                    && !sums.Exists(f =>
                        (f.AccessionNumber, f.PeriodStart, f.PeriodEnd)
                        == (sum.AccessionNumber, sum.PeriodStart, sum.PeriodEnd)
                    )
                )
                .ToList();
            var refused = Proof.Refused.Where(sum => years.Contains(sum.FiscalYear)).ToList();
            if (contradicted.Count == 0 && proven.Count == 0 && refused.Count == 0)
                return (facts, withheld);
            // Only an unproven period leaves an empty place to guard.
            withheld = withheld.And([
                .. contradicted.Where(sum => Proof.For(sum) == null),
                .. refused,
            ]);
            var left = contradicted.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
            return ([.. facts.Where(f => !left.Contains(f)), .. proven], withheld);
        }

        /// <summary>
        /// The quarters a year's own total leaves empty in the series though one filing states the bank sum for
        /// them, which a statement of that quarter alone shows.
        /// </summary>
        /// <param name="rows">The series' rows, whose years are the totals.</param>
        public List<FinancialFact> OnAnotherBasis(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyCollection<FinancialFact> rows
        )
        {
            var shown = rows.Select(row => (row.FiscalYear, row.FiscalPeriod)).ToHashSet();
            return withheld
                .Quarters(facts)
                .Where(quarter =>
                    quarter.FinancialConceptId != BankTopLine.ConceptId
                    && shown.Contains((quarter.FiscalYear, SecFiscalPeriod.FullYear))
                    && !shown.Contains((quarter.FiscalYear, quarter.FiscalPeriod))
                )
                .DistinctBy(quarter => (quarter.FiscalYear, quarter.FiscalPeriod))
                .Where(HasConfirmedSum)
                .ToList();
        }

        /// <summary>
        /// The periods the series leaves empty because the tagged figure is smaller than one part of the
        /// bank's revenue, a filed zero included (<see cref="BankSumProof.WithholdsRevenueComponent"/>), and nothing
        /// filed proves the total.
        /// </summary>
        /// <param name="rows">The series' rows.</param>
        public List<FinancialFact> PartialOnly(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            IReadOnlyCollection<FinancialFact> rows
        )
        {
            var shown = rows.Select(row => (row.FiscalYear, row.FiscalPeriod)).ToHashSet();
            return withheld
                .Quarters(facts)
                .Concat(withheld.Years)
                .Where(period =>
                    Proof.WithholdsRevenueComponent(
                        period,
                        conceptsById.GetValueOrDefault(period.FinancialConceptId)
                    )
                    && !shown.Contains((period.FiscalYear, period.FiscalPeriod))
                    && !HasConfirmedSum(period)
                )
                .DistinctBy(period => (period.FiscalYear, period.FiscalPeriod))
                .ToList();
        }

        private bool HasConfirmedSum(FinancialFact period)
        {
            var sum = period.Restamped(period.FiscalYear, period.FiscalPeriod);
            sum.FinancialConceptId = BankTopLine.ConceptId;
            return Confirm(sum) != null;
        }

        /// <summary>
        /// Filed net quarters for a period-only read beside an annual row on a before-interest basis.
        /// Pass canonical rows read with these same components, knowledge date and filing mode.
        /// </summary>
        public List<BankTopLine.FiledQuarter> ReadQuartersOnAnotherBasis(
            IReadOnlyCollection<FinancialFact> selected,
            bool asOriginallyReported = false
        ) =>
            BankTopLine.QuartersOnAnotherBasis(
                selected,
                NetInterestIncome,
                NoninterestIncome,
                InterestExpense,
                Proof,
                asOriginallyReported
            );

        /// <summary>
        /// <see cref="BankTopLine.Fold"/> over the revenue alias's facts of the same history. It passes no proof, so a
        /// filed zero that <see cref="BankSumProof.WithholdsFiledZero"/> names stays among the facts: take it out first.
        /// </summary>
        public (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyDictionary<Guid, int> revenuePriority,
            RevenueTotals totals
        ) =>
            BankTopLine.Fold(
                revenue,
                NetInterestIncome,
                NoninterestIncome,
                revenuePriority,
                InterestExpense,
                totals
            );
    }

    public static async Task<Components> Load(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        var result = await LoadMany(
            financialFactRepository,
            financialConceptRepository,
            [issuerId],
            cancellationToken
        );
        return result[issuerId];
    }

    /// <summary>Read the revenue components and their proof for a batch of issuers.</summary>
    public static async Task<Dictionary<Guid, Components>> LoadMany(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds.Count == 0)
            return [];
        var pairs = Parts().SelectMany(part => part).ToHashSet();
        return await LoadMany(
            financialFactRepository,
            await financialConceptRepository.Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            ),
            issuerIds,
            cancellationToken
        );
    }

    /// <summary>The same parts for a caller that already read the concepts of its lines.</summary>
    /// <param name="concepts">Holds the concepts of the three parts; any other is left out.</param>
    public static async Task<Components> Load(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<ConceptKey> concepts,
        Guid issuerId,
        CancellationToken cancellationToken = default
    ) =>
        (await LoadMany(financialFactRepository, concepts, [issuerId], cancellationToken))[
            issuerId
        ];

    private static async Task<Dictionary<Guid, Components>> LoadMany(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<ConceptKey> concepts,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var parts = Parts();
        var pairById = concepts
            .Where(c => parts.Any(part => part.Contains((c.Taxonomy, c.Tag))))
            .ToDictionary(c => c.Id, c => (c.Taxonomy, c.Tag));
        var facts =
            pairById.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerIds(
                        issuerIds,
                        concepts.Where(c => pairById.ContainsKey(c.Id)).ToList()
                    )
                    .ToListAsync(cancellationToken);
        var byIssuer = facts.ToLookup(f => f.EquityIssuerId);
        var components = issuerIds
            .Distinct()
            .ToDictionary(
                id => id,
                id => new Components(Of(id, parts[0]), Of(id, parts[1]), Of(id, parts[2]))
            );
        // Even a single part can rule out a contract fee in the same bank statement.
        var supported = components
            .Where(p =>
                p.Value.NetInterestIncome.Count != 0 || p.Value.NoninterestIncome.Count != 0
            )
            .Select(p => p.Key)
            .ToList();
        if (supported.Count != 0)
            foreach (
                var (id, reading) in await LoadProofReadings(
                    financialFactRepository,
                    supported,
                    cancellationToken
                )
            )
                components[id] = components[id]
                    .With(reading.Proof)
                    .WithProvisionLines(reading.ProvisionLines);
        return components;

        List<FinancialFact> Of(Guid id, HashSet<(FactTaxonomy, string)> part) =>
            byIssuer[id].Where(f => part.Contains(pairById[f.FinancialConceptId])).ToList();
    }

    /// <summary>What the banks' filings prove of their sums, read once for all of them.</summary>
    public static async Task<Dictionary<Guid, BankSumProof>> LoadProofs(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    ) =>
        (
            await LoadProofReadings(financialFactRepository, issuerIds, cancellationToken)
        ).ToDictionary(reading => reading.Key, reading => reading.Value.Proof);

    /// <summary>
    /// <see cref="LoadProofs"/> with the provision lines of the same read, for a caller that would otherwise query
    /// them again. An issuer without any stored evidence line has no entry.
    /// </summary>
    public static async Task<Dictionary<Guid, ProofReading>> LoadProofReadings(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        // The lines are named to the read, which then plans none of its checks on other lines.
        var lines = await financialFactRepository.ResolveUsGaap(
            BankSumProof.EvidenceTags,
            cancellationToken
        );
        var tagById = lines.ToDictionary(line => line.Id, line => line.Tag);
        var facts = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds, lines)
            .AsNoTracking()
            .Where(f => f.PeriodType == FactPeriodType.Duration)
            .ToListAsync(cancellationToken);
        var byIssuer = facts
            .GroupBy(f => f.EquityIssuerId)
            .ToDictionary(
                own => own.Key,
                own => own.Select(f => (Tag: tagById[f.FinancialConceptId], Fact: f)).ToList()
            );
        var candidates = byIssuer
            .Values.SelectMany(BankSumProof.ComponentStatementAccessions)
            .ToList();
        var signedDocuments = byIssuer
            .Values.SelectMany(BankSumProof.CandidateNegativeRevenueDocuments)
            .Distinct()
            .ToList();

        // A reconciled loss can need a source receipt without needing a statement read.
        var (statements, held) =
            candidates.Count == 0
                ? (
                    new List<PublishedIncomeStatement>(),
                    new List<PublishedIncomeStatement.SourceFiling>()
                )
                : await BankStatedTotalFacts.LoadStatements(
                    financialFactRepository,
                    candidates.Select(f => f.Issuer).Distinct().ToList(),
                    candidates.Select(f => f.Accession).Distinct().ToList(),
                    cancellationToken,
                    includeHeld: true
                );
        List<PublishedIncomeStatement.SourceFiling> signedFilings =
            signedDocuments.Count == 0
                ? []
                : await financialFactRepository
                    .GetSourceFilings(signedDocuments)
                    .ToListAsync(cancellationToken);
        var byStatementIssuer = statements.ToLookup(statement => statement.EquityIssuerId);
        var signedByIssuer = signedFilings.ToLookup(filing => filing.EquityIssuerId);
        var heldByIssuer = held.ToLookup(filing => filing.EquityIssuerId);
        return byIssuer.ToDictionary(
            pair => pair.Key,
            pair => new ProofReading(
                BankSumProof.OfWithOwnership(
                    pair.Value,
                    byStatementIssuer[pair.Key].ToList(),
                    signedFilings: signedByIssuer[pair.Key].ToList(),
                    heldFilings: heldByIssuer[pair.Key].ToList()
                ),
                [.. pair.Value.Where(line => BankProvisionLines.Tags.Contains(line.Tag))]
            )
        );
    }

    // In the order of Components.
    private static HashSet<(FactTaxonomy Taxonomy, string Tag)>[] Parts() =>
        [
            PairsOf(BankTopLine.NetInterestIncomeAlias),
            PairsOf(BankTopLine.NoninterestIncomeAlias),
            PairsOf(BankTopLine.InterestExpenseAlias),
        ];

    private static HashSet<(FactTaxonomy Taxonomy, string Tag)> PairsOf(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var refs)
            ? refs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet()
            : [];
}
