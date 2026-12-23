using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// The revenue totals an issuer's filings prove against a part tagged above them
/// (<see cref="RevenueTotalProof"/>). One loader for every reader of the revenue alias, so a period
/// shows one figure on every surface.
/// </summary>
public static class RevenueTotalFacts
{
    /// <summary>
    /// The verdict over each issuer's whole history, whatever slice of it the caller reads, so a
    /// one-year statement and the fact series agree. The evidence is loaded only for the filings that
    /// state two revenue figures for one period, which few issuers have.
    /// </summary>
    public static async Task<RevenueTotals> Load(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds.Count == 0)
            return RevenueTotals.None;

        var revenuePairs = RevenueTotalProof
            .RevenueConcepts.Select(c => (c.Taxonomy, c.Tag))
            .ToHashSet();
        var evidencePairs = RevenueTotalProof.EvidencePairs.ToHashSet();
        var pairs = revenuePairs.Concat(evidencePairs).ToHashSet();
        // Resolve returns the taxonomy x tag cross product; narrow to the exact pairs.
        var concepts = (
            await financialConceptRepository.Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(c => pairs.Contains((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => (c.Taxonomy, c.Tag));
        var revenueIds = concepts
            .Where(c => revenuePairs.Contains(c.Value))
            .Select(c => c.Key)
            .ToList();
        var evidenceIds = concepts
            .Where(c => evidencePairs.Contains(c.Value))
            .Select(c => c.Key)
            .ToList();

        var history = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f =>
                revenueIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
            )
            .ToListAsync(cancellationToken);
        var competing = RevenueTotalProof.Competing(history);
        if (competing.Count == 0)
            return RevenueTotals.None;

        var issuers = competing.Select(filing => filing.Key.IssuerId).Distinct().ToList();
        var accessions = competing.Select(filing => filing.Key.AccessionNumber).Distinct().ToList();
        var evidence = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuers)
            .Where(f =>
                evidenceIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && accessions.Contains(f.AccessionNumber)
            )
            .ToListAsync(cancellationToken);
        var claims = RevenueTotalProof.Claims(competing, evidence, concepts);
        if (claims.Count == 0)
            return RevenueTotals.None;

        return RevenueTotalProof.Settle(
            claims,
            await LoadStatements(financialFactRepository, claims, cancellationToken),
            history
        );
    }

    // The income statements of the claims' filings; a filer without other comprehensive income
    // presents one under that kind too.
    private static async Task<ILookup<string, ReportedStatementPayload>> LoadStatements(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueTotalClaim> claims,
        CancellationToken cancellationToken
    )
    {
        var issuers = claims.Select(claim => claim.Filing.IssuerId).Distinct().ToList();
        var accessions = claims.Select(claim => claim.Filing.AccessionNumber).Distinct().ToList();
        var statements = await financialFactRepository
            .GetReportedStatements()
            .Where(s =>
                issuers.Contains(s.EquityIssuerId)
                && (
                    s.Kind == ReportedStatementKind.Income
                    || s.Kind == ReportedStatementKind.ComprehensiveIncome
                )
                && !s.IsParenthetical
                && accessions.Contains(s.AccessionNumber)
            )
            .Select(s => new { s.AccessionNumber, s.Payload })
            .ToListAsync(cancellationToken);
        return statements
            .Where(s => !string.IsNullOrEmpty(s.Payload))
            .ToLookup(
                s => s.AccessionNumber,
                s => JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
            );
    }
}
