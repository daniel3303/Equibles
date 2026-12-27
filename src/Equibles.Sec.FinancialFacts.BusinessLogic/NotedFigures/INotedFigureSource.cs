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
    /// The tools choose among them and leave out each one whose period another figure fills, so the host need not
    /// know which facts are stored.
    /// </summary>
    Task<IReadOnlyCollection<NotedFigure>> Read(
        EquityIssuer issuer,
        IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
        CancellationToken cancellationToken
    );
}
