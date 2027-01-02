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
    )
    {
        private readonly Lazy<List<FinancialFact>> _completeSums = new(() => []);
        private readonly Lazy<BankRevenueAfterProvision> _afterProvisionRevenue = new(() =>
            BankRevenueAfterProvision.None
        );

        internal ProofReading(
            BankSumProof proof,
            List<(string Tag, FinancialFact Fact)> facts,
            IReadOnlyList<(string Tag, FinancialFact Fact)> provisionLines
        )
            : this(proof, provisionLines)
        {
            _completeSums = new(() => BankSumProof.CompleteSums(facts, proof));
            _afterProvisionRevenue = new(() => BankRevenueAfterProvision.Of(facts, proof));
            InterestIncome =
            [
                .. facts
                    .Where(line => line.Tag == BankTopLine.InterestIncomeTag)
                    .Select(line => line.Fact),
            ];
        }

        /// <summary>Every fetched row under <see cref="BankTopLine.InterestIncomeTag"/>.</summary>
        internal IReadOnlyList<FinancialFact> InterestIncome { get; } = [];

        /// <summary><see cref="BankSumProof.CompleteSums"/> over the same read, worked out when first asked for.</summary>
        [JsonIgnore]
        public IReadOnlyList<FinancialFact> CompleteSums => _completeSums.Value;

        /// <summary>
        /// Which revenue tags the same read proves to be the line after the loan loss provision, worked out when first
        /// asked for. An ordinary bank can have one, so <see cref="Proof"/> does not say it.
        /// </summary>
        [JsonIgnore]
        public BankRevenueAfterProvision AfterProvisionRevenue => _afterProvisionRevenue.Value;
    }

    public sealed record Components(
        List<FinancialFact> NetInterestIncome,
        List<FinancialFact> NoninterestIncome,
        List<FinancialFact> InterestExpense
    )
    {
        /// <summary>Whether the issuer states both parts of the sum, so that revenue can read it at all.</summary>
        public bool StatesBothParts => NetInterestIncome.Count > 0 && NoninterestIncome.Count > 0;

        /// <summary>
        /// Whether the issuer states the lines of some yearly measure (<see cref="ReadAnnualMeasures"/>): both parts of the
        /// sum, or noninterest income beside an interest line that is already after the loan-loss provision.
        /// </summary>
        public bool StatesAnnualMeasures =>
            StatesBothParts
            || NoninterestIncome.Count > 0
                && ProvisionLines.Any(line => line.Tag == BankProvisionLines.AfterProvisionTag);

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

        /// <summary>
        /// <see cref="ProofReading.AfterProvisionRevenue"/>. Only a reading holds it (<see cref="With(ProofReading)"/>).
        /// </summary>
        [JsonIgnore]
        public BankRevenueAfterProvision AfterProvisionRevenue =>
            Reading?.AfterProvisionRevenue ?? BankRevenueAfterProvision.None;

        // Only a load has the lines around the sums, so parts put together by a caller prove no sum whole.
        private ProofReading Reading { get; init; }

        /// <summary>
        /// The same parts with everything one read proves of them, for a caller that put the parts together itself.
        /// </summary>
        public Components With(ProofReading reading) =>
            With(reading.Proof) with
            {
                ProvisionLines = reading.ProvisionLines,
                Reading = reading,
            };

        /// <summary>Judges the bank's revenue tags one by one by these same lines.</summary>
        public BankRevenueCandidates Judge(
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
            bool asOriginallyReported = false
        ) => Judge(concepts, [], asOriginallyReported);

        /// <summary>
        /// The same, also for a filing that repeats a line after the provision without the lines that prove it
        /// (<see cref="BankRevenueCandidates.Revenue"/>).
        /// </summary>
        /// <param name="revenue">The revenue alias's rows as filed, of the same knowledge date.</param>
        public BankRevenueCandidates Judge(
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
            IReadOnlyCollection<FinancialFact> revenue,
            bool asOriginallyReported = false
        ) =>
            new(Proof, NetInterestIncome, NoninterestIncome, concepts, asOriginallyReported)
            {
                AfterProvisionRevenue = AfterProvisionRevenue,
                Revenue = revenue,
            };

        /// <summary>Classify canonical annual revenue against these already loaded filing components.</summary>
        /// <param name="concepts">
        /// The tag of each revenue concept. Given, a total beside a net interest tag that holds gross interest is
        /// classified too, where its name allows the measure (<see cref="BankSumProof.StatedAnnualBasis"/>).
        /// </param>
        public Func<FinancialFact, BankRevenueBasis?> ReadAnnualBasis(
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts = null
        )
        {
            var classify = BankTopLine.ReadAnnualBasis(
                NetInterestIncome,
                NoninterestIncome,
                InterestExpense
            );
            return concepts == null
                ? classify
                : annual => classify(annual) ?? Proof.StatedAnnualBasis(annual, concepts);
        }

        /// <summary>
        /// What the filings prove of each annual total a reading shows, for growth and for windows over several years
        /// (<see cref="BankAnnualMeasures"/>). It loads nothing.
        /// </summary>
        /// <param name="revenue">The revenue alias's rows as filed, before any reading replaced one.</param>
        /// <param name="shown">Every row the reading shows, before a cut by date or number of rows.</param>
        public BankAnnualMeasures ReadAnnualMeasures(
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyCollection<FinancialFact> shown,
            bool asOriginallyReported = false
        ) =>
            BankTopLine.ReadAnnualMeasures(
                NetInterestIncome,
                NoninterestIncome,
                InterestExpense,
                ProvisionLines,
                Reading?.InterestIncome ?? [],
                Proof,
                Judge(concepts, revenue, asOriginallyReported),
                concepts,
                revenue,
                shown,
                asOriginallyReported
            );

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
        /// than show a sum the year does not add up to. This is the current reading.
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
        ) => Read(revenue, revenuePriority, conceptsById, totals, asOriginallyReported: false);

        /// <summary>The same selection for a reader that may ask for the figures as originally reported.</summary>
        /// <param name="asOriginallyReported">
        /// Leaves out only what a figure's own filing proves on its own day to be no revenue. The current reading also
        /// leaves out a tag that nothing proves whole beside a refused sum
        /// (<see cref="BankSumProof.WithholdsRevenue"/>), which a later filing can decide.
        /// </param>
        public (
            List<FinancialFact> Facts,
            Dictionary<Guid, int> Priority,
            WithheldBankRevenue Withheld
        ) Read(
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyDictionary<Guid, int> revenuePriority,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            RevenueTotals totals,
            bool asOriginallyReported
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
                AfterProvisionRevenue,
                asOriginallyReported,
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
            var candidates = Judge(conceptsById, revenue, asOriginallyReported);
            // A fee the rules above already left out can have a proven sum in its place too.
            var inside = facts.FindAll(candidates.IsFeeInside);
            facts = withheld.Without(facts);
            if (inside.Count > 0)
            {
                // A contract or real estate tag can also hold the whole revenue, as a filing's own lines prove.
                bool IsBeforeInterest(FinancialFact f) =>
                    BankTopLine.IsReportedBeforeInterest(
                        f,
                        NetInterestIncome,
                        NoninterestIncome,
                        InterestExpense
                    )
                    || Proof.StatedAnnualBasis(f, conceptsById) == BankRevenueBasis.BeforeInterest;
                facts = BankFeeYears.WithoutFeesInside(
                    facts,
                    inside,
                    conceptsById,
                    IsBeforeInterest,
                    Reading == null
                        ? []
                        : BankFeeYears.StandingVersions(
                            Reading.CompleteSums,
                            facts.FindAll(f =>
                                !BankTopLine.IsFee(
                                    conceptsById.GetValueOrDefault(f.FinancialConceptId)
                                )
                            ),
                            NetInterestIncome,
                            NoninterestIncome,
                            Confirm,
                            asOriginallyReported
                        ),
                    out var left
                );
                withheld = withheld.And(left);
                priority[BankTopLine.ConceptId] = int.MaxValue;
            }
            withheld = withheld
                .JudgedBy(candidates)
                .Beside(YearsBeforeInterest(facts, priority, conceptsById));
            var afterProvision = components.FindAll(candidates.IsAfterProvision);
            facts = WithSumsOf(
                components.FindAll(f => !candidates.IsAfterProvision(f)),
                withheld.YearsBeforeInterest,
                facts,
                priority
            );
            if (afterProvision.Count == 0)
                return (facts, priority, withheld);
            (facts, withheld) = BankTopLine.FillAfterProvision(
                facts,
                afterProvision,
                withheld,
                candidates,
                revenue,
                NetInterestIncome,
                NoninterestIncome,
                priority,
                conceptsById,
                Confirm,
                asOriginallyReported
            );
            // A total that took such a place can itself be before interest expense.
            return (
                facts,
                priority,
                withheld.Beside(YearsBeforeInterest(facts, priority, conceptsById))
            );
        }

        // The years whose shown total is before interest expense. As in the fold, none may gain a net quarter.
        private HashSet<int> YearsBeforeInterest(
            List<FinancialFact> facts,
            IReadOnlyDictionary<Guid, int> priority,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById
        )
        {
            var basisOf = ReadAnnualBasis(conceptsById);
            return facts
                .GroupBy(f => f.FiscalYear)
                .Where(year =>
                    basisOf(FinancialFactSeriesShaper.SelectAnnual(year, priority).Winner)
                    == BankRevenueBasis.BeforeInterest
                )
                .Select(year => year.Key)
                .ToHashSet();
        }

        // A tag left out of a year that keeps other tags would take the period's own sum with it: the fold adds sums
        // only to a year without revenue. The sum still has to pass every check of its own.
        private List<FinancialFact> WithSumsOf(
            List<FinancialFact> leftOut,
            IReadOnlySet<int> yearsBeforeInterest,
            List<FinancialFact> facts,
            Dictionary<Guid, int> priority
        )
        {
            var sums = BankTopLine
                .SumsBeside(leftOut, facts, NetInterestIncome, NoninterestIncome, Proof)
                .FindAll(sum => !yearsBeforeInterest.Contains(sum.FiscalYear));
            if (sums.Count == 0)
                return facts;
            priority[BankTopLine.ConceptId] = int.MaxValue;
            return [.. facts, .. sums];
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
                        || withheld.LeavesEmpty(sum, facts)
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
        /// The facts with the sum of each year they leave empty although one annual report states both lines, beside
        /// quarters under a revenue tag too. Call it after <see cref="Read(IReadOnlyCollection{FinancialFact}, IReadOnlyDictionary{Guid, int}, IReadOnlyDictionary{Guid, FinancialConceptAliases.ConceptRef}, RevenueTotals, bool)"/>
        /// and <see cref="WithoutContradicted"/>, so that a disputed year stays empty, and before any quarter is worked
        /// out. It adds no quarter, and the year proves nothing of the quarters' measure.
        /// </summary>
        /// <param name="priority">The reading's own; it takes the sum's rank.</param>
        public List<FinancialFact> WithConfirmedYears(
            List<FinancialFact> facts,
            Dictionary<Guid, int> priority,
            WithheldBankRevenue withheld,
            bool asOriginallyReported = false
        )
        {
            var years = BankTopLine.MissingYears(
                facts,
                withheld,
                NetInterestIncome,
                NoninterestIncome,
                Confirm,
                asOriginallyReported
            );
            if (years.Count == 0)
                return facts;
            priority.TryAdd(BankTopLine.ConceptId, int.MaxValue);
            return [.. facts, .. years];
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
        /// bank's revenue, a filed zero included (<see cref="BankSumProof.WithholdsRevenueComponent"/>), or a line of it
        /// (<see cref="BankRevenueCandidates.IsFeeInside"/>), and nothing filed proves the total.
        /// </summary>
        /// <param name="rows">The series' rows.</param>
        public List<FinancialFact> PartialOnly(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            IReadOnlyCollection<FinancialFact> rows
        )
        {
            var candidates = Judge(conceptsById);
            return LeftEmpty(
                withheld,
                facts,
                rows,
                period =>
                    Proof.WithholdsRevenueComponent(
                        period,
                        conceptsById.GetValueOrDefault(period.FinancialConceptId)
                    ) || candidates.IsFeeInside(period),
                candidates.IsFeeInside
            );
        }

        /// <summary>
        /// The periods the series leaves empty because nothing proves what their revenue tag holds beside a refused
        /// sum (<see cref="BankSumProof.WithholdsRevenue"/>). It is never said to be a part: that needs its own proof
        /// (<see cref="PartialOnly"/>).
        /// </summary>
        /// <param name="rows">The series' rows.</param>
        public List<FinancialFact> UnprovenOnly(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            IReadOnlyCollection<FinancialFact> rows
        )
        {
            var partial = PartialOnly(withheld, facts, conceptsById, rows)
                .Select(period => (period.FiscalYear, period.FiscalPeriod))
                .ToHashSet();
            return LeftEmpty(
                withheld,
                facts,
                rows,
                period =>
                    period.FinancialConceptId != BankTopLine.ConceptId
                    && (
                        Proof.WithholdsRevenue(period, conceptsById)
                        || AfterProvisionRevenue.Read(period) == BankRevenueReading.AfterProvision
                    )
                    && !partial.Contains((period.FiscalYear, period.FiscalPeriod))
            );
        }

        private List<FinancialFact> LeftEmpty(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyCollection<FinancialFact> rows,
            Func<FinancialFact, bool> isWithheld,
            Func<FinancialFact, bool> isFee = null
        )
        {
            var shown = rows.Select(row => (row.FiscalYear, row.FiscalPeriod)).ToHashSet();
            return withheld
                .Quarters(facts)
                .Concat(withheld.Years)
                .Where(period =>
                    isWithheld(period)
                    && !shown.Contains((period.FiscalYear, period.FiscalPeriod))
                    // One filing's two lines beside a fee do not make the series show their sum. Where the year is shown,
                    // its quarter is on another basis instead (OnAnotherBasis).
                    && (
                        !HasConfirmedSum(period)
                        || isFee?.Invoke(period) == true
                            && !shown.Contains((period.FiscalYear, SecFiscalPeriod.FullYear))
                    )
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
    public static Task<Dictionary<Guid, Components>> LoadMany(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    ) =>
        LoadMany(
            financialFactRepository,
            financialConceptRepository,
            issuerIds,
            null,
            cancellationToken
        );

    /// <summary>Read the batch with any proof readings already held for the same knowledge date.</summary>
    public static async Task<Dictionary<Guid, Components>> LoadMany(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyDictionary<Guid, ProofReading> readings,
        CancellationToken cancellationToken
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
            cancellationToken,
            readings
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
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, ProofReading> readings = null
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
        IReadOnlyDictionary<Guid, ProofReading> held =
            readings ?? new Dictionary<Guid, ProofReading>();
        foreach (var id in supported.Where(held.ContainsKey))
            components[id] = components[id].With(held[id]);
        var unread = supported.FindAll(id => !held.ContainsKey(id));
        if (unread.Count != 0)
            foreach (
                var (id, reading) in await LoadProofReadings(
                    financialFactRepository,
                    unread,
                    cancellationToken
                )
            )
                components[id] = components[id].With(reading);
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
                pair.Value,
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
