using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Which of a bank's tagged revenue figures cannot be its revenue, each judged by the lines its own filing states for the
/// same dates. First Savings tags 568 thousand of real estate income in 2014, inside 5.046 million of noninterest income
/// beside 23.939 million of net interest income. A tag can also hold the line after the loan loss provision
/// (<see cref="BankRevenueAfterProvision"/>). A filed zero is <see cref="BankSumProof.WithholdsFiledZero"/>'s to judge.
/// <para>
/// Everything it reads is on record the day the figure is, so it holds in every reading. Leaving a figure out says
/// nothing of what may take its place.
/// </para>
/// </summary>
/// <param name="proof">What the filings prove of the bank's sums.</param>
/// <param name="interest">The bank's net interest income without the figures <paramref name="proof"/> rules out.</param>
/// <param name="other">Its noninterest income, likewise.</param>
/// <param name="concepts">The tag of each revenue concept.</param>
/// <param name="asOriginallyReported">As <see cref="BankSumProof.WithholdsRevenue"/> takes it.</param>
public sealed class BankRevenueCandidates(
    BankSumProof proof,
    IReadOnlyCollection<FinancialFact> interest,
    IReadOnlyCollection<FinancialFact> other,
    IReadOnlyDictionary<Guid, ConceptRef> concepts,
    bool asOriginallyReported = false
)
{
    internal BankSumProof Proof => proof;

    private readonly ILookup<Column, FinancialFact> _interest = ByColumn(interest);
    private readonly ILookup<Column, FinancialFact> _other = ByColumn(other);
    private ILookup<(RevenuePeriod, Guid, decimal), FinancialFact> _provenLines;

    /// <summary>Which figures the filings prove to be a line after the loan loss provision.</summary>
    public BankRevenueAfterProvision AfterProvisionRevenue { get; init; } =
        BankRevenueAfterProvision.None;

    /// <summary>
    /// The bank's revenue figures as filed. With them a filing that repeats another's line after the provision is known
    /// too; without them only each figure's own filing is.
    /// </summary>
    public IReadOnlyCollection<FinancialFact> Revenue { get; init; } = [];

    /// <summary>
    /// Whether a filed figure cannot stand as the bank's revenue, or one worked out from others comes from a figure that
    /// cannot, however far back.
    /// </summary>
    public bool Withholds(FinancialFact fact) =>
        fact.FinancialConceptId != BankTopLine.ConceptId
        && (
            fact.WorkedOutFrom?.Any(Withholds) == true
            || proof.WithholdsReportedComponent(fact)
            || proof.WithholdsRevenue(fact, concepts, asOriginallyReported)
            || IsFeeInside(fact)
            || IsAfterProvision(fact)
        );

    /// <summary>
    /// Whether the figure is a line after the loan loss provision: by its own filing, or as the repetition of one an
    /// earlier filing proves.
    /// </summary>
    public bool IsAfterProvision(FinancialFact fact) =>
        !AfterProvisionRevenue.IsEmpty
        && (
            ReadLines(fact) == BankRevenueReading.AfterProvision
            || AfterProvisionRevenue.Repeats(fact, ProvenLines[KeyOf(fact)])
        );

    /// <summary>
    /// Whether a comparison must withhold an unresolved repeat of a proven after-provision tag. The original amount is
    /// evidence against the same tag and span only. Two documents from one accession cannot vouch for each other.
    /// </summary>
    public bool IsDisputedAfterProvisionRepeat(FinancialFact fact)
    {
        if (
            AfterProvisionRevenue.IsEmpty
            || fact.WorkedOutFrom != null
            || !FiledBankRevenue.IsFiled(fact)
            || ReadLines(fact) != BankRevenueReading.Unresolved
        )
            return false;
        return ProvenLines[KeyOf(fact)]
            .Any(line =>
                FiledBankRevenue.IsFiledBy(line, fact)
                && line.Source == fact.Source
                && CompatibleDocument(line)
            );

        bool CompatibleDocument(FinancialFact line)
        {
            if (line.AccessionNumber != fact.AccessionNumber)
                return true;
            if (line.Form != fact.Form || line.FiledDate != fact.FiledDate)
                return false;
            return line.DocumentId == null
                || fact.DocumentId == null
                || line.DocumentId == fact.DocumentId;
        }
    }

    /// <summary>Whether a positive sum has one filed amount for each of its components in a single document column.</summary>
    public bool IsWholeSum(FinancialFact sum)
    {
        if (
            sum.BankParts is not { IsStated: false, IsVerifiedNegative: false } parts
            || sum.Value <= 0m
            || !CurrencyUnits.IsCurrency(sum.Unit)
        )
            return false;
        if (!FiledBankRevenue.IsFiled(sum) || sum.FiledDate < sum.PeriodEnd)
            return false;
        var column = new Column(sum);
        var (interestLine, noninterestLine) = (parts.NetInterestIncome, parts.NoninterestIncome);
        if (new Column(interestLine) != column || new Column(noninterestLine) != column)
            return false;
        if (
            interestLine.DocumentId != noninterestLine.DocumentId
            || !StatementQuarterDerivation.OneBasis(interestLine, noninterestLine)
        )
            return false;
        return _interest[column].Select(f => f.Value).Distinct().Count() == 1
            && _other[column].Select(f => f.Value).Distinct().Count() == 1;
    }

    /// <summary>What the figure's own lines prove it to be, as <see cref="BankRevenueAfterProvision.Read"/> takes it.</summary>
    internal BankRevenueReading ReadLines(FinancialFact fact) => AfterProvisionRevenue.Read(fact);

    /// <summary>The net total of the column that states the figure, as <see cref="BankRevenueAfterProvision"/> reads it.</summary>
    internal decimal? NetTotalBeside(FinancialFact fact) =>
        AfterProvisionRevenue.NetTotalBeside(fact);

    /// <summary>
    /// Whether a figure is, or is worked out only from, standard totals: the bank's sum, or a tag its own lines add up to.
    /// </summary>
    internal bool IsStandard(FinancialFact fact) =>
        fact.WorkedOutFrom is { Count: > 0 } sources
            ? sources.All(IsStandard)
            : fact.FinancialConceptId == BankTopLine.ConceptId
                || ReadLines(fact) is BankRevenueReading.Net or BankRevenueReading.BeforeInterest;

    /// <summary>
    /// Whether a contract or real estate revenue tag (<see cref="BankTopLine.IsFee"/>) is a line of its own filing's
    /// noninterest income. Any other revenue tag can name a total on another basis.
    /// </summary>
    public bool IsFeeInside(FinancialFact fact) =>
        fact.Value > 0m
        && BankTopLine.IsFee(concepts?.GetValueOrDefault(fact.FinancialConceptId))
        && LinesOf(fact) is { Interest: > 0m } lines
        && lines.Other >= fact.Value;

    /// <summary>As <see cref="BankSumProof.ProvesRemainder"/>.</summary>
    public bool ProvesRemainder(FinancialFact fact) => proof.ProvesRemainder(fact, concepts);

    private ILookup<(RevenuePeriod, Guid, decimal), FinancialFact> ProvenLines =>
        _provenLines ??= Revenue
            .Where(f => ReadLines(f) == BankRevenueReading.AfterProvision)
            .ToLookup(KeyOf);

    private static (RevenuePeriod, Guid, decimal) KeyOf(FinancialFact fact) =>
        (RevenuePeriod.Of(fact), fact.FinancialConceptId, fact.Value);

    // One amount a line, in one document and on one accounting basis. A figure that already stands in another's place was
    // proven a total.
    private (decimal Interest, decimal Other)? LinesOf(FinancialFact fact)
    {
        if (
            fact.WorkedOutFrom != null
            || fact.AliasPlaceConceptId != null
            || !FiledBankRevenue.IsFiled(fact)
            || !CurrencyUnits.IsCurrency(fact.Unit)
        )
            return null;
        var column = new Column(fact);
        var net = _interest[column].Where(f => !NormalizedNetInterestIncome.IsDerived(f)).ToList();
        var fees = _other[column].Where(f => !NormalizedNetInterestIncome.IsDerived(f)).ToList();
        List<FinancialFact> facts = [fact, .. net, .. fees];
        return
            net.Select(f => f.Value).Distinct().ToList() is [var interestAmount]
            && fees.Select(f => f.Value).Distinct().ToList() is [var otherAmount]
            && facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().Count() <= 1
            && facts.TrueForAll(f => StatementQuarterDerivation.OneBasis(f, fact))
            ? (interestAmount, otherAmount)
            : null;
    }

    private static ILookup<Column, FinancialFact> ByColumn(IEnumerable<FinancialFact> facts) =>
        facts.Where(FiledBankRevenue.IsFiled).ToLookup(f => new Column(f));
}
