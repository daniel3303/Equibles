using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

// Each issuer's compared fact, keyed by issuer id; the issuers whose gross profit pick equals their operating income
// while revenue less cost of revenue states another; and the concept each fact was reported under, which decides how a
// split restates it.
public sealed record FinancialFactComparison(
    IReadOnlyDictionary<Guid, FinancialFact> BestByIssuer,
    IReadOnlySet<Guid> MistaggedIssuerIds,
    IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> ConceptsById
)
{
    /// <summary>The annual figures a host stated for the compared issuers (IAnnualFinancialFactsReader).</summary>
    internal AnnualFactRows Annual { get; init; } = AnnualFactRows.Empty;

    /// <summary>
    /// The figure a host stated that a compared fact was made from, which carries its filed date (null where no one
    /// filing states it) and share basis; null for a stored fact. A reader of the comparison other than the tools
    /// takes provenance from it, never from the fact's own placeholder date.
    /// </summary>
    public AnnualFact StatedFigureOf(FinancialFact fact) => Annual.FigureOf(fact);

    /// <summary>
    /// How a split moves a compared fact: the host's classification for a figure it stated, else the concept's.
    /// </summary>
    public FactSplitKind SplitKindOf(FinancialFact fact) =>
        Annual.SplitKind(fact, ConceptsById.GetValueOrDefault(fact.FinancialConceptId));
}
