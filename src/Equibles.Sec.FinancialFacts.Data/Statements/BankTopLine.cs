using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A bank's top line is net interest income plus noninterest income. Its <c>Revenues</c> tag can be
/// one slice of that (Zions FY2026 Q2: Revenues 182M against 677M net interest income plus 460M
/// noninterest income) or the same top line on another basis (US Bancorp FY2025: a
/// taxable-equivalent 28,656M against 16,649M plus 11,891M), and many banks tag no revenue concept
/// at all, so the sum stands in for the revenue alias wherever revenue is missing, partial or
/// restated. Revenue before interest expense is a broader line the filer states and is kept: it
/// sits above the sum by the period's interest expense (Raymond James, quarter ended 2020-12-31:
/// 2,260M against 165M plus 2,057M, with 38M of interest expense).
/// </summary>
public static class BankTopLine
{
    public const string RevenueAlias = "revenue";
    public const string NetInterestIncomeAlias = "net-interest-income";
    public const string NoninterestIncomeAlias = "noninterest-income";
    public const string InterestExpenseAlias = "interest-expense";

    /// <summary>The us-gaap tag of a bank's interest income before interest expense.</summary>
    public const string InterestIncomeTag = BankSumEvidence.GrossInterest;

    /// <summary>The us-gaap tags of the two lines, and those that tell whether the net interest one is net.</summary>
    public static IReadOnlyList<string> LineTags { get; } =
    [.. BankSumEvidence.NetInterestEvidenceTags, BankSumEvidence.Noninterest];

    /// <summary>
    /// Whether one filing's lines of one period show its net interest tag to be net: interest income less interest
    /// expense, or the line after the provision with the provision, comes to it.
    /// </summary>
    /// <param name="column">The filing's amounts under <see cref="LineTags"/>, each with its tag.</param>
    public static bool StatesNetInterest(IReadOnlyCollection<(string Tag, decimal Value)> column)
    {
        return One(BankSumEvidence.NetInterest) is { } net
            && (
                One(BankSumEvidence.GrossInterest) - One(BankSumEvidence.InterestExpense) == net
                || One(BankSumEvidence.AfterProvision) + One(BankSumEvidence.Provision) == net
            );

        decimal? One(params string[] tags) =>
            column
                .Where(line => tags.Contains(line.Tag))
                .Select(line => line.Value)
                .Distinct()
                .ToList()
                is [var amount]
                ? amount
                : null;
    }

    /// <summary>
    /// The concept id every summed fact carries. No stored concept has it, so a sum never collides
    /// with a component's own facts and its derived quarters subtract like any one concept.
    /// </summary>
    public static readonly Guid ConceptId = new("b4a1e7c2-3f5d-4e86-9a0b-6c2d8e1f7a53");

    // The same top line on another basis sits a fraction of a percent above the bank sum (a
    // taxable-equivalent adjustment); anything further above is a broader line. Revenue before
    // interest expense falls inside this margin when rates are low, so the margin alone cannot
    // tell the two apart: the period's interest expense or the filer's other periods do.
    private const decimal OtherBasisMargin = 0.02m;

    // Rounding between the revenue line and the three figures it is compared with.
    private const decimal InterestExpenseTolerance = 0.001m;

    /// <summary>
    /// True when <paramref name="concepts"/> is the revenue alias (or one of its synonyms, which
    /// resolve to the same list).
    /// </summary>
    public static bool IsRevenue(IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts) =>
        FinancialConceptAliases.TryResolve(RevenueAlias, out var revenue)
        && ReferenceEquals(revenue, concepts);

    /// <summary>A revenue tag that can be a fee inside noninterest income.</summary>
    public static bool IsFee(FinancialConceptAliases.ConceptRef concept) =>
        concept
            is {
                Taxonomy: FactTaxonomy.UsGaap,
                Tag: "RevenueFromContractWithCustomerExcludingAssessedTax"
                    or "RevenueFromContractWithCustomerIncludingAssessedTax"
                    or "RealEstateRevenueNet"
            };

    /// <summary>A revenue tag that names revenue net of interest expense, and so no broader measure.</summary>
    public static bool IsNetOfInterest(FinancialConceptAliases.ConceptRef concept) =>
        concept is { Taxonomy: FactTaxonomy.UsGaap, Tag: RevenueTotalProof.NetOfInterestExpense };

    /// <summary>Whether a local remainder uses a contract fee its own filing states as a component.</summary>
    public static bool UsesFeeRemainder(
        FinancialFact fact,
        FinancialConceptAliases.ConceptRef concept,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> noninterest
    )
    {
        if (fact?.WorkedOutFrom is not { } sources || !IsFee(concept))
            return false;
        var operands = sources.SelectMany(FiledInputs).ToList();
        var concepts = operands
            .Select(f => f.FinancialConceptId)
            .Distinct()
            .ToDictionary(id => id, _ => concept);
        var fees = new BankFeeLines(concepts, interest, noninterest);
        return operands.Exists(source => fees.AreInside(operands, source));

        static IEnumerable<FinancialFact> FiledInputs(FinancialFact source) =>
            source.WorkedOutFrom?.SelectMany(FiledInputs) ?? [source];
    }

    /// <summary>
    /// The revenue alias's facts with the bank sum folded in, and the pick priority that goes with
    /// them. A sum pairs the two components one filing states for one exact period. When the newest
    /// revenue period differs from the sum without being a broader line, revenue is a slice of the
    /// top line or states it on another basis, and the sums replace it in every fiscal year they
    /// reach except those an annual report totals before interest expense. Otherwise they only
    /// fill fiscal years with no revenue. A line above the sum is another
    /// basis only while none of its periods sits further above than that margin, so one filer keeps
    /// one basis through low and high rates; a caller holding a slice of the filer's history passes
    /// <paramref name="interestExpense"/>, which proves revenue before interest expense in the
    /// newest period alone. Each fiscal year keeps one
    /// measure, so a derived fourth quarter (the year less its first three quarters) never subtracts
    /// one measure from the other. Revenue figures their own filing shows to be slices of the top
    /// line drop first (<see cref="RevenueSlices"/>), and <paramref name="totals"/> puts each proven
    /// total in its part's place (<see cref="RevenueTotalProof"/>).
    /// </summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense = null,
        RevenueTotals totals = null
    ) =>
        Fold(
            revenue,
            netInterestIncome,
            noninterestIncome,
            revenuePriority,
            interestExpense,
            totals,
            null
        );

    /// <summary>Fold bank revenue with the concept identities needed to recognize proven component fees.</summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense,
        RevenueTotals totals,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts
    ) =>
        Fold(
            revenue,
            netInterestIncome,
            noninterestIncome,
            revenuePriority,
            interestExpense,
            totals,
            concepts,
            null,
            out _
        );

    /// <summary>Fold bank revenue and record candidates that their own filing rules out before the basis is chosen.</summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense,
        RevenueTotals totals,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        BankSumProof proof,
        out List<FinancialFact> withheld
    ) =>
        Fold(
            revenue,
            netInterestIncome,
            noninterestIncome,
            revenuePriority,
            interestExpense,
            totals,
            concepts,
            proof,
            asOriginallyReported: true,
            out withheld
        );

    /// <summary>
    /// The same fold for a reader that says which reading it wants. Each leaves out the candidates that cannot stand in
    /// it beside a refused bank sum (<see cref="BankSumProof.WithholdsRevenue"/>).
    /// </summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense,
        RevenueTotals totals,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        BankSumProof proof,
        bool asOriginallyReported,
        out List<FinancialFact> withheld
    ) =>
        Fold(
            revenue,
            netInterestIncome,
            noninterestIncome,
            revenuePriority,
            interestExpense,
            totals,
            concepts,
            proof,
            BankRevenueAfterProvision.None,
            asOriginallyReported,
            out withheld
        );

    /// <summary>
    /// The same fold, which also leaves out the lines after the loan loss provision before it chooses a basis. What takes
    /// their place is for <see cref="FillAfterProvision"/>.
    /// </summary>
    public static (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense,
        RevenueTotals totals,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        BankSumProof proof,
        BankRevenueAfterProvision afterProvisionRevenue,
        bool asOriginallyReported,
        out List<FinancialFact> withheld
    )
    {
        // A line after the loan loss provision is no revenue, so it leaves before anything is measured against it. The
        // proven total that stands in its place stays.
        List<FinancialFact> afterProvision = [];
        var totalsRead = totals ?? RevenueTotals.None;
        List<FinancialFact> inTheirPlace = [];
        if (!afterProvisionRevenue.IsEmpty)
        {
            var judged = new BankRevenueCandidates(
                proof ?? BankSumProof.None,
                netInterestIncome,
                noninterestIncome,
                concepts,
                asOriginallyReported
            )
            {
                AfterProvisionRevenue = afterProvisionRevenue,
                Revenue = revenue,
            };
            afterProvision = [.. revenue.Where(judged.IsAfterProvision)];
            inTheirPlace = totalsRead
                .Read(afterProvision)
                .FindAll(f => !judged.IsAfterProvision(f));
            revenue = Except(revenue, afterProvision);
        }
        // Every revenue read passes here, so a figure its own filing shows is a slice leaves first,
        // then a part its own filing proves is one gives its place to the total.
        List<FinancialFact> Candidates(IReadOnlyCollection<FinancialFact> tagged) =>
            [.. totalsRead.Read(RevenueSlices.Without(tagged)), .. inTheirPlace];
        var candidates = Candidates(revenue);
        // A zero beside a positive sum of its own filing states no revenue, so it settles neither the basis, nor what
        // another tag's figures are, nor which years need a sum.
        List<FinancialFact> zeros =
            proof == null ? [] : candidates.FindAll(proof.WithholdsFiledZero);
        if (zeros.Count > 0)
            candidates = RevenueSlices.Without(candidates.FindAll(f => !zeros.Contains(f)));
        withheld = [];
        if (proof != null)
        {
            // A note amount at a later period cannot decide the basis of the preceding years. Nor can a tag that cannot
            // stand make a slice of another tag's figure, so the others are judged again without it.
            bool CannotStand(FinancialFact f) =>
                proof.WithholdsReportedComponent(f)
                || proof.WithholdsRevenue(f, concepts, asOriginallyReported);
            List<FinancialFact> tagged = [.. revenue.Where(f => !zeros.Contains(f))];
            while (true)
            {
                var leaving = candidates
                    .Where(CannotStand)
                    .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
                withheld.AddRange(leaving);
                candidates.RemoveAll(leaving.Contains);
                // A copy that stands in another figure's place leaves the filed ones as they were.
                if (tagged.RemoveAll(leaving.Contains) == 0)
                    break;
                candidates = Candidates(tagged);
            }
        }
        withheld.AddRange(zeros);
        withheld.AddRange(afterProvision);
        revenue = candidates;
        if (proof != null)
            netInterestIncome = netInterestIncome.Where(f => !proof.HoldsGrossInterest(f)).ToList();
        var priority = new Dictionary<Guid, int>(revenuePriority);
        var sums = Sums(netInterestIncome, noninterestIncome);
        if (sums.Count == 0)
            return ([.. revenue], priority);

        var basis = new BankAnnualBasis(
            netInterestIncome,
            noninterestIncome,
            interestExpense ?? []
        );
        var fees =
            concepts == null
                ? null
                : new BankFeeLines(concepts, netInterestIncome, noninterestIncome);
        revenue = KeepComparableRevenue(revenue, sums, basis, fees, afterProvision);
        priority[ConceptId] = int.MaxValue;
        // What only stands under a zero's label is no figure of that year.
        var settled =
            zeros.Count == 0
                ? revenue
                : revenue.Where(f => !BankFiledZeros.IsBehind(f, zeros)).ToList();
        if (SumIsTopLineAtNewest(settled, sums, revenuePriority, interestExpense ?? []))
        {
            var sumYears = sums.Select(f => f.FiscalYear).ToHashSet();
            // A year its own annual report totals before interest expense must never acquire
            // net-interest quarters. A year whose total is the sum loses nothing to the sums.
            sumYears.ExceptWith(
                settled
                    .GroupBy(f => f.FiscalYear)
                    .Where(year =>
                        FinancialFactSeriesShaper.SelectAnnual(year, priority).Winner is { } annual
                        && basis.IsBeforeInterest(annual)
                    )
                    .Select(year => year.Key)
            );
            return (
                [
                    .. revenue.Where(f => !sumYears.Contains(f.FiscalYear)),
                    .. sums.Where(f => sumYears.Contains(f.FiscalYear)),
                ],
                priority
            );
        }
        return (FillYears([.. revenue], settled, sums), priority);
    }

    private static List<FinancialFact> Except(
        IReadOnlyCollection<FinancialFact> facts,
        List<FinancialFact> left
    )
    {
        var excluded = left.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        return [.. facts.Where(f => !excluded.Contains(f))];
    }

    /// <summary>
    /// The bank sums other filings state for the exact dates of tags left out beside a refused one, where nothing else is
    /// left for them.
    /// </summary>
    /// <param name="leftOut">What <see cref="Fold"/> left out.</param>
    /// <param name="facts">What the reading keeps.</param>
    public static List<FinancialFact> SumsBeside(
        IReadOnlyCollection<FinancialFact> leftOut,
        List<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        BankSumProof proof
    ) =>
        !proof.JudgesRevenue || leftOut.Count == 0
            ? []
            : Sums(netInterestIncome, noninterestIncome)
                .FindAll(sum =>
                    WithheldBankRevenue.LeavesEmpty(sum, leftOut, facts, proof.RefusesRevenueOf)
                );

    /// <summary>
    /// The reading with what the filings prove for the dates of the lines after the loan loss provision it left out: a
    /// standard total under another tag or in a later report, else the sum of the two lines.
    /// </summary>
    /// <param name="facts">What the reading keeps.</param>
    /// <param name="leftOut">Those lines (<see cref="BankRevenueCandidates.IsAfterProvision"/>).</param>
    /// <param name="revenue">The revenue alias's rows as filed, of the same knowledge date as the lines.</param>
    /// <param name="priority">The reading's own; it takes the sum's rank.</param>
    /// <param name="confirm">A sum as the newest reports still state it, or null.</param>
    public static (List<FinancialFact> Facts, WithheldBankRevenue Withheld) FillAfterProvision(
        List<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> leftOut,
        WithheldBankRevenue withheld,
        BankRevenueCandidates candidates,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        Dictionary<Guid, int> priority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        Func<FinancialFact, FinancialFact> confirm,
        bool asOriginallyReported
    )
    {
        var vacated = new VacatedBankRevenue(
            candidates,
            revenue,
            netInterestIncome,
            noninterestIncome,
            priority,
            f => IsFee(concepts?.GetValueOrDefault(f.FinancialConceptId)),
            confirm,
            asOriginallyReported
        );
        var filled = vacated.Fill(facts, leftOut);
        if (filled.Exists(f => f.FinancialConceptId == ConceptId))
            priority[ConceptId] = int.MaxValue;
        return (filled, withheld.WithRehomed(vacated.Rehomed));
    }

    /// <summary>Whether the row is a periodic filing's explicit revenue before interest expense.</summary>
    public static bool IsReportedBeforeInterest(
        FinancialFact fact,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> noninterest,
        IReadOnlyCollection<FinancialFact> expense
    ) => new BankAnnualBasis(interest, noninterest, expense).IsReportedBeforeInterest(fact);

    /// <summary>
    /// Classifies selected annual bank revenue using components held at the same knowledge date.
    /// Null leaves the existing comparison rules in place.
    /// </summary>
    public static Func<FinancialFact, BankRevenueBasis?> ReadAnnualBasis(
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> noninterest,
        IReadOnlyCollection<FinancialFact> expense
    ) => new BankAnnualBasis(interest, noninterest, expense).Classify;

    /// <summary>
    /// The sums of the years a reading would leave empty although one annual report states both lines
    /// (<see cref="ConfirmedBankYears"/>).
    /// </summary>
    public static List<FinancialFact> MissingYears(
        IReadOnlyCollection<FinancialFact> facts,
        WithheldBankRevenue withheld,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> noninterest,
        Func<FinancialFact, FinancialFact> confirm,
        bool asOriginallyReported
    ) =>
        ConfirmedBankYears.Missing(
            facts,
            withheld.Years,
            interest,
            noninterest,
            confirm,
            asOriginallyReported
        );

    /// <summary>What the filings prove of each annual total a reading shows (<see cref="BankAnnualMeasures"/>).</summary>
    /// <param name="provisionLines">The filings' rows under <see cref="BankProvisionLines.Tags"/>, of that date too.</param>
    /// <param name="interestIncome">The filings' lines under <see cref="InterestIncomeTag"/>, likewise.</param>
    /// <param name="revenue">The revenue alias's rows as filed, of the same knowledge date as the lines.</param>
    /// <param name="shown">The rows the reading shows.</param>
    /// <param name="concepts">The tag of each revenue concept.</param>
    /// <param name="candidates">Which filed totals can stand as revenue at all.</param>
    /// <param name="asOriginallyReported">Reads each total by its own filing alone, and the history as first reported.</param>
    public static BankAnnualMeasures ReadAnnualMeasures(
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> noninterest,
        IReadOnlyCollection<FinancialFact> expense,
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> provisionLines,
        IReadOnlyCollection<FinancialFact> interestIncome,
        BankSumProof proof,
        BankRevenueCandidates candidates,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> shown,
        bool asOriginallyReported = false
    ) =>
        new(
            new BankAnnualBasis(interest, noninterest, expense),
            provisionLines,
            interestIncome,
            annual => proof.StatedAnnualBasis(annual, concepts),
            annual => IsNetOfInterest(concepts?.GetValueOrDefault(annual.FinancialConceptId)),
            revenue,
            asOriginallyReported ? [] : [.. revenue.Where(f => !candidates.Withholds(f))],
            shown,
            asOriginallyReported
        );

    /// <summary>A filed net-revenue quarter beside a year reported before interest expense.</summary>
    public sealed record FiledQuarter(
        FinancialFact Revenue,
        FinancialFact NetInterestIncome,
        FinancialFact NoninterestIncome,
        FinancialFact AnnualRevenue
    );

    /// <summary>
    /// Net-revenue quarters the selected series leaves empty beside a verified before-interest year.
    /// Each quarter must have both of its own components in one filing. It is valid for a single-period
    /// read on that basis and supplies no input to the selected series.
    /// </summary>
    public static List<FiledQuarter> QuartersOnAnotherBasis(
        IReadOnlyCollection<FinancialFact> selected,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> other,
        IReadOnlyCollection<FinancialFact> expense,
        BankSumProof proof,
        bool asOriginallyReported
    )
    {
        var annual = selected
            .Where(f =>
                f.FiscalPeriod == SecFiscalPeriod.FullYear
                && f.FinancialConceptId != ConceptId
                && new BankSumEvidence.Column(f).IsYear
            )
            .ToList();
        if (annual.Count == 0 || interest.Count == 0 || other.Count == 0)
            return [];

        var basis = new BankAnnualBasis(interest, other, expense);
        var grossYears = annual
            .Where(basis.IsReportedBeforeInterest)
            .ToLookup(f => (f.EquityIssuerId, f.FiscalYear, f.Unit));
        if (grossYears.Count == 0)
            return [];

        var occupied = selected
            .Select(f => (f.EquityIssuerId, f.FiscalYear, f.FiscalPeriod, f.Unit))
            .ToHashSet();
        var facts = interest.Concat(other).ToList();
        var candidates = Sums(interest, other)
            .Where(f =>
                f.FiscalPeriod != SecFiscalPeriod.FullYear
                && new BankSumEvidence.Column(f) is { IsQuarter: true, IsPeriodic: true }
                && !occupied.Contains((f.EquityIssuerId, f.FiscalYear, f.FiscalPeriod, f.Unit))
                && grossYears.Contains((f.EquityIssuerId, f.FiscalYear, f.Unit))
            )
            .GroupBy(f => (f.EquityIssuerId, f.FiscalYear, f.FiscalPeriod, f.Unit));

        var quarters = new List<FiledQuarter>();
        foreach (var group in candidates)
        {
            if (
                group.Select(RevenuePeriod.Of).Distinct().ToList() is not [var span]
                || grossYears[(group.Key.EquityIssuerId, group.Key.FiscalYear, group.Key.Unit)]
                    .Where(y => y.PeriodStart <= span.Start && y.PeriodEnd >= span.End)
                    .ToList()
                    is not [var year]
            )
                continue;

            var shown = asOriginallyReported
                ? group
                    .Select(s => Confirm(s, ownFiling: true))
                    .OfType<FinancialFact>()
                    .OrderBy(f => f.FiledDate)
                    .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
                    .FirstOrDefault()
                : Confirm(group.First(), ownFiling: false);
            if (
                shown?.BankParts is { } parts
                && RevenuePeriod.Of(shown) == span
                && (asOriginallyReported || !proof.Refuses(shown) && proof.AcceptsRevenue(shown))
            )
                quarters.Add(new(shown, parts.NetInterestIncome, parts.NoninterestIncome, year));
        }

        return quarters;

        FinancialFact Confirm(FinancialFact sum, bool ownFiling)
        {
            var parts = sum.BankParts;
            var column = new BankSumEvidence.Column(sum);
            return FiledBankRevenue.Confirm(
                sum,
                ownFiling ? facts.Where(f => new BankSumEvidence.Column(f) == column) : facts,
                parts.NetInterestIncome.FinancialConceptId,
                parts.NoninterestIncome.FinancialConceptId
            );
        }
    }

    // An earlier net year and a subsequent own quarter on that basis establish one
    // series across a before-interest disclosure. A continuing gross series keeps its basis.
    // Where the filer tagged the line after its provision, its two lines alone do not say that it reported net.
    private static IReadOnlyCollection<FinancialFact> KeepComparableRevenue(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> sums,
        BankAnnualBasis basis,
        BankFeeLines fees,
        IReadOnlyCollection<FinancialFact> afterProvision
    )
    {
        var beforeInterest = revenue.Where(basis.IsReportedBeforeInterest).ToList();
        if (beforeInterest.Count == 0)
            return revenue;
        bool IsProvenFee(FinancialFact fact) =>
            fees?.IsLine(fact) == true && fees.AreInside(revenue, fact);
        var componentFees = revenue
            .Where(IsProvenFee)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        List<FinancialFact> tagged = [.. revenue, .. afterProvision];
        var annualSums = sums.Where(s =>
                s.FiscalPeriod == SecFiscalPeriod.FullYear
                && new BankSumEvidence.Column(s).IsYear
                && new BankSumEvidence.Column(s).IsPeriodic
            )
            .ToLookup(s => (s.EquityIssuerId, s.Unit));
        var netBasis = beforeInterest
            .GroupBy(f => (f.EquityIssuerId, f.Unit))
            .Where(group => group.Any(CarriesPriorNetYear) && ContinuesOnNetBasis(group))
            .Select(group => group.Key)
            .ToHashSet();
        if (netBasis.Count == 0)
            return revenue;
        var native = revenue
            .Where(f =>
                !componentFees.Contains(f) || !netBasis.Contains((f.EquityIssuerId, f.Unit))
            )
            .ToList();
        var gross = beforeInterest.ToHashSet(ReferenceEqualityComparer.Instance);
        // Keep the entire native year if a surviving row could keep FillYears from adding its net measure.
        var replacedYears = native
            .GroupBy(f => (f.EquityIssuerId, f.FiscalYear))
            .Where(year =>
                year.All(f => gross.Contains(f) && netBasis.Contains((f.EquityIssuerId, f.Unit)))
                && year.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear)
                    .All(f =>
                        annualSums[(f.EquityIssuerId, f.Unit)]
                            .Any(sum => RevenuePeriod.Of(sum) == RevenuePeriod.Of(f))
                    )
            )
            .Select(year => year.Key)
            .ToHashSet();
        return native
            .Where(f => !replacedYears.Contains((f.EquityIssuerId, f.FiscalYear)))
            .ToList();

        bool CarriesPriorNetYear(FinancialFact gross) =>
            new BankSumEvidence.Column(gross).IsYear
            && annualSums[(gross.EquityIssuerId, gross.Unit)]
                .Any(sum =>
                    RevenuePeriod.Of(sum) == RevenuePeriod.Of(gross)
                    && sum.FiledDate < gross.FiledDate
                    && !tagged.Exists(f =>
                        RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(sum))
                        && f.FiledDate <= sum.FiledDate
                        && !componentFees.Contains(f)
                        && !FiledBankRevenue.SameWithinRounding(f.Value, sum.Value)
                    )
                );

        bool ContinuesOnNetBasis(IGrouping<(Guid EquityIssuerId, string Unit), FinancialFact> group)
        {
            var lastGross = group.Max(f => f.PeriodEnd);
            var quarter = sums.Where(f =>
                    (f.EquityIssuerId, f.Unit) == group.Key
                    && f.PeriodEnd > lastGross
                    && new BankSumEvidence.Column(f).IsQuarter
                    && new BankSumEvidence.Column(f).IsPeriodic
                )
                .OrderByDescending(f => f.PeriodEnd)
                .ThenByDescending(f => f.FiledDate)
                .FirstOrDefault();
            return quarter != null
                && !tagged.Exists(f =>
                    RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(quarter))
                    && !componentFees.Contains(f)
                    && !FiledBankRevenue.SameWithinRounding(f.Value, quarter.Value)
                );
        }
    }

    private static List<FinancialFact> FillYears(
        List<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> settled,
        List<FinancialFact> sums
    )
    {
        var years = settled.Where(IsConsolidatedDuration).Select(f => f.FiscalYear).ToHashSet();
        return [.. facts, .. sums.Where(f => !years.Contains(f.FiscalYear))];
    }

    /// <summary>
    /// One period's top line, for a statement that shows a single period: the bank sum where the
    /// period has no revenue or its revenue is a slice or another basis of the sum, else the revenue.
    /// The components may come from different filings, as each statement line takes its own latest
    /// restatement; a derived component makes the sum derived. A single period shows none of the
    /// filer's history, so <paramref name="interestExpense"/> is what proves revenue before
    /// interest expense here.
    /// </summary>
    public static FinancialFact PickForPeriod(
        FinancialFact revenue,
        FinancialFact netInterestIncome,
        FinancialFact noninterestIncome,
        FinancialFact interestExpense = null
    )
    {
        if (
            netInterestIncome == null
            || noninterestIncome == null
            || NormalizedNetInterestIncome.IsDerived(netInterestIncome)
            || !IsConsolidatedDuration(netInterestIncome)
            || !IsConsolidatedDuration(noninterestIncome)
            || !SamePeriod(netInterestIncome, noninterestIncome)
        )
            return revenue;

        var sum = Sum(netInterestIncome, noninterestIncome);
        if (sum == null)
            return revenue;
        if (revenue == null)
            return sum;
        if (!SamePeriod(revenue, sum))
            return revenue;
        var samePeriodInterestExpense =
            interestExpense != null && SamePeriod(interestExpense, sum) ? interestExpense : null;
        return SumIsTopLine(revenue, sum, samePeriodInterestExpense) ? sum : revenue;
    }

    internal static List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome
    )
    {
        var noninterestByFiling = noninterestIncome
            .Where(IsConsolidatedDuration)
            .GroupBy(f => new BankSumEvidence.Column(f))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.FiledDate).First());
        return netInterestIncome
            .Where(f => IsConsolidatedDuration(f) && !NormalizedNetInterestIncome.IsDerived(f))
            .GroupBy(f => new BankSumEvidence.Column(f))
            .Select(g =>
                noninterestByFiling.TryGetValue(g.Key, out var noninterest)
                    ? Sum(
                        g.OrderByDescending(f => f.FiledDate).First(),
                        noninterest,
                        netInterestIncome,
                        noninterestIncome
                    )
                    : null
            )
            .OfType<FinancialFact>()
            .ToList();
    }

    // The newest revenue period as the alias reads it: the latest period end, its shortest span
    // (the discrete quarter beside the year-to-date), then the preferred tag and latest filing.
    private static bool SumIsTopLineAtNewest(
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyCollection<FinancialFact> sums,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyCollection<FinancialFact> interestExpense
    )
    {
        var newest = revenue
            .Where(IsConsolidatedDuration)
            .OrderByDescending(f => f.PeriodEnd)
            .ThenBy(Span)
            .ThenBy(f => revenuePriority.GetValueOrDefault(f.AliasRankConceptId, int.MaxValue))
            .ThenByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
        if (newest == null)
            return false;

        var sum = SumFor(newest, sums);
        var newestInterestExpense = interestExpense
            .Where(f => IsConsolidatedDuration(f) && SamePeriod(f, newest))
            .OrderByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();
        if (sum == null || !SumIsTopLine(newest, sum, newestInterestExpense))
            return false;
        return newest.Value < sum.Value
            || !revenue
                .Where(f =>
                    f.FinancialConceptId == newest.FinancialConceptId && IsConsolidatedDuration(f)
                )
                .Any(f => SumFor(f, sums) is { } own && IsBroaderLine(f, own));
    }

    private static FinancialFact SumFor(
        FinancialFact revenue,
        IReadOnlyCollection<FinancialFact> sums
    ) =>
        sums.Where(s => SamePeriod(s, revenue))
            .OrderByDescending(s => s.FiledDate)
            .ThenByDescending(s => s.AccessionNumber, StringComparer.Ordinal)
            .FirstOrDefault();

    // A negative or zero sum is no top line; a copy keeps EF-tracked components untouched.
    private static FinancialFact Sum(
        FinancialFact netInterestIncome,
        FinancialFact noninterestIncome,
        IReadOnlyCollection<FinancialFact> netInterestIncomeVersions = null,
        IReadOnlyCollection<FinancialFact> noninterestIncomeVersions = null
    )
    {
        if (NormalizedNetInterestIncome.UsesCalculation(netInterestIncome))
            return null;
        var value = netInterestIncome.Value + noninterestIncome.Value;
        if (value <= 0m)
            return null;

        var stating =
            netInterestIncome.FiledDate >= noninterestIncome.FiledDate
                ? netInterestIncome
                : noninterestIncome;
        var sum = stating.RestampedAsComputed(
            netInterestIncome.FiscalYear,
            netInterestIncome.FiscalPeriod
        );
        sum.FinancialConceptId = ConceptId;
        sum.Value = value;
        SetParts(
            sum,
            netInterestIncome,
            noninterestIncome,
            netInterestIncomeVersions,
            noninterestIncomeVersions
        );
        // A copy inherits just one component's document. Cite it only when both rows
        // identify that same report, even outside a reader that confirms the sum.
        if (
            netInterestIncome.DocumentId != noninterestIncome.DocumentId
            || netInterestIncome.EquityIssuerId != noninterestIncome.EquityIssuerId
            || netInterestIncome.AccessionNumber != noninterestIncome.AccessionNumber
            || netInterestIncome.Form != noninterestIncome.Form
            || netInterestIncome.FiledDate != noninterestIncome.FiledDate
        )
            sum.DocumentId = null;
        if (
            StatementQuarterDerivation.IsDerived(netInterestIncome)
            || StatementQuarterDerivation.IsDerived(noninterestIncome)
        )
        {
            sum.Form = null;
            sum.AccessionNumber = null;
            sum.DocumentId = null;
        }
        return sum;
    }

    // A copy of one component cannot tell what the other is, nor how finely it was reported. Without every filed
    // version of both lines, the sum confirms nothing (BankSumParts.Confirm).
    internal static void SetParts(
        FinancialFact sum,
        FinancialFact netInterestIncome,
        FinancialFact noninterestIncome,
        IReadOnlyCollection<FinancialFact> netInterestIncomeVersions = null,
        IReadOnlyCollection<FinancialFact> noninterestIncomeVersions = null
    )
    {
        sum.BankParts = new BankSumParts(
            netInterestIncome,
            noninterestIncome,
            netInterestIncomeVersions ?? [],
            noninterestIncomeVersions ?? []
        );
        sum.Decimals =
            netInterestIncome.Decimals is { } interest && noninterestIncome.Decimals is { } other
                ? Math.Min(interest, other)
                : null;
    }

    // An equal line is the sum itself and keeps its own tag and filing; a line above the sum by
    // the period's interest expense is revenue before interest expense, however small that is.
    private static bool SumIsTopLine(
        FinancialFact direct,
        FinancialFact topLine,
        FinancialFact interestExpense = null
    )
    {
        if (direct.Value == topLine.Value)
            return false;
        var above = direct.Value - topLine.Value;
        if (above < 0m)
            return true;
        if (
            interestExpense != null
            && Math.Abs(above - interestExpense.Value)
                <= Math.Abs(topLine.Value) * InterestExpenseTolerance
        )
            return false;
        return !IsBroaderLine(direct, topLine);
    }

    private static bool IsBroaderLine(FinancialFact direct, FinancialFact topLine) =>
        direct.Value - topLine.Value > Math.Abs(topLine.Value) * OtherBasisMargin;

    private static bool SamePeriod(FinancialFact left, FinancialFact right) =>
        left.PeriodStart == right.PeriodStart
        && left.PeriodEnd == right.PeriodEnd
        && string.Equals(left.Unit, right.Unit, StringComparison.Ordinal);

    private static bool IsConsolidatedDuration(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && Span(fact) is > 0 and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
