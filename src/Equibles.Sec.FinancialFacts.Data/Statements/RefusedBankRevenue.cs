using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The revenue tags beside a bank sum its filings refuse: for the exact dates no sum stands, or the tag's own filing
/// tags interest income as net. No other rule compares such a tag with the bank's lines, and it can hold a part of the
/// top line as easily as the whole.
/// <para>
/// Each figure is judged by the column that states it: the same filing, document, dates and currency. Washington
/// Federal's 10-K for 2011 states, for 2010, 663.560 million of interest income, 269.101 million of interest expense,
/// 214.550 million after its provision and 120.430 million of noninterest income. Beside them 514.889 million is the net
/// total, 783.990 million the total before interest expense, 334.980 million the total after the provision, and 394.459
/// million a part. The size of a figure alone says nothing.
/// </para>
/// </summary>
internal sealed class RefusedBankRevenue(
    BankSumEvidence evidence,
    IReadOnlySet<RevenuePeriod> refused
)
{
    /// <summary>Whether no bank sum stands for these exact dates, or the figure's own column has no usable one.</summary>
    public bool IsJudged(FinancialFact fact) =>
        IsRefusedSpan(fact) || evidence.GrossColumns.Contains(new(fact));

    private bool IsRefusedSpan(FinancialFact fact) => refused.Contains(RevenuePeriod.Of(fact));

    /// <summary>What the figure's own filing proves it to be, where that filing also proves its net tag to be gross.</summary>
    public BankRevenueReading ReadOwn(FinancialFact fact) =>
        FiledBankRevenue.IsFiled(fact) && evidence.ProvenGross.ContainsKey(new(fact))
            ? Read(fact, null)
            : BankRevenueReading.Unresolved;

    /// <summary>Whether the filing that states the figure proves it, to the unit, a total after its provision.</summary>
    public bool IsOwnAfterProvision(FinancialFact fact)
    {
        var column = new Column(fact);
        return ReadOwn(fact) == BankRevenueReading.AfterProvision
            && evidence.Amount(column, AfterProvision) + evidence.Amount(column, Noninterest)
                == fact.Value;
    }

    /// <summary>
    /// Whether a filed or worked-out figure cannot stand as currently reported. A worked-out one falls with any figure
    /// it comes from, however far back, and for a refused span it needs a proof of its own (<see cref="Closes"/>).
    /// </summary>
    public bool Withholds(FinancialFact fact, IReadOnlyDictionary<Guid, ConceptRef> concepts)
    {
        // The bank's own sums have their own proofs.
        if (fact.FinancialConceptId == BankTopLine.ConceptId)
            return false;
        if (fact.WorkedOutFrom is { } sources)
            return sources.Any(source => Withholds(source, concepts))
                || IsRefusedSpan(fact) && !Closes(fact, concepts);
        if (StatementQuarterDerivation.IsDerived(fact))
            return IsRefusedSpan(fact);
        return FiledBankRevenue.IsFiled(fact)
            && IsJudged(fact)
            && StandingWhole(fact, concepts) == null;
    }

    /// <summary>
    /// Whether a figure worked out for a refused span rests on proven totals of one measure alone, each of whose two
    /// lines leaves what the span's own filings state of it. That is a route of its own to the figure, not a rebuilt tag.
    /// </summary>
    public bool Closes(FinancialFact fact, IReadOnlyDictionary<Guid, ConceptRef> concepts)
    {
        if (
            fact.FinancialConceptId == BankTopLine.ConceptId
            || fact.WorkedOutFrom == null
            || Remainder(fact, concepts) is not { } rest
            || rest.Interest.Value + rest.Other.Value != fact.Value
        )
            return false;
        return evidence
            .Columns.Where(c => c.Period == RevenuePeriod.Of(fact) && c.IsPeriodic)
            .All(c =>
                !Differs(BankLineReading.Of(evidence, c, Noninterest), rest.Other)
                && !Differs(InterestOf(c, rest.Basis), rest.Interest)
            );
    }

    private Whole Remainder(FinancialFact fact, IReadOnlyDictionary<Guid, ConceptRef> concepts)
    {
        if (fact.WorkedOutFrom is not { } sources)
            return FiledBankRevenue.IsFiled(fact) ? StandingWhole(fact, concepts) : null;
        var parts = sources.Select(source => Remainder(source, concepts)).ToList();
        return parts.TrueForAll(part => part != null && part.Basis == parts[0].Basis)
            ? parts.Aggregate((whole, part) => whole.Less(part))
            : null;
    }

    /// <summary>The measure of a whole its own column proves; null for any other figure.</summary>
    public BankRevenueBasis? Basis(
        FinancialFact fact,
        IReadOnlyDictionary<Guid, ConceptRef> concepts
    ) => WholeOf(fact, concepts)?.Basis;

    // A later filing has to say something of the same measure to take a proven total away. Another tag nothing
    // supports says nothing, whatever its amount or its date.
    private Whole StandingWhole(FinancialFact fact, IReadOnlyDictionary<Guid, ConceptRef> concepts)
    {
        var column = new Column(fact);
        return
            WholeOf(fact, concepts) is { } whole
            && !evidence.Columns.Any(later =>
                later != column
                && later.Period == column.Period
                && later.IsPeriodic
                && later.Rank <= column.Rank
                && later.Filed >= column.Filed
                && Contradicts(later, whole)
            )
            ? whole
            : null;
    }

    private Whole WholeOf(FinancialFact fact, IReadOnlyDictionary<Guid, ConceptRef> concepts)
    {
        var column = new Column(fact);
        BankRevenueBasis? basis = Read(
            fact,
            concepts?.GetValueOrDefault(fact.FinancialConceptId)
        ) switch
        {
            BankRevenueReading.Net => BankRevenueBasis.Net,
            BankRevenueReading.BeforeInterest => BankRevenueBasis.BeforeInterest,
            _ => null,
        };
        return basis is { } measure
            ? new(
                measure,
                InterestOf(column, measure),
                BankLineReading.Of(evidence, column, Noninterest)
            )
            : null;
    }

    // Two lines at another total contradict, and so does one line at another amount beside no second. An amount moved
    // between them leaves the total as it was.
    private bool Contradicts(Column later, Whole whole)
    {
        if (!IsOneStatement(later))
            return false;
        var interest = InterestOf(later, whole.Basis);
        var other = BankLineReading.Of(evidence, later, Noninterest);
        return interest != null && other != null
            ? Differs(interest.Plus(other), whole.Interest.Plus(whole.Other))
            : Differs(interest, whole.Interest) || Differs(other, whole.Other);
    }

    // One filing can repeat another's figure in coarser units, which changes nothing. Only a precision that every amount
    // behind both figures states can say so: 25 thousand is not 26 thousand rounded to the last ten.
    private static bool Differs(BankLineReading stated, BankLineReading own) =>
        stated != null
        && Math.Abs(stated.Value - own.Value) > (stated.HalfUnit + own.HalfUnit ?? 0m);

    private BankRevenueReading Read(FinancialFact fact, ConceptRef concept)
    {
        var column = new Column(fact);
        if (
            !CurrencyUnits.IsCurrency(column.Period.Unit)
            || !IsOneStatement(column, fact)
            || BankLineReading.Of(evidence, column, Noninterest) is not { } other
            || InterestOf(column, BankRevenueBasis.Net) is not { } net
        )
            return BankRevenueReading.Unresolved;

        var gross = InterestOf(column, BankRevenueBasis.BeforeInterest);
        var after = BankLineReading.Of(evidence, column, AfterProvision);
        // Without expense or provision, two measures are one amount and the narrower name holds.
        if (gross?.Value == net.Value)
            gross = null;
        if (after?.Value == net.Value)
            after = null;
        List<(BankRevenueReading Reading, BankLineReading Line)> fits =
        [
            (BankRevenueReading.Net, net.Plus(other)),
            (BankRevenueReading.BeforeInterest, gross?.Plus(other)),
            (BankRevenueReading.AfterProvision, after?.Plus(other)),
            // A line is a part only where it leaves something out.
            (BankRevenueReading.Part, other.Value == 0m ? null : net),
            (BankRevenueReading.Part, other.Value == 0m ? null : gross),
            (BankRevenueReading.Part, net.Value == 0m || other.Value == 0m ? null : other),
        ];
        fits.RemoveAll(fit => fit.Line == null);
        var own = BankLineReading.Of(fact);
        var matching = fits.FindAll(fit => fit.Line.Value == own.Value);
        // An amount near one of them is that one only where every figure involved states its precision.
        if (
            matching.Count == 0
            && fits.TrueForAll(fit => (fit.Line.HalfUnit + own.HalfUnit) != null)
        )
            matching = fits.FindAll(fit =>
                Math.Abs(fit.Line.Value - own.Value) <= fit.Line.HalfUnit + own.HalfUnit
            );
        // Lines that cancel out give two of them one amount, and the tag does not say which it means.
        if (matching.Count > 0)
            return matching is [var only] && !IsAnotherMeasure(only.Reading, concept)
                ? only.Reading
                : BankRevenueReading.Unresolved;
        return IsBelowEveryTotal() ? BankRevenueReading.Part : BankRevenueReading.Unresolved;

        // Income added to a positive line only raises it. A loss, or a line the filing leaves out, can leave less.
        bool IsBelowEveryTotal() =>
            own.Value > 0m
            && net.Value > 0m
            && other.Value > 0m
            && evidence.Amount(column, AfterProvision) != null
            && fits.FindAll(fit => fit.Reading != BankRevenueReading.Part)
                .ConvertAll(fit => fit.Line)
                .Append(net)
                .All(line => own.Value + (own.HalfUnit ?? 0m) < line.Value - (line.HalfUnit ?? 0m));
    }

    // A tag that names revenue net of interest expense cannot stand for revenue before it. Nor can one whose name the
    // caller does not know.
    private static bool IsAnotherMeasure(BankRevenueReading reading, ConceptRef concept) =>
        reading == BankRevenueReading.BeforeInterest
        && (concept == null || BankTopLine.IsNetOfInterest(concept));

    // Net interest needs a route the column itself states: beside a filing that got the tag wrong, the tag alone does
    // not say that it is net.
    private BankLineReading InterestOf(Column column, BankRevenueBasis basis)
    {
        var gross = BankLineReading.Of(evidence, column, GrossInterest);
        if (basis == BankRevenueBasis.BeforeInterest)
            return gross
                ?? InterestOf(column, BankRevenueBasis.Net)
                    ?.Plus(BankLineReading.Of(evidence, column, InterestExpense));
        if (
            !evidence.ProvenGross.ContainsKey(column)
            && BankSumProof.ReconciledNetOf(evidence, column) == null
        )
            return null;
        return BankLineReading.Of(evidence, column, NetInterest)
            ?? (
                BankLineReading.Of(evidence, column, InterestExpense) is { } expense
                    ? gross?.Less(expense)
                    : null
            );
    }

    private bool IsOneStatement(Column column, params FinancialFact[] beside)
    {
        List<FinancialFact> facts =
        [
            .. beside,
            .. evidence.Facts(
                column,
                [
                    NetInterest,
                    Noninterest,
                    GrossInterest,
                    InterestExpense,
                    AfterProvision,
                    .. Provision,
                ]
            ),
        ];
        return facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().Count() <= 1
            && facts.TrueForAll(f => StatementQuarterDerivation.OneBasis(f, facts[0]));
    }

    /// <summary>A total of one measure with its two lines.</summary>
    private sealed record Whole(
        BankRevenueBasis Basis,
        BankLineReading Interest,
        BankLineReading Other
    )
    {
        public Whole Less(Whole part) =>
            this with
            {
                Interest = Interest.Less(part.Interest),
                Other = Other.Less(part.Other),
            };
    }
}
