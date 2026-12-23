using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>
/// A host that selects an issuer's annual revenue, net income and diluted EPS its own way states them, so the fact,
/// comparison, statement and revenue breakdown tools answer with the annual figures the host's other surfaces show.
/// Optional: without one, every tool reads the issuer's facts as it always has.
/// </summary>
public interface IAnnualFinancialFactsReader
{
    /// <summary>
    /// Whether the tools read a revenue year a later annual report restates as that report states it
    /// (<see cref="LaterReportRevenue"/>) where this host leaves the metric to them. False unless the host's other
    /// surfaces read it so too.
    /// </summary>
    bool ReadsLaterReports => false;

    /// <summary>
    /// The issuer's annual histories for the metrics the host states, all three read together; null, or a reading
    /// without a metric, where the tools read that metric's facts themselves.
    /// </summary>
    Task<AnnualFactsReading> Read(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    );
}
