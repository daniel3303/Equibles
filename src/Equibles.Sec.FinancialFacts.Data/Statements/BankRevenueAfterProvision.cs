using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The revenue tags a bank's own filing proves to hold net interest income after the loan loss provision plus noninterest
/// income. The provision is a cost, or a benefit when it is released, so such a line is no revenue. United Community Banks
/// tags 744.402 million for 2021 beside 549.034 million of net interest income, 586.584 million after a provision of
/// -37.550 million, and 157.818 million of noninterest income: its revenue is 706.852 million.
/// <para>
/// The proof is one column: the same filing, form, day, dates, currency, source and document as the tag, with one amount a
/// line. It is exact to the unit. A stated provision has to be the difference it makes; a column without one proves the
/// line by its two net interest lines alone. A tag that also fits a standard total is that total. Whatever the column
/// contradicts or leaves open stays unresolved, which is no reason to leave the tag out.
/// </para>
/// </summary>
public sealed class BankRevenueAfterProvision
{
    public static readonly BankRevenueAfterProvision None = new(
        new Dictionary<Column, Lines>(),
        null
    );

    private readonly Dictionary<Column, Lines> _columns;
    private readonly BankSumEvidence _evidence;
    private readonly ILookup<RevenuePeriod, Lines> _byPeriod;

    private sealed record Lines(
        Column Column,
        decimal Net,
        decimal Other,
        decimal? After,
        IReadOnlySet<decimal> BeforeInterest,
        bool IsBeforeInterestSettled,
        IReadOnlyList<FinancialFact> Facts
    )
    {
        public decimal Total => Net + Other;

        /// <summary>The line after the provision with the noninterest income, where it is no standard total.</summary>
        public decimal? AfterProvision =>
            After + Other is { } amount && amount != Total && !BeforeInterest.Contains(amount)
                ? amount
                : null;
    }

    private BankRevenueAfterProvision(Dictionary<Column, Lines> columns, BankSumEvidence evidence)
    {
        _columns = columns;
        _evidence = evidence;
        _byPeriod = columns.Values.ToLookup(lines => lines.Column.Period);
    }

    /// <summary>
    /// Reads the columns that state both lines; <see cref="None"/> where no column states a line after the provision.
    /// </summary>
    /// <param name="facts">The issuer's consolidated flows under <see cref="BankSumProof.EvidenceTags"/>, each with its tag.</param>
    /// <param name="proof">The proof read from the same facts: a line it rules out, or reads as a component, proves nothing.</param>
    public static BankRevenueAfterProvision Of(
        IReadOnlyCollection<(string Tag, FinancialFact Fact)> facts,
        BankSumProof proof
    )
    {
        if (!facts.Any(line => line.Tag == AfterProvision))
            return None;
        var evidence = new BankSumEvidence(facts);
        var columns = evidence
            .Columns.Where(c => evidence.States(c, NetInterest) && evidence.States(c, Noninterest))
            .Select(Read)
            .OfType<Lines>()
            .ToDictionary(lines => lines.Column);
        return columns.Values.Any(lines => lines.AfterProvision != null)
            ? new(columns, evidence)
            : None;

        Lines Read(Column column)
        {
            if (
                !CurrencyUnits.IsCurrency(column.Period.Unit)
                || evidence.GrossColumns.Contains(column)
                || evidence.Amount(column, NetInterest) is not { } net
                || evidence.Amount(column, Noninterest) is not { } other
            )
                return null;
            if (
                !evidence
                    .Facts(column, NetInterest)
                    .TrueForAll(f => ReferenceEquals(proof.RevenueInterest(f), f))
                || !evidence
                    .Facts(column, Noninterest)
                    .TrueForAll(f => ReferenceEquals(proof.RevenueNoninterest(f), f))
            )
                return null;
            var gross = evidence.Facts(column, GrossInterest).ConvertAll(f => f.Value);
            var expenses = evidence
                .Facts(column, InterestExpense, BankNoninterestEvidence.InterestExpenseOperatingTag)
                .ConvertAll(f => f.Value);
            var before = gross.Concat(expenses.Select(e => net + e)).Distinct().ToList();
            var after = evidence.Amount(column, AfterProvision);
            var provisions = evidence.Facts(column, Provision).ConvertAll(f => f.Value);
            // A filing can tag a provision for loans beside one for all credit losses.
            if (after is { } line && provisions.Count > 0 && !provisions.Contains(net - line))
                after = null;
            return new(
                column,
                net,
                other,
                after,
                before.Select(interest => interest + other).ToHashSet(),
                before.Count == 1,
                evidence.Facts(column, [NetInterest, Noninterest, AfterProvision, .. Provision])
            );
        }
    }

    /// <summary>Whether no filing proves such a line.</summary>
    public bool IsEmpty => _columns.Count == 0;

    /// <summary>
    /// What the figure's own column proves it to be, to the unit: the net total, the total before interest expense, or the
    /// line after the provision. Anything else is <see cref="BankRevenueReading.Unresolved"/>.
    /// </summary>
    public BankRevenueReading Read(FinancialFact fact)
    {
        if (OwnLines(fact) is not { } lines)
            return BankRevenueReading.Unresolved;
        if (fact.Value == lines.Total)
            return BankRevenueReading.Net;
        if (lines.BeforeInterest.Contains(fact.Value))
            return lines.IsBeforeInterestSettled
                ? BankRevenueReading.BeforeInterest
                : BankRevenueReading.Unresolved;
        return fact.Value == lines.AfterProvision
            ? BankRevenueReading.AfterProvision
            : BankRevenueReading.Unresolved;
    }

    /// <summary>The net total of the column that states the figure; null where the column does not state both lines once.</summary>
    public decimal? NetTotalBeside(FinancialFact fact) => OwnLines(fact)?.Total;

    /// <summary>
    /// Whether some column proves this very amount for the exact dates by the figure's day. It is only a reason to read the
    /// bank's history, since another tag can hold the amount (<see cref="Repeats"/>).
    /// </summary>
    public bool ProvesAmountOf(FinancialFact fact) =>
        !IsEmpty
        && fact.WorkedOutFrom == null
        && FiledBankRevenue.IsFiled(fact)
        && _byPeriod[RevenuePeriod.Of(fact)]
            .Any(lines =>
                lines.Column.Filed <= fact.FiledDate && lines.AfterProvision == fact.Value
            );

    /// <summary>
    /// Whether the figure repeats, under the same tag and for the same dates, a line an earlier filing proves, in a filing
    /// that leaves out some of the lines around it and states none of the others at another amount. A filing by then that
    /// explains the amount as a standard total takes the repetition back.
    /// </summary>
    /// <param name="proven">The figures of the same tag, dates and amount that <see cref="Read"/> reads as the line.</param>
    internal bool Repeats(FinancialFact fact, IEnumerable<FinancialFact> proven)
    {
        if (IsEmpty || fact.WorkedOutFrom != null || !FiledBankRevenue.IsFiled(fact))
            return false;
        var column = new Column(fact);
        if (
            _evidence.GrossColumns.Contains(column)
            || _evidence.States(column, NetInterest)
                && _evidence.States(column, Noninterest)
                && _evidence.States(column, AfterProvision)
            || _byPeriod[column.Period]
                .Any(lines =>
                    lines.Column.Filed <= column.Filed
                    && (lines.Total == fact.Value || lines.BeforeInterest.Contains(fact.Value))
                )
        )
            return false;
        return proven.Any(line =>
            line.FiledDate <= fact.FiledDate
            && StatementQuarterDerivation.OneBasis(line, fact)
            && OwnLines(line) is { } lines
            && Agrees(NetInterest, lines.Net)
            && Agrees(Noninterest, lines.Other)
            && Agrees(AfterProvision, lines.After.Value)
            && (
                !_evidence.States(column, Provision)
                || _evidence
                    .Facts(column, Provision)
                    .Exists(f => f.Value == lines.Net - lines.After.Value)
            )
        );

        bool Agrees(string tag, decimal amount) =>
            !_evidence.States(column, tag) || _evidence.Amount(column, tag) == amount;
    }

    private Lines OwnLines(FinancialFact fact)
    {
        if (
            IsEmpty
            || fact == null
            || fact.FinancialConceptId == BankTopLine.ConceptId
            || fact.WorkedOutFrom != null
            || !FiledBankRevenue.IsFiled(fact)
            || !_columns.TryGetValue(new(fact), out var lines)
        )
            return null;
        // The lines of another source or document are another statement.
        return
            lines.Facts.All(f => f.Source == fact.Source)
            && lines
                .Facts.Append(fact)
                .Select(f => f.DocumentId)
                .OfType<Guid>()
                .Distinct()
                .Take(2)
                .Count() <= 1
            ? lines
            : null;
    }
}
