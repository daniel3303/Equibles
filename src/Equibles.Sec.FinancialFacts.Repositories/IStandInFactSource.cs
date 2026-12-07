using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// A host's own figures for an <see cref="AnchoredStandIn"/>, such as share counts a company states in a regulatory
/// notice. A host registers none by default, and a definition that reads no anchors then gives no stand-ins.
/// </summary>
public interface IStandInFactSource
{
    /// <summary>
    /// The figures the source states for <paramref name="standIn"/> about the issuers asked for: consolidated facts of
    /// the definition's period type, each with its fiscal year and period set. <see cref="AnchoredStandIn.FromStated"/>
    /// stamps and dedupes them.
    /// </summary>
    Task<List<FinancialFact>> Read(
        AnchoredStandIn standIn,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    );
}
