using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

/// <summary>
/// <see cref="LaterReportRevenue"/> over the stored statements: the one loader behind the readers that
/// show annual revenue, so a company's year is one figure in all of them.
/// </summary>
public static class LaterReportRevenueFacts
{
    /// <summary>
    /// <paramref name="shown"/> with its restated years replaced. Only the filings that could replace one
    /// are read. A repository left out, or a filing with no stored statement, replaces nothing.
    /// </summary>
    /// <param name="stated">The revenue alias's facts of the shown issuers, every fiscal stamp included.</param>
    public static async Task<List<FinancialFact>> Replace(
        ReportedFinancialStatementRepository statementRepository,
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<FinancialFact> stated,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        CancellationToken cancellationToken = default
    )
    {
        var candidates =
            statementRepository == null ? [] : LaterReportRevenue.Candidates(shown, stated);
        if (candidates.Count == 0)
            return [.. shown];

        var issuerIds = candidates.Select(f => f.EquityIssuerId).Distinct().ToList();
        var accessions = candidates.Select(f => f.AccessionNumber).Distinct().ToList();
        var statements = await statementRepository
            .GetAll()
            .Where(s =>
                issuerIds.Contains(s.EquityIssuerId)
                && (
                    s.Kind == ReportedStatementKind.Income
                    || s.Kind == ReportedStatementKind.ComprehensiveIncome
                )
                && accessions.Contains(s.AccessionNumber)
                && !s.IsParenthetical
            )
            .Select(s => new
            {
                s.AccessionNumber,
                s.Kind,
                s.Position,
                s.Payload,
            })
            .ToListAsync(cancellationToken);
        return LaterReportRevenue.Replace(
            shown,
            candidates,
            conceptsById,
            statements
                .Where(s => !string.IsNullOrEmpty(s.Payload))
                .Select(s => new PresentedIncomeStatement(
                    s.AccessionNumber,
                    s.Kind,
                    s.Position,
                    JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
                ))
        );
    }
}
