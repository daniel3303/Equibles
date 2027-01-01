using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;

/// <summary>
/// A host's figures that a filing states and its facts do not hold (<see cref="NotedFigure"/>). Optional: without a
/// source, a period no fact fills stays empty. <c>GetFinancialStatement</c> and <c>GetFinancialFact</c> ask it; peer
/// comparisons never do.
/// </summary>
public interface INotedFigureSource
{
    /// <summary>
    /// The issuer's consolidated figures under these concepts, every period and every filing the host holds one from.
    /// The tools choose among them by form, concept and filing date, and leave out each one for whose period a fact is
    /// stored or another figure is shown, so the host need not know which facts are stored. A per-share figure or a
    /// share count is restated for splits only from the <see cref="NotedFigure.ShareBasisDate"/> the host states.
    /// </summary>
    Task<IReadOnlyCollection<NotedFigure>> Read(
        EquityIssuer issuer,
        IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// The same for one reading, which is what the tools call. A host whose choice of figures depends on later
    /// filings must implement it for a statement read as of a past day: the tools leave out what was filed after
    /// <see cref="NotedFigureReadContext.KnownOn"/>, but cannot bring back a figure the host already left out. The
    /// default ignores the context.
    /// </summary>
    Task<IReadOnlyCollection<NotedFigure>> Read(
        EquityIssuer issuer,
        IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
        NotedFigureReadContext context,
        CancellationToken cancellationToken
    ) => Read(issuer, concepts, cancellationToken);
}
