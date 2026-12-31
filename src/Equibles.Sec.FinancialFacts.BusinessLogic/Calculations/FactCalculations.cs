using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;

/// <summary>
/// The calculation behind each figure a tool selected. A figure a host states is final: without a calculation of its
/// own it has none, and the stored fact it replaced is never asked about. Any other figure asks the host's reader
/// about the stored fact itself.
/// </summary>
internal sealed class FactCalculations
{
    // A subtraction has a figure and at least one taken from it.
    private const int MinInputs = 2;

    private static readonly FactCalculation NormalizedNetInterest = new()
    {
        Basis = NormalizedNetInterestIncome.DerivedBasis,
        Marker = NormalizedNetInterestIncome.DerivedMarker,
        Note = NormalizedNetInterestIncome.DerivedNote,
        CardNote = NormalizedNetInterestIncome.DerivedCardNote,
    };

    private static readonly FactCalculation AnnualPartitionNetInterest = new()
    {
        Basis = NormalizedNetInterestIncome.DerivedBasis,
        Marker = NormalizedNetInterestIncome.DerivedMarker,
        Note = NormalizedNetInterestIncome.AnnualPartitionNote,
        CardNote = NormalizedNetInterestIncome.AnnualPartitionCardNote,
    };

    private readonly IFactCalculationReader _reader;
    private readonly AnnualFactRows _annual;
    private readonly Dictionary<FinancialFact, FactCalculation> _netIncome = new(
        ReferenceEqualityComparer.Instance
    );

    public FactCalculations(
        IFactCalculationReader reader,
        AnnualFactRows annual,
        IEnumerable<NetIncomeReading> netIncome
    )
    {
        _reader = reader;
        _annual = annual;
        foreach (var reading in netIncome.Where(reading => reading != null))
        foreach (var fact in reading.Facts)
            _netIncome[fact] = reading.Calculations?.GetValueOrDefault(fact);
    }

    public static FactCalculations None { get; } = new(null, AnnualFactRows.Empty, []);

    /// <summary>
    /// How the figure itself was calculated; null for a reported one and for a period worked out from others.
    /// </summary>
    public FactCalculation Of(FinancialFact fact)
    {
        if (NormalizedNetInterestIncome.IsAnnualPartitionCalculation(fact))
            return AnnualPartitionNetInterest;
        if (NormalizedNetInterestIncome.IsDerived(fact))
            return NormalizedNetInterest;
        // A copy holding another amount (a sum, a replaced line) is no one stored figure.
        if (Figure(fact) is not { } figure)
            return null;
        if (IsStated(figure))
            return _annual.FigureOf(figure) is { } annual ? annual.Calculation : _netIncome[figure];
        return figure.WorkedOutFrom != null || StatementQuarterDerivation.IsDerived(figure)
            ? null
            : _reader?.Of(figure);
    }

    /// <summary>
    /// The calculations behind the figure, each note once: its own, or for a period worked out from others those of
    /// the figures it comes from. One input that cannot be traced to a filing leaves the period with none, since the
    /// notes would then describe only part of it.
    /// </summary>
    public IReadOnlyList<FactCalculation> Behind(FinancialFact fact)
    {
        if (NormalizedNetInterestIncome.IsDerived(fact))
            return [Of(fact)];
        if (Figure(fact) is not { } figure)
            return [];
        if (IsStated(figure) || figure.WorkedOutFrom is not { } inputs)
            return Of(figure) is { } own ? [own] : [];
        var filed = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        return TryTrace(inputs, filed) && filed.Count >= MinInputs
            ? [.. filed.Select(Of).Where(c => c != null).DistinctBy(c => c.Note)]
            : [];
    }

    private bool TryTrace(IReadOnlyList<FinancialFact> inputs, HashSet<FinancialFact> filed)
    {
        if (inputs.Count < MinInputs)
            return false;
        foreach (var input in inputs)
        {
            if (input == null)
                return false;
            var figure = Figure(input);
            var isStated = figure != null && IsStated(figure);
            if (!isStated && figure?.WorkedOutFrom is { } nested)
            {
                if (!TryTrace(nested, filed))
                    return false;
                continue;
            }
            // A host can state a year no one filing states; its calculation then says where it comes from.
            if (input.Form == null && (!isStated || Of(figure) == null))
                return false;
            filed.Add(input);
        }
        return true;
    }

    // Looked for at every copy on the way: a host can state a copy of the very fact it replaces, and the fact's own
    // calculation must not come back through it.
    private FinancialFact Figure(FinancialFact fact) => fact?.Unmodified(IsStated);

    private bool IsStated(FinancialFact figure) =>
        _annual.FigureOf(figure) != null || _netIncome.ContainsKey(figure);
}
