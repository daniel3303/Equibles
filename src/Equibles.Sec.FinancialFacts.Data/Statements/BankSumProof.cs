using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The quarters whose bank sum the filings prove although a later one states another figure for one part of it. A
/// changed part alone does not change the total: Zions' 10-K for 2012 moves 4.232 million of a quarter from interest
/// to other income and earns the same 544.521 million. Each later filing that moves a part needs one proof, all of the
/// same kind; without it the quarter stays contradicted (<see cref="FiledBankRevenue.Confirm"/>). A filing that tags
/// interest income before interest expense as net states no sum at all: the sum is a sound pair's that its own
/// arithmetic agrees with, or the total its own statement closes on.
/// <para>
/// A proof reads exact figures of whole columns, never rounded ones, and only filings the caller holds, so a reader of
/// an earlier day sees no proof filed after it.
/// </para>
/// </summary>
public sealed class BankSumProof
{
    /// <summary>
    /// The proof of facts that decide nothing. A bank whose filings add up to a sum has one of its own, however ordinary:
    /// that sum decides what a zero under a revenue tag is.
    /// </summary>
    public static readonly BankSumProof None = new([], [], new HashSet<Column>());

    // Fewer shared lines, or one quarter alone, can agree by chance.
    private const int MinSharedLines = 4;
    private const int MinSharedQuarters = 2;

    private static readonly string[] MisdatedLines =
    [
        NetInterest,
        Noninterest,
        GrossInterest,
        InterestExpense,
        AfterProvision,
        Costs,
        Tax,
        .. Provision,
        .. Pretax,
        .. Earnings,
    ];

    private readonly IReadOnlySet<Column> _gross;
    private readonly List<(RevenuePeriod Period, decimal Part)> _partial;
    private readonly List<FinancialFact> _splits;
    private readonly BankNoninterestEvidence _noninterest;
    private readonly List<NegativeReading> _negative;
    private readonly RefusedBankRevenue _refusedRevenue;

    private sealed record NegativeReading(
        FinancialFact Total,
        bool OriginalContradicted,
        bool LatestContradicted
    );

    private BankSumProof(
        List<FinancialFact> sums,
        List<FinancialFact> refused,
        IReadOnlySet<Column> gross,
        List<(RevenuePeriod Period, decimal Part)> partial = null,
        List<FinancialFact> splits = null,
        BankSumEvidence evidence = null,
        BankNoninterestEvidence noninterest = null,
        List<NegativeReading> negative = null,
        BankSumEvidence rawEvidence = null,
        RefusedBankRevenue refusedRevenue = null
    )
    {
        Evidence = evidence;
        RawEvidence = rawEvidence ?? evidence;
        Sums = sums;
        Refused = refused;
        _gross = gross;
        _partial = partial ?? [];
        _splits = splits ?? [];
        _noninterest = noninterest;
        _negative = negative ?? [];
        _refusedRevenue = refusedRevenue;
    }

    /// <summary>The filings' lines the proof was read from; null where they prove and withhold nothing.</summary>
    internal BankSumEvidence Evidence { get; }

    /// <summary>The raw filed lines before noninterest component substitutions; null when nothing was proved or vetoed.</summary>
    internal BankSumEvidence RawEvidence { get; }

    /// <summary>
    /// The filed lines of a bank whose filings date adjoining periods a day apart, for
    /// <see cref="DerivedFourthQuarter.Append"/>; null for every other issuer. It holds what this proof was read from,
    /// so it is of the same knowledge date.
    /// </summary>
    public BankPeriodEvidence Periods { get; private init; }

    /// <summary>The filed zeros that state no revenue; null where no filing states a positive sum.</summary>
    private BankFiledZeros Zeros { get; init; }

    /// <summary>
    /// One figure for each period of which no sum may be shown or worked out: a filing tags its net interest income
    /// wrong, and nothing filed proves the sum. It only marks the period.
    /// </summary>
    public IReadOnlyList<FinancialFact> Refused { get; }

    /// <summary>Whether a filed net interest figure is interest income before interest expense.</summary>
    public bool HoldsGrossInterest(FinancialFact netInterest) =>
        _gross.Count > 0
        && FiledBankRevenue.IsFiled(netInterest)
        && _gross.Contains(new(netInterest));

    /// <summary>
    /// A contract fee smaller than one bank component is no substitute for the missing total. One filing that states
    /// the component shows it for the period, also where another filing tags the fee alone.
    /// </summary>
    public bool WithholdsFee(FinancialFact selected, FinancialConceptAliases.ConceptRef concept) =>
        selected is { Value: > 0m }
        && BankTopLine.IsFee(concept)
        && FiledBankRevenue.IsFiled(selected)
        && _partial.Exists(filed =>
            selected.Value < filed.Part && filed.Period.IsSamePeriodAs(RevenuePeriod.Of(selected))
        );

    /// <summary>
    /// Whether a revenue alias candidate is smaller than the net interest its own filing proves alongside
    /// positive noninterest income, or a part of the top line beside a net interest tag the same filing proves to be
    /// gross. Even a standard revenue tag can hold a component or a note amount. Both rest on the candidate's own
    /// filing, so they also hold in the reading as originally reported.
    /// </summary>
    public bool WithholdsReportedComponent(FinancialFact selected) =>
        selected != null
        && FiledBankRevenue.IsFiled(selected)
        && (
            _noninterest?.IsIncompleteHeadline(selected) == true
            || _refusedRevenue?.ReadOwn(selected) == BankRevenueReading.Part
        );

    /// <summary>
    /// Whether a revenue alias candidate is a filed zero beside net interest income and noninterest income that its own
    /// filing states, for the same dates, at a positive sum. Such a tag states no revenue. Unlike
    /// <see cref="WithholdsReportedComponent"/> it needs no <see cref="ReportedComponentFactAnchor"/> in the filing.
    /// It leaves before a basis is chosen or a quarter is worked out. That permits no other figure by itself, and a direct
    /// read of the tag still shows it.
    /// </summary>
    public bool WithholdsFiledZero(FinancialFact selected) =>
        selected != null && Zeros?.Contains(selected) == true;

    /// <summary>Whether the bank evidence excludes a candidate from the revenue alias.</summary>
    public bool WithholdsRevenueComponent(
        FinancialFact selected,
        FinancialConceptAliases.ConceptRef concept
    ) =>
        WithholdsReportedComponent(selected)
        || WithholdsFiledZero(selected)
        || WithholdsFee(selected, concept);

    /// <summary>
    /// Whether a revenue tag, or a figure worked out from one, cannot stand beside a refused bank sum: of its exact
    /// dates, or of its own filing. The current reading keeps a tag only where its filing's lines add up to it, net or
    /// before interest expense, and no later filing says otherwise of that measure. A worked-out figure falls with any
    /// figure it comes from.
    /// </summary>
    /// <param name="concepts">The tag of each concept: one that names a measure cannot stand for another.</param>
    /// <param name="asOriginallyReported">
    /// Judges by the figure's own filing alone, since the refusal can come later. Only a part, or a total after the
    /// provision, that the filing proves on its own day is left out.
    /// </param>
    public bool WithholdsRevenue(
        FinancialFact fact,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        bool asOriginallyReported = false
    ) =>
        fact != null
        && _refusedRevenue != null
        && (
            asOriginallyReported
                ? _refusedRevenue.ReadOwn(fact) == BankRevenueReading.Part
                    || _refusedRevenue.IsOwnAfterProvision(fact)
                : _refusedRevenue.Withholds(fact, concepts)
        );

    /// <summary>
    /// Whether a figure worked out for a refused span has a proof of its own: each figure it comes from is a proven
    /// total of one measure, and each of their two lines leaves what the span's filings state of it.
    /// </summary>
    public bool ProvesRemainder(
        FinancialFact fact,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts
    ) => fact != null && _refusedRevenue?.Closes(fact, concepts) == true;

    /// <summary>Whether the filings refuse a bank sum at all, so that a reader has a revenue tag to judge.</summary>
    public bool JudgesRevenue => _refusedRevenue != null;

    /// <summary>
    /// Whether a revenue tag needs its own proof (<see cref="WithholdsRevenue"/>). <see cref="Refuses"/> says only that
    /// the period has no sum, and also takes dates a day apart.
    /// </summary>
    public bool RefusesRevenueOf(FinancialFact selected) =>
        selected != null && _refusedRevenue?.IsJudged(selected) == true;

    /// <summary>
    /// Which measure an annual total is where its filing tags gross interest as net, so that no net interest line is
    /// left to compare it with. Null for any other figure.
    /// </summary>
    public BankRevenueBasis? StatedAnnualBasis(
        FinancialFact annual,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts
    )
    {
        if (
            _refusedRevenue == null
            || annual is not { FiscalPeriod: SecFiscalPeriod.FullYear, WorkedOutFrom: null }
            || annual.FinancialConceptId == BankTopLine.ConceptId
            || !FiledBankRevenue.IsFiled(annual)
            || !FinancialFactSourcePriority.IsAnnualPeriodicForm(annual.Form)
            || annual.FiledDate < annual.PeriodEnd
        )
            return null;
        var column = new Column(annual);
        return column.IsYear && Evidence.ProvenGross.ContainsKey(column)
            ? _refusedRevenue.Basis(annual, concepts)
            : null;
    }

    /// <summary>
    /// Whether the figure is a sum no one filing states (<see cref="BankSplitQuarter"/>). It belongs to the issuer's
    /// series alone: a period read by itself holds none.
    /// </summary>
    public bool NeedsTwoReports(FinancialFact selected) =>
        selected?.FinancialConceptId == BankTopLine.ConceptId
        && _splits.Exists(sum => RevenuePeriod.Of(sum).IsSamePeriodAs(RevenuePeriod.Of(selected)));

    public bool Refuses(FinancialFact selected) =>
        Refused.Any(f => RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(selected)));

    /// <summary>The interest line used by the revenue alias.</summary>
    public FinancialFact RevenueInterest(FinancialFact fact) =>
        _noninterest == null ? fact : _noninterest.ReadInterest(fact);

    /// <summary>The full noninterest line used by the alias, when the filed tag is a component.</summary>
    public FinancialFact RevenueNoninterest(FinancialFact fact) =>
        _noninterest == null ? fact : _noninterest.ReadNoninterest(fact);

    /// <summary>Whether the sum remains compatible with a later filing that expressly changes a component.</summary>
    public bool AcceptsRevenue(FinancialFact sum) =>
        sum == null || _noninterest?.Refuses(sum) != true;

    /// <summary>The quarter labels whose tagged component cannot be restored by a remainder.</summary>
    public IEnumerable<FinancialFact> UnsupportedComponentQuarters =>
        _noninterest?.UnsupportedQuarters() ?? [];

    /// <summary>Whether the inputs of a local revenue calculation can stand for their full filed lines.</summary>
    public bool AcceptsRevenueRemainder(FinancialFact fact)
    {
        if (fact == null)
            return true;
        if (fact.WorkedOutFrom is { } sources && !sources.All(AcceptsInput))
            return false;
        return _noninterest == null
            || fact.BankParts is not { } parts
            || AcceptsInterest(parts.NetInterestIncome)
                && AcceptsNoninterest(parts.NoninterestIncome);

        bool AcceptsInput(FinancialFact source) =>
            source.WorkedOutFrom != null || source.BankParts != null
                ? AcceptsRevenueRemainder(source)
                : !WithholdsReportedComponent(source) && !WithholdsFiledZero(source);

        bool AcceptsInterest(FinancialFact source) =>
            source.WorkedOutFrom is { } earlier
                ? earlier.All(AcceptsInterest)
                : !HoldsGrossInterest(source) && _noninterest.ReadInterest(source) != null;

        bool AcceptsNoninterest(FinancialFact source) =>
            source.WorkedOutFrom is { } earlier
                ? earlier.All(AcceptsNoninterest)
                : !_noninterest.IsRejectedComponent(source);
    }

    /// <summary>
    /// The US GAAP tag a candidate's own column must include for
    /// <see cref="WithholdsReportedComponent"/> to refuse it as a part of a noninterest total using facts alone.
    /// This can screen candidates before loading their witnesses. Earlier filings
    /// may still be needed to establish the fiscal label of the exact span.
    /// </summary>
    public static string ReportedComponentFactAnchor => BankNoninterestEvidence.OtherIncomeTag;

    /// <summary>
    /// The US GAAP tag a candidate's own column must include for <see cref="WithholdsReportedComponent"/> to refuse
    /// it beside a net interest tag that holds gross interest. That column is the only witness this needs, so a
    /// caller that screens has to accept either anchor.
    /// </summary>
    public static string GrossInterestPartFactAnchor => AfterProvision;

    /// <summary>The us-gaap tags whose facts <see cref="Of"/> takes.</summary>
    public static IReadOnlyList<string> EvidenceTags { get; } =
    [
        .. Tags,
        BankNoninterestEvidence.OtherIncomeTag,
        BankNoninterestEvidence.InterestExpenseOperatingTag,
        BankNoninterestEvidence.NetImpairmentTag,
    ];

    /// <summary>
    /// One proven sum a period, dated and sourced as the filing that proves it: where a proof needs two, as the later,
    /// so no reader can take the figure for known before that day.
    /// </summary>
    public IReadOnlyList<FinancialFact> Sums { get; }

    /// <summary>The proven sum of the period a figure is for, under the figure's own fiscal stamp; null without one.</summary>
    public FinancialFact For(FinancialFact selected)
    {
        var period = RevenuePeriod.Of(selected);
        return Sums.FirstOrDefault(sum =>
                RevenuePeriod.Of(sum).IsSamePeriodAs(period) && AcceptsRevenue(sum)
            )
            ?.Restamped(selected.FiscalYear, selected.FiscalPeriod);
    }

    /// <summary>
    /// The bank sums whose own filing proves both of their lines on its other ones: net interest income by a route the
    /// filing states, with none that disagrees, and the sum by its pre-tax income and costs, to the unit. Each carries
    /// the filing and day that prove it. That is enough to show a sum in place of a fee where the bank's other years say
    /// nothing of the measure (<see cref="BankFeeYears.WithoutFeesInside"/>).
    /// </summary>
    /// <param name="facts">As <see cref="Of(IEnumerable{ValueTuple{string, FinancialFact}})"/> takes them.</param>
    /// <param name="proof">The proof read from the same facts: a line it rules out completes nothing.</param>
    public static List<FinancialFact> CompleteSums(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        BankSumProof proof
    )
    {
        var evidence = new BankSumEvidence(facts);
        return evidence
            .Columns.Where(c =>
                IsComplete(evidence, c)
                && evidence
                    .Facts(c, NetInterest)
                    .TrueForAll(f => ReferenceEquals(proof.RevenueInterest(f), f))
                && evidence
                    .Facts(c, Noninterest)
                    .TrueForAll(f => ReferenceEquals(proof.RevenueNoninterest(f), f))
            )
            .Select(c => Stated(evidence, c, Sum(evidence, c)))
            .ToList();
    }

    private static bool IsComplete(BankSumEvidence evidence, Column column)
    {
        if (
            !column.IsPeriodic
            || !CurrencyUnits.IsCurrency(column.Period.Unit)
            || evidence.GrossColumns.Contains(column)
            || !IsPair(evidence, column)
            || Sum(evidence, column) <= 0m
            || evidence.States(column, ForeignPretax)
            || evidence.Amount(column, [.. Pretax, DomesticPretax]) is not { } pretax
            || evidence.Amount(column, Costs) is not { } costs
        )
            return false;
        var facts = evidence.Facts(column, Tags);
        if (
            facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().Count() > 1
            || !facts.TrueForAll(f => StatementQuarterDerivation.OneBasis(f, facts[0]))
        )
            return false;

        var net = evidence.Amount(column, NetInterest).Value;
        var after = evidence.Amount(column, AfterProvision);
        // A filing can tag a provision for loans beside one for all credit losses. The line after it says which it takes.
        var provisions = evidence.Facts(column, Provision).ConvertAll(f => f.Value);
        var byGross =
            evidence.Amount(column, GrossInterest) - evidence.Amount(column, InterestExpense);
        var byProvision = after != null && provisions.Contains(net - after.Value);
        var grossDisagrees = byGross != null && byGross != net;
        var provisionDisagrees = after != null && provisions.Count > 0 && !byProvision;
        var hasTwoLinesAfter = after == null && evidence.States(column, AfterProvision);
        var hasNoRoute = byGross == null && !byProvision;
        if (grossDisagrees || provisionDisagrees || hasTwoLinesAfter || hasNoRoute)
            return false;
        // Without a line after it, only one provision can close the statement. A lender without one states none, and then
        // its two lines less costs have to be the pre-tax income by themselves.
        return (after ?? net - ProvisionOf(evidence, column))
                + evidence.Amount(column, Noninterest)
                - costs
            == pretax;
    }

    /// <summary>The periodic filings whose statement could identify a noninterest total.</summary>
    public static IEnumerable<(Guid Issuer, string Accession)> ComponentStatementAccessions(
        IEnumerable<(string Tag, FinancialFact Fact)> facts
    ) => BankNoninterestEvidence.Accessions(new BankSumEvidence(facts));

    /// <summary>Proves bank revenue sums from the supplied facts alone.</summary>
    /// <param name="facts">The issuer's consolidated flows under <see cref="EvidenceTags"/>, each with its tag.</param>
    public static BankSumProof Of(IEnumerable<(string Tag, FinancialFact Fact)> facts) =>
        Of(facts, []);

    /// <summary>Prove bank sums using the stored facts and the filings' published statements.</summary>
    public static BankSumProof Of(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        IReadOnlyCollection<PublishedIncomeStatement> statements
    ) => Of(facts, statements, []);

    /// <summary>
    /// Prove bank revenue, including signed totals whose source documents the caller confirms.
    /// The facts and documents must be scoped to the same knowledge date.
    /// </summary>
    public static BankSumProof Of(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        IReadOnlyCollection<PublishedIncomeStatement> statements,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> signedFilings
    ) => Build(facts, statements, signedFilings: signedFilings, heldFilings: null);

    /// <summary>Prove bank sums using separate signed receipts and pending ownership evidence.</summary>
    public static BankSumProof OfWithOwnership(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        IReadOnlyCollection<PublishedIncomeStatement> statements,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> signedFilings,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> heldFilings
    ) => Build(facts, statements, signedFilings: signedFilings, heldFilings: heldFilings);

    private static BankSumProof Build(
        IEnumerable<(string Tag, FinancialFact Fact)> facts,
        IReadOnlyCollection<PublishedIncomeStatement> statements,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> signedFilings,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> heldFilings
    )
    {
        var source = facts.ToList();
        var original = new BankSumEvidence(source);
        var components = BankNoninterestEvidence.Read(original, statements, heldFilings);
        var evidence = components.IsEmpty
            ? original
            : new BankSumEvidence(
                source
                    .Select(pair =>
                        (
                            pair.Tag,
                            Fact: pair.Tag switch
                            {
                                NetInterest => components.ReadInterest(pair.Fact),
                                Noninterest => components.ReadNoninterest(pair.Fact),
                                _ => pair.Fact,
                            }
                        )
                    )
                    .Where(pair => pair.Fact != null),
                original
            );
        var periods = evidence
            .Columns.Where(c =>
                evidence.GrossColumns.Contains(c) || c.IsQuarter && IsPair(evidence, c)
            )
            .Select(c => c.Period)
            .Distinct()
            .ToList();
        var proven = new List<(Column Column, decimal Total)>();
        var refused = new List<FinancialFact>();
        var refusedSpans = new HashSet<RevenuePeriod>();
        foreach (var period in periods)
        {
            var (proof, isRefused) = Prove(evidence, period);
            if (isRefused)
            {
                refused.Add(
                    Stated(
                        evidence,
                        Filings(evidence, period).First(evidence.GrossColumns.Contains),
                        0m
                    )
                );
                // A revenue tag is judged on its own dates, so a refusal of dates a day apart does not reach it.
                if (evidence.GrossColumns.Any(c => c.Period == period))
                    refusedSpans.Add(period);
            }
            else if (
                proof is { } found
                && found.Total > 0m
                && !proven.Exists(p => p.Column.Period.IsSamePeriodAs(found.Column.Period))
            )
                proven.Add(found);
        }
        proven.AddRange(FourthQuarters(evidence, proven));
        // A split-tag quarter proves only its own span, never a fourth quarter in the
        // corroborating report's block.
        var splits = BankSplitQuarter
            .Prove(evidence)
            .Select(split => Stated(evidence, split.Quarter, split.Total, split.KnownFrom))
            .ToList();
        // Ordinary issuers also report interest. Require the bank's own after-provision
        // line and noninterest costs before treating an unpaired component as bank evidence.
        var partial = evidence
            .Columns.Where(c =>
                evidence.Amount(c, AfterProvision) != null
                && evidence.Amount(c, Costs) != null
                && !IsPair(evidence, c)
                && evidence.Amount(c, NetInterest, Noninterest) > 0m
            )
            .Select(c => (c.Period, evidence.Amount(c, NetInterest, Noninterest).Value))
            .Concat(components.RefusedParts(original))
            .ToList();
        var negative = ReadNegative(original, components, signedFilings);
        // An earlier reading must still withhold the components whose ownership was pending by then.
        var dated = BankPeriodEvidence.Of(
            evidence,
            day =>
                Build(
                    source.Where(pair => pair.Fact.FiledDate <= day),
                    [.. statements.Where(statement => statement.FiledDate <= day)],
                    signedFilings: [],
                    heldFilings: heldFilings == null
                        ? null
                        : [.. heldFilings.Where(filing => filing.FiledDate <= day)]
                ).Periods
        );
        var zeros = BankFiledZeros.Read(original, components);
        if (
            negative.Count == 0
            && proven.Count == 0
            && splits.Count == 0
            && evidence.GrossColumns.Count == 0
            && partial.Count == 0
            && components.IsEmpty
        )
            return dated == null && zeros.IsEmpty
                ? None
                : new([], [], new HashSet<Column>()) { Periods = dated, Zeros = zeros };
        return new(
            [.. proven.Select(proof => Stated(evidence, proof.Column, proof.Total)), .. splits],
            refused,
            evidence.GrossColumns,
            partial,
            splits,
            evidence,
            components,
            negative,
            original,
            // Without noninterest income in any filing there is no bank sum a revenue tag could be mistaken for.
            evidence.GrossColumns.Count == 0
            || !evidence.Columns.Any(c => evidence.States(c, [Noninterest, .. NoninterestParts]))
                ? null
                : new(evidence, refusedSpans)
        )
        {
            Periods = dated,
            Zeros = zeros,
        };
    }

    /// <summary>Documents to verify for columns whose own signed facts reconcile a negative total.</summary>
    public static IEnumerable<Guid> CandidateNegativeRevenueDocuments(
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> facts
    )
    {
        var possible = facts
            .Where(pair => pair.Fact.Value < 0m && pair.Tag is NetInterest or Noninterest)
            .Select(pair => new Column(pair.Fact))
            .ToHashSet();
        if (possible.Count == 0)
            return [];
        return new BankSumEvidence(facts.Where(pair => possible.Contains(new Column(pair.Fact))))
            .ReconciledNegativeColumns()
            .Select(proof => proof.Interest.DocumentId.Value)
            .Distinct();
    }

    /// <summary>True only for a separately verified, directly filed negative bank-revenue value.</summary>
    public static bool IsVerifiedNegativeRevenue(FinancialFact fact) =>
        fact?.BankParts is { IsVerifiedNegative: true };

    /// <summary>Verified negative amounts on the requested filing basis, for revenue display only.</summary>
    public List<FinancialFact> ReadVerifiedNegativeRevenue(
        bool asOriginallyReported = false,
        Equibles.Sec.Data.Models.DocumentType formFilter = null
    ) =>
        _negative.Count == 0
            ? []
            : FlowFactRows.Pick(
                _negative
                    .Where(proof =>
                        asOriginallyReported
                            ? !proof.OriginalContradicted
                            : !proof.LatestContradicted
                                && !Refuses(proof.Total)
                                && AcceptsRevenue(proof.Total)
                    )
                    .Select(proof => proof.Total)
                    .ToList(),
                new Dictionary<Guid, int> { [BankTopLine.ConceptId] = 0 },
                asOriginallyReported,
                formFilter,
                // The proof requires each signed filing label to match its span.
                yearsFromReports: false
            );

    /// <summary>Insert filed losses only after the normal selection and every derived row are complete.</summary>
    public List<FinancialFact> FillVerifiedNegativeRevenue(
        List<FinancialFact> rows,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        bool asOriginallyReported = false,
        Equibles.Sec.Data.Models.DocumentType formFilter = null,
        Func<FinancialFact, bool> inScope = null
    ) =>
        FillVerifiedNegativeRevenueForPeriods(
            rows,
            rows,
            [],
            concepts,
            asOriginallyReported,
            formFilter,
            inScope,
            eligible: null
        ).Rows;

    /// <summary>
    /// Uses the displayed basis for conflicts and lets a verified loss displace a fee input
    /// of a requested calculation. Only a loss in scope is added to the rows.
    /// </summary>
    public (
        List<FinancialFact> Rows,
        Func<FinancialFact, bool> KeepingInputs
    ) FillVerifiedNegativeRevenueForPeriods(
        List<FinancialFact> rows,
        List<FinancialFact> displayed,
        IEnumerable<FinancialFact> dependents,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        bool asOriginallyReported,
        Equibles.Sec.Data.Models.DocumentType formFilter,
        Func<FinancialFact, bool> inScope,
        Func<FinancialFact, bool> eligible
    )
    {
        if (_negative.Count == 0)
            return (rows, _ => true);

        var signed = ReadVerifiedNegativeRevenue(asOriginallyReported, formFilter)
            .FindAll(total =>
                eligible?.Invoke(total) != false
                && (
                    inScope?.Invoke(total) != false
                    || dependents.Any(row =>
                        row.WorkedOutFrom?.Any(input => Replaces(total, input)) == true
                    )
                )
                && !displayed.Exists(row => CoversOrConflicts(total, row))
            );
        if (signed.Count == 0)
            return (rows, _ => true);

        // A first-filed calculation can use an earlier vintage of the same fee span.
        bool Keeping(FinancialFact row) => !signed.Exists(total => Replaces(total, row));
        bool Replaces(FinancialFact total, FinancialFact row) =>
            ReplacesFee(total, row, concepts.GetValueOrDefault(row.FinancialConceptId))
            || row.WorkedOutFrom?.Any(input => Replaces(total, input)) == true;
        return (
            [.. rows.Where(Keeping), .. signed.Where(total => inScope?.Invoke(total) != false)],
            Keeping
        );

        bool CoversOrConflicts(FinancialFact total, FinancialFact row)
        {
            if (row.EquityIssuerId != total.EquityIssuerId)
                return false;
            var concept = concepts.GetValueOrDefault(row.FinancialConceptId);
            if (
                (row.FiscalYear, row.FiscalPeriod) == (total.FiscalYear, total.FiscalPeriod)
                || RevenuePeriod.Of(row).IsSamePeriodAs(RevenuePeriod.Of(total))
            )
                return !ReplacesFee(total, row, concept);

            // Fees of other periods stay in the series. A different revenue basis
            // still prevents reading the loss alongside the rest of the fiscal year.
            return row.FiscalYear == total.FiscalYear
                && row.FinancialConceptId != BankTopLine.ConceptId
                && !BankTopLine.IsFee(concept);
        }
    }

    /// <summary>A calculation of a fee cannot stand for a directly proved bank loss.</summary>
    public static bool ReplacesFeeRemainder(
        FinancialFact negative,
        FinancialFact candidate,
        FinancialConceptAliases.ConceptRef concept
    ) => candidate?.WorkedOutFrom != null && ReplacesFee(negative, candidate, concept);

    /// <summary>A filed or calculated fee cannot stand for a directly proved loss of the same fiscal span.</summary>
    public static bool ReplacesFee(
        FinancialFact negative,
        FinancialFact candidate,
        FinancialConceptAliases.ConceptRef concept
    ) =>
        IsVerifiedNegativeRevenue(negative)
        && candidate != null
        && BankTopLine.IsFee(concept)
        && RevenuePeriod.Of(candidate) == RevenuePeriod.Of(negative)
        && (candidate.FiscalYear, candidate.FiscalPeriod)
            == (negative.FiscalYear, negative.FiscalPeriod);

    private static List<NegativeReading> ReadNegative(
        BankSumEvidence evidence,
        BankNoninterestEvidence components,
        IReadOnlyCollection<PublishedIncomeStatement.SourceFiling> filings
    )
    {
        if (filings.Count == 0)
            return [];

        var documents = filings.ToLookup(f => f.DocumentId);
        var results = new List<NegativeReading>();
        foreach (var proof in evidence.ReconciledNegativeColumns())
        {
            var column = proof.Column;
            if (
                documents[proof.Interest.DocumentId.Value].Distinct().ToList() is not [var filing]
                || filing.EquityIssuerId != column.Period.IssuerId
                || filing.AccessionNumber != column.Accession
                || filing.Form != column.Form
                || filing.FiledDate != column.Filed
                || filing.PeriodEnd < column.Period.End
                || filing.PeriodEnd > column.Filed
                || !ReferenceEquals(components.ReadInterest(proof.Interest), proof.Interest)
                || !ReferenceEquals(components.ReadNoninterest(proof.Other), proof.Other)
                || !HasFiledPeriodLabel(evidence, proof)
            )
                continue;

            var row = proof.Interest.RestampedAsComputed(
                proof.Interest.FiscalYear,
                proof.Interest.FiscalPeriod
            );
            row.FinancialConceptId = BankTopLine.ConceptId;
            row.Value = proof.Total;
            BankTopLine.SetParts(row, proof.Interest, proof.Other);
            row.BankParts = row.BankParts with { IsVerifiedNegative = true };
            var conflicts = evidence
                .Columns.Where(other =>
                    other != column
                    && other.Filed >= other.Period.End
                    && (other.Filed < column.Filed || other.Rank <= column.Rank)
                    && other.Period.IsSamePeriodAs(column.Period)
                    && evidence.ConflictsWith(proof, other)
                )
                .ToList();
            // An undated column cannot establish an earlier reading. An earlier dated
            // contradiction bars the original reading even when the later report proves a new one.
            results.Add(
                new(
                    row,
                    OriginalContradicted: conflicts.Exists(other => other.Filed <= column.Filed),
                    LatestContradicted: conflicts.Exists(other => other.Filed >= column.Filed)
                )
            );
        }
        return results;
    }

    private static bool HasFiledPeriodLabel(BankSumEvidence evidence, NegativeColumn proof)
    {
        var column = proof.Column;
        var versions = evidence
            .Columns.Where(c =>
                (
                    c.IsPeriodic
                    || column.IsYear && FinancialFactSourcePriority.IsInterimPeriodicForm(c.Form)
                )
                && c.Period == column.Period
                && c.Filed >= c.Period.End
                && c.Filed <= column.Filed
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
        return BankSpanLabel.Identify(evidence, versions, column.IsYear) is { } identified
            && evidence
                .Facts(identified, Tags)
                .Exists(f =>
                    (f.FiscalYear, f.FiscalPeriod)
                    == (proof.Interest.FiscalYear, proof.Interest.FiscalPeriod)
                );
    }

    private static bool IsPair(BankSumEvidence evidence, Column column) =>
        evidence.Amount(column, NetInterest) != null
        && evidence.Amount(column, Noninterest) != null;

    private static decimal Sum(BankSumEvidence evidence, Column pair) =>
        evidence.Amount(pair, NetInterest).Value + evidence.Amount(pair, Noninterest).Value;

    // The filings of one period, the most authoritative first, as FiledBankRevenue ranks them.
    private static List<Column> Filings(BankSumEvidence evidence, RevenuePeriod period) =>
        evidence
            .Columns.Where(c =>
                c.Period.IsSamePeriodAs(period)
                && (
                    evidence.States(c, NetInterest, Noninterest)
                    || evidence.GrossColumns.Contains(c)
                )
            )
            .OrderBy(c => c.Rank)
            .ThenByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ThenByDescending(c => (c.Period.Start, c.Period.End))
            .ToList();

    private static bool Moves(BankSumEvidence evidence, Column later, Column pair) =>
        Moves(evidence, later, pair, NetInterest)
        || Moves(evidence, later, pair, Noninterest)
        // The arithmetic is exact, so what it leaves of a wrong tag has to be the pair's figure.
        || evidence.GrossColumns.Contains(later)
            && NetOf(evidence, later) != evidence.Amount(pair, NetInterest);

    private static bool Moves(BankSumEvidence evidence, Column later, Column pair, string part) =>
        evidence.States(later, part)
        && !(
            evidence.Amount(later, part) is { } amount
            && FiledBankRevenue.SameWithinRounding(amount, evidence.Amount(pair, part).Value)
        );

    private static ((Column Column, decimal Total)? Proof, bool IsRefused) Prove(
        BankSumEvidence evidence,
        RevenuePeriod period
    )
    {
        var filings = Filings(evidence, period);
        var gross = filings.FindIndex(evidence.GrossColumns.Contains);
        var at = filings.FindIndex(c => IsPair(evidence, c));
        if (at < 0)
            // No filing states a sound pair, so only the wrongly tagged filing's own statement can close on one total.
            return
                Closed(evidence, filings[gross]) is { } closed
                && filings[..gross]
                    .TrueForAll(c =>
                        !evidence.States(c, Noninterest)
                        || evidence.Amount(c, Noninterest)
                            == evidence.Amount(filings[gross], Noninterest)
                        || Closed(evidence, c) == closed
                    )
                ? ((filings[gross], closed), false)
                : (null, true);

        var (pair, above) = (filings[at], filings[..at]);
        var moving = above.FindAll(c => Moves(evidence, c, pair));
        if (moving.Count == 0)
            return (null, false);
        var total = Sum(evidence, pair);
        // A filing that dates the period otherwise proves nothing of this span.
        if (moving.TrueForAll(c => c.Period == pair.Period))
        {
            if (moving.TrueForAll(c => Closed(evidence, c) == total))
                return ((moving[0], total), false);
            if (
                moving.TrueForAll(c => IsIsolatedSlip(evidence, c, pair))
                || moving.TrueForAll(c => IsMisdatedBlock(evidence, c, pair))
                || BankGrossInterestPartition.DocumentOf(evidence, pair) is { } document
                    && evidence.Facts(pair, Tags).All(f => f.DocumentId == document)
                    && ClosesPair(evidence, pair)
                    && moving.TrueForAll(c => RepeatsPartitionPair(evidence, c, pair))
            )
                return ((pair, total), false);
        }
        return (null, gross >= 0);
    }

    // Keep a pair its own report proves where the later note contests neither component once the tag is refused.
    private static bool RepeatsPartitionPair(BankSumEvidence evidence, Column note, Column pair) =>
        evidence.GrossInterestPartitions.ContainsKey(note)
        && BankGrossInterestPartition.TaggedQuarter(evidence, note) is { } amounts
        && amounts.Net == evidence.Amount(pair, NetInterest)
        && amounts.Expense == evidence.Amount(pair, InterestExpense)
        && amounts.Gross == evidence.Amount(pair, GrossInterest)
        && (
            !evidence.States(note, Noninterest)
            || evidence.Amount(note, Noninterest) == evidence.Amount(pair, Noninterest)
        );

    // A quarter without a provision tags none.
    private static decimal? ProvisionOf(BankSumEvidence evidence, Column column) =>
        evidence.States(column, Provision) ? evidence.Amount(column, Provision) : 0m;

    // Net interest income by the filing's own arithmetic, once for each of the two routes it states.
    private static List<decimal> NetInterestRoutes(BankSumEvidence evidence, Column column) =>
        [
            .. new[]
            {
                evidence.Amount(column, GrossInterest) - evidence.Amount(column, InterestExpense),
                evidence.Amount(column, AfterProvision) + ProvisionOf(evidence, column),
            }
                .Where(route => route != null)
                .Select(route => route.Value),
        ];

    // The column's net interest income: as tagged, where every route agrees, or by both routes where it tags none.
    private static decimal? NetOf(BankSumEvidence evidence, Column column)
    {
        var routes = NetInterestRoutes(evidence, column);
        decimal? net =
            evidence.States(column, NetInterest) ? evidence.Amount(column, NetInterest)
            : routes.Count == 2 ? routes[0]
            : null;
        return routes.Exists(route => route != net) ? null : net;
    }

    /// <summary>
    /// The column's net interest income where at least one route the filing states reaches it and none disagrees.
    /// </summary>
    internal static decimal? ReconciledNetOf(BankSumEvidence evidence, Column column) =>
        NetInterestRoutes(evidence, column).Count > 0 ? NetOf(evidence, column) : null;

    /// <summary>
    /// The total a filing's income statement closes on: its income is, to the last digit, its pre-tax income, costs and
    /// provision, every line signed as filed. Two lines can stand beside a total and each has one place. Securities
    /// gains are income (S&amp;T's 10-K for 2017 leaves 3.617 million out of the noninterest income it tags); gains
    /// on foreclosed property lower costs and never touch income. A line the total already holds closes it without.
    /// </summary>
    internal static decimal? Closed(BankSumEvidence evidence, Column column)
    {
        var spent =
            PretaxOf(evidence, column)
            + evidence.Amount(column, Costs)
            + evidence.Amount(column, Provision);
        if (NetOf(evidence, column) is not { } net || spent == null)
            return null;
        if (!evidence.States(column, Noninterest))
            return net + Split(evidence, column) == spent ? spent : null;
        if (
            NetInterestRoutes(evidence, column).Count != 2
            || evidence.Amount(column, Noninterest) is not { } noninterest
        )
            return null;
        var income = net + noninterest;
        if (evidence.States(column, SecuritiesGains))
            return income == spent || income + evidence.Amount(column, SecuritiesGains) == spent
                ? spent
                : null;
        return income == spent || income == spent - evidence.Amount(column, PropertyGains)
            ? income
            : null;
    }

    private static decimal? Split(BankSumEvidence evidence, Column column)
    {
        decimal? sum = 0m;
        foreach (var part in NoninterestParts)
            sum += evidence.Amount(column, part);
        return sum;
    }

    // Pre-tax income of domestic operations is the company's only where the filing leaves nothing out of it: no foreign
    // line, and four quarters that add up to a year whose tax and profit close on it, line by line.
    private static decimal? PretaxOf(BankSumEvidence evidence, Column column)
    {
        if (evidence.States(column, Pretax))
            return
                evidence.States(column, DomesticPretax, ForeignPretax)
                && evidence.Amount(column, [.. Pretax, DomesticPretax]) == null
                ? null
                : evidence.Amount(column, Pretax);
        if (
            evidence.Amount(column, DomesticPretax) is not { } domestic
            || evidence.States(column, ForeignPretax)
            || evidence.YearOf(column) is not { } block
            || evidence.States(block.Year, ForeignPretax)
            || evidence.States(block.Year, Pretax)
                && evidence.Amount(block.Year, [.. Pretax, DomesticPretax]) == null
            || evidence.Amount(block.Year, DomesticPretax) - evidence.Amount(block.Year, Tax)
                is not { } afterTax
            || afterTax != evidence.Amount(block.Year, Profit)
        )
            return null;
        string[] lines = [DomesticPretax, Profit, NetInterest, Costs, GrossInterest];
        return
            lines.All(line =>
                AddsUp(c => evidence.Amount(c, line), evidence.Amount(block.Year, line))
            )
            && Provision.Any(line =>
                AddsUp(c => evidence.Amount(c, line), evidence.Amount(block.Year, line))
            )
            && AddsUp(c => Split(evidence, c), evidence.Amount(block.Year, Noninterest))
            ? domestic
            : null;

        bool AddsUp(Func<Column, decimal?> line, decimal? year)
        {
            decimal? sum = 0m;
            foreach (var quarter in block.Quarters)
                sum += line(quarter);
            return sum != null && sum == year;
        }
    }

    // Whether some periodic report states the pair's very figures and proves them: net interest income by both routes,
    // and the sum by its pre-tax income, costs and provision.
    private static bool IsProvenPair(BankSumEvidence evidence, Column pair) =>
        evidence.Columns.Any(c =>
            c.Period == pair.Period
            && evidence.Amount(c, NetInterest) == evidence.Amount(pair, NetInterest)
            && evidence.Amount(c, Noninterest) == evidence.Amount(pair, Noninterest)
            && ClosesPair(evidence, c)
        );

    private static bool ClosesPair(BankSumEvidence evidence, Column column) =>
        column.IsPeriodic
        && IsPair(evidence, column)
        && NetInterestRoutes(evidence, column) is { Count: 2 } routes
        && routes.TrueForAll(route => route == evidence.Amount(column, NetInterest))
        && evidence.Amount(column, Pretax)
            + evidence.Amount(column, Costs)
            + ProvisionOf(evidence, column)
            == Sum(evidence, column);

    // CVB's 10-K for 2013 tags one quarter's net interest income 462.960 million where its own year less the other
    // three quarters leaves 62.960 million, the figure first filed, on the same earnings.
    private static bool IsIsolatedSlip(BankSumEvidence evidence, Column later, Column pair)
    {
        if (
            evidence.States(later, Noninterest)
            || evidence.Amount(later, NetInterest) is not { } slip
            || evidence.YearOf(later) is not { } block
            || !IsProvenPair(evidence, pair)
        )
            return false;
        decimal? others = 0m;
        foreach (var quarter in block.Quarters.Where(quarter => quarter != later))
        {
            var amount = evidence.Amount(quarter, NetInterest);
            others += amount;
            if (
                !evidence.Columns.Any(c =>
                    c.Period == quarter.Period
                    && c.Accession != later.Accession
                    && evidence.Amount(c, NetInterest) == amount
                )
            )
                return false;
        }
        var shared = Earnings
            .Where(line => evidence.States(later, line) && evidence.States(pair, line))
            .ToList();
        return evidence.Amount(block.Year, NetInterest) - others is { } own
            && own == evidence.Amount(pair, NetInterest)
            && own != slip
            && shared.Count > 0
            && shared.TrueForAll(line =>
                evidence.Amount(later, line) is { } earned && earned == evidence.Amount(pair, line)
            );
    }

    // Synovus' 10-K for 2013 dates its 2012 quarters to 2011: every line it shares with 2012 is that year's, in each
    // of the quarters, and it states those quarters nowhere else.
    private static bool IsMisdatedBlock(BankSumEvidence evidence, Column later, Column pair)
    {
        return IsProvenPair(evidence, pair) && IsColumnOf(1) != IsColumnOf(-1);

        bool IsColumnOf(int years)
        {
            var (quarters, own) = (0, false);
            foreach (
                var column in evidence
                    .Columns.Where(c =>
                        c == later.For(c.Period)
                        && c.IsQuarter
                        && c.Period.Start.Year == later.Period.Start.Year
                        && evidence.States(c, NetInterest)
                    )
                    .ToList()
            )
            {
                var before = evidence
                    .Columns.Where(c => c.Period == column.Period && c.Filed < column.Filed)
                    .ToList();
                var lines = MisdatedLines.Where(line => evidence.States(column, line)).ToList();
                if (lines.Count(line => before.Exists(c => Differs(c, line))) < 2)
                    continue;
                var dated = column.Period with
                {
                    Start = column.Period.Start.AddYears(years),
                    End = column.Period.End.AddYears(years),
                };
                var theirs = evidence
                    .Columns.Where(c =>
                        c.Period.IsSamePeriodAs(dated)
                        && c.Accession != column.Accession
                        && c.Filed <= column.Filed
                    )
                    .ToList();
                if (
                    lines.Count(line => theirs.Exists(c => evidence.States(c, line)))
                        < MinSharedLines
                    || theirs.Exists(c => lines.Exists(line => Differs(c, line)))
                    || evidence.Columns.Any(c =>
                        c == column.For(c.Period) && c.Period.IsSamePeriodAs(dated)
                    )
                )
                    return false;
                quarters++;
                own |= column == later;

                bool Differs(Column other, string line) =>
                    evidence.States(other, line)
                    && (
                        evidence.Amount(other, line) is not { } amount
                        || amount != evidence.Amount(column, line)
                    );
            }
            return own && quarters >= MinSharedQuarters;
        }
    }

    // An annual report that proves its reclassified quarters can state a fourth the same way, which no report states
    // as a pair. It is taken as printed where the year less the other three quarters agrees within rounding.
    private static List<(Column Column, decimal Total)> FourthQuarters(
        BankSumEvidence evidence,
        List<(Column Column, decimal Total)> proven
    )
    {
        var fourths = new List<(Column Column, decimal Total)>();
        foreach (var (column, _) in proven.Where(p => !IsPair(evidence, p.Column)))
        {
            if (evidence.YearOf(column) is not { } block)
                continue;
            var fourth = block.Quarters[3];
            if (
                proven.Concat(fourths).Any(p => p.Column.Period.IsSamePeriodAs(fourth.Period))
                || Filings(evidence, fourth.Period).Exists(c => IsPair(evidence, c))
                || Closed(evidence, fourth) is not (> 0m and var total)
                || TotalOf(block.Year.Period) - block.Quarters[..3].Sum(q => TotalOf(q.Period))
                    is not { } remainder
                || !FiledBankRevenue.SameWithinRounding(remainder, total)
            )
                continue;
            fourths.Add((fourth, total));
        }
        return fourths;

        decimal? TotalOf(RevenuePeriod period)
        {
            foreach (var (column, total) in proven)
                if (column.Period.IsSamePeriodAs(period))
                    return total;
            var pair = Filings(evidence, period).Find(c => IsPair(evidence, c));
            return pair.Accession != null && Sum(evidence, pair) is > 0m and var amount
                ? amount
                : null;
        }
    }

    private static FinancialFact Stated(
        BankSumEvidence evidence,
        Column column,
        decimal total,
        Column? knownFrom = null
    )
    {
        var operands = evidence.Facts(column, BankSumEvidence.Tags);
        var sum =
            total == 0m && evidence.GrossInterestPartitions.TryGetValue(column, out var block)
                ? operands[0].RestampedAsComputed(block.FiscalYear, block.QuarterLabel(column))
                : operands[0].RestampedAsComputed(operands[0].FiscalYear, operands[0].FiscalPeriod);
        sum.FinancialConceptId = BankTopLine.ConceptId;
        sum.Value = total;
        // A total proved by other lines (or a refused period) has no two reported parts.
        sum.BankParts = null;
        sum.Decimals = null;
        if (
            total > 0m
            && !evidence.GrossColumns.Contains(column)
            && evidence.Facts(column, NetInterest) is [var net]
            && evidence.Facts(column, Noninterest) is [var other]
            && net.Value + other.Value == total
        )
            BankTopLine.SetParts(sum, net, other);
        // One report's lines can be stored under several documents; then none is cited.
        if (operands.Exists(f => f.DocumentId != sum.DocumentId))
            sum.DocumentId = null;
        if (knownFrom is { } later && later != column)
        {
            // The quarter keeps its own name: an annual report can stamp the comparative into its own year.
            sum.FiledDate = later.Filed;
            sum.AccessionNumber = later.Accession;
            sum.Form = later.Form;
            var documents = evidence
                .Facts(later, BankSumEvidence.Tags)
                .Select(f => f.DocumentId)
                .Distinct()
                .ToList();
            sum.DocumentId = documents is [var document] ? document : null;
        }
        return sum;
    }
}
