using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The revenue tags a bank files at zero although the same filing states what it earned: Univest's 10-K for 2021 tags
/// Revenues 0 beside 188.383 million of net interest income and 83.224 million of noninterest income. The zero states no
/// revenue there. That says nothing of the figure that may take its place.
/// </summary>
internal sealed class BankFiledZeros
{
    private readonly Dictionary<Column, List<FinancialFact>> _earning;

    private BankFiledZeros(Dictionary<Column, List<FinancialFact>> earning) => _earning = earning;

    public bool IsEmpty => _earning.Count == 0;

    /// <summary>
    /// Reads the columns whose two lines, one amount each and signed as filed, add up to more than nothing. A net
    /// interest tag that holds gross interest is no line of <paramref name="evidence"/> any more, and one that the
    /// filing's statement corrects or refuses proves nothing here.
    /// </summary>
    public static BankFiledZeros Read(BankSumEvidence evidence, BankNoninterestEvidence components)
    {
        var earning = new Dictionary<Column, List<FinancialFact>>();
        var positive = evidence.Columns.Where(column =>
            CurrencyUnits.IsCurrency(column.Period.Unit)
            && !(column.Period.End > column.Filed)
            && evidence.Amount(column, NetInterest) + evidence.Amount(column, Noninterest) is > 0m
        );
        foreach (var column in positive)
        {
            var interest = evidence.Facts(column, NetInterest);
            var other = evidence.Facts(column, Noninterest);
            if (
                interest.TrueForAll(f => ReferenceEquals(components.ReadInterest(f), f))
                && other.TrueForAll(f => ReferenceEquals(components.ReadNoninterest(f), f))
            )
                earning.Add(column, [.. interest, .. other]);
        }
        return new(earning);
    }

    /// <summary>
    /// Whether the figure is such a zero. Its size alone never tells, nor its tag: without both lines in its own filing,
    /// for its exact dates and from one source and document, a zero stands.
    /// </summary>
    public bool Contains(FinancialFact fact) =>
        fact is { Value: 0m, WorkedOutFrom: null, BankParts: null }
        && fact.FinancialConceptId != BankTopLine.ConceptId
        && FiledBankRevenue.IsFiled(fact)
        && _earning.TryGetValue(new(fact), out var lines)
        && lines.TrueForAll(line => line.Source == fact.Source)
        && lines.Append(fact).Select(f => f.DocumentId).OfType<Guid>().Distinct().Count() <= 1;

    /// <summary>
    /// Whether the figure is an older comparative under the label of a zero, or any other figure, that was left out: an
    /// annual report can stamp the year before into its own. The figure left out kept it from being shown as the later
    /// period, and it must not take that place now. It stays evidence of its own period.
    /// </summary>
    public static bool IsBehind(FinancialFact fact, IEnumerable<FinancialFact> leftOut) =>
        leftOut.Any(held => held.PeriodStart > fact.PeriodEnd && HasLabelOf(held, fact));

    /// <summary>Whether the figure is of the fiscal period, length and currency the one left out was filed for.</summary>
    public static bool HasLabelOf(FinancialFact leftOut, FinancialFact fact)
    {
        var (held, own) = (new Column(leftOut), new Column(fact));
        return (leftOut.EquityIssuerId, leftOut.Unit, leftOut.FiscalYear, leftOut.FiscalPeriod)
                == (fact.EquityIssuerId, fact.Unit, fact.FiscalYear, fact.FiscalPeriod)
            && (held.IsYear, held.IsQuarter) == (own.IsYear, own.IsQuarter);
    }
}
