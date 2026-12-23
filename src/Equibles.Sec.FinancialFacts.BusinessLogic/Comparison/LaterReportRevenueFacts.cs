using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

/// <summary>
/// <see cref="LaterReportRevenue"/> over the stored facts and statements: the one loader behind the readers
/// that show annual revenue, so a company's year is judged on the same evidence, and is one figure, in all
/// of them.
/// </summary>
public static class LaterReportRevenueFacts
{
    /// <summary>
    /// <paramref name="shown"/> with its restated years replaced. Statements left out, or a filing with none
    /// stored, replace nothing. A reader of a past day passes facts and statements bound to that day.
    /// </summary>
    /// <param name="shown">Revenue rows as picked, of one issuer or many.</param>
    /// <param name="conceptIds">The revenue alias's concepts.</param>
    public static async Task<List<FinancialFact>> Replace(
        FinancialFactRepository factRepository,
        IQueryable<ReportedFinancialStatement> reportedStatements,
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<Guid> conceptIds,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        CancellationToken cancellationToken = default
    )
    {
        var years = shown.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear).ToList();
        if (reportedStatements == null || years.Count == 0)
            return [.. shown];

        // The shown years alone tell most issuers need no more. A report stamps its comparatives into its
        // own fiscal year, so the dates find them.
        var periodEnds = years.Select(f => f.PeriodEnd).Distinct().ToList();
        var stated = await Revenue([.. years.Select(f => f.EquityIssuerId).Distinct()])
            .Where(f =>
                f.FiscalPeriod == SecFiscalPeriod.FullYear && periodEnds.Contains(f.PeriodEnd)
            )
            .ToListAsync(cancellationToken);
        var restatedIssuers = LaterReportRevenue
            .Candidates(years, stated)
            .Select(f => f.EquityIssuerId)
            .Distinct()
            .ToList();
        if (restatedIssuers.Count == 0)
            return [.. shown];

        // A part of revenue a filing tags beside the whole is told by the tags' other periods (RevenueSlices),
        // so the rest are judged on their whole history.
        var history = await Revenue(restatedIssuers).ToListAsync(cancellationToken);
        var candidates = LaterReportRevenue.Candidates(
            years,
            history
                .GroupBy(f => f.EquityIssuerId)
                .SelectMany(own => RevenueSlices.Without([.. own]))
        );
        if (candidates.Count == 0)
            return [.. shown];

        IQueryable<FinancialFact> Revenue(List<Guid> issuerIds) =>
            factRepository
                .GetConsolidatedByIssuerIds(issuerIds)
                // Read only: a caller reading many issuers in one scope would otherwise hold every fact tracked.
                .AsNoTracking()
                .Where(f =>
                    conceptIds.Contains(f.FinancialConceptId)
                    && f.PeriodType == FactPeriodType.Duration
                );

        var issuerIds = candidates.Select(f => f.EquityIssuerId).Distinct().ToList();
        var accessions = candidates.Select(f => f.AccessionNumber).Distinct().ToList();
        var statements = await reportedStatements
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
                s.EquityIssuerId,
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
                    s.EquityIssuerId,
                    s.AccessionNumber,
                    s.Kind,
                    s.Position,
                    JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
                ))
        );
    }

    /// <summary>
    /// The years of one issuer's shown series whose change compares two bases
    /// (<see cref="RestatedYearBreaks"/>); reads nothing where no year is restated.
    /// </summary>
    /// <param name="shown">The whole series, its restated years replaced.</param>
    /// <param name="filed">Each restated row with the figure the year's own report filed.</param>
    /// <param name="conceptIds">The revenue alias's concepts.</param>
    public static async Task<List<FinancialFact>> Breaks(
        FinancialFactRepository factRepository,
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyDictionary<FinancialFact, decimal> filed,
        IReadOnlyCollection<Guid> conceptIds,
        CancellationToken cancellationToken = default
    )
    {
        if (filed.Count == 0)
            return [];
        var issuerIds = filed.Keys.Select(f => f.EquityIssuerId).Distinct().ToList();
        // A figure a host states can name no filing.
        var accessions = filed
            .Keys.Select(f => f.AccessionNumber)
            .Where(accession => !string.IsNullOrEmpty(accession))
            .Distinct()
            .ToList();
        var reports = await factRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .AsNoTracking()
            .Where(f =>
                accessions.Contains(f.AccessionNumber)
                && conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
            )
            .ToListAsync(cancellationToken);
        return RestatedYearBreaks.Find(shown, filed, reports);
    }
}
