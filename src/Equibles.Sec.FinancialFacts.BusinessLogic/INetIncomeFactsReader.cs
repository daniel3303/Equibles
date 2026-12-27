using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// A host that proves an issuer's net income from evidence this module does not hold (a foreign
/// filer's owners' profit, proven from its annual reports) states the figures the net income alias
/// reads for that issuer, so the fact tools show the line the host's other surfaces show.
/// </summary>
public interface INetIncomeFactsReader
{
    /// <summary>
    /// The issuer's net income figures, consolidated and one per period, each with the concept it
    /// is read as; null where the host has no reading of its own and the alias reads its tags. An
    /// empty reading means the host shows no net income for the issuer.
    /// </summary>
    Task<NetIncomeReading> Read(EquityIssuer issuer, CancellationToken cancellationToken = default);
}

/// <summary>
/// The figures an <see cref="INetIncomeFactsReader"/> states, with the concept each carries.
/// <paramref name="Derived"/> holds the quarters of <paramref name="Facts"/> the host worked out
/// itself from longer periods, and nothing else: the tools mark them and work out none of their own,
/// so they show the host's quarters. A figure the host calculated for a filing's own period belongs in
/// <see cref="Calculations"/> alone, since the tools say of a derived quarter that it was subtracted
/// and names no filing.
/// </summary>
public sealed record NetIncomeReading(
    IReadOnlyList<FinancialFact> Facts,
    IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> Concepts,
    IReadOnlySet<FinancialFact> Derived
)
{
    /// <summary>
    /// How the host calculated a figure of <see cref="Facts"/>, keyed by reference; for one of
    /// <see cref="Derived"/>, how the figures it was worked out from were. Null or empty where none was
    /// calculated. It explains a figure and never decides whether it is shown or compared.
    /// </summary>
    public IReadOnlyDictionary<FinancialFact, FactCalculation> Calculations { get; init; }

    /// <summary>
    /// Figures of <see cref="Facts"/> a peer comparison leaves out beside the <see cref="Derived"/>
    /// ones, keyed by reference. Null or empty where every other figure compares.
    /// </summary>
    public IReadOnlySet<FinancialFact> WithheldFromComparison { get; init; }

    /// <summary>Whether a peer comparison reads the figure.</summary>
    internal bool Compares(FinancialFact fact) =>
        !Derived.Contains(fact) && WithheldFromComparison?.Contains(fact) != true;
}
