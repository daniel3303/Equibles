using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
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
                revenueIds.Contains(f.FinancialConceptId) && f.PeriodType == FactPeriodType.Duration
            )
            .ToListAsync(cancellationToken);
        var competing = RevenueTotalProof.Competing(history);
        if (competing.Count == 0)
            return RevenueTotals.None;

        var claims = RevenueTotalProof.Claims(
            competing,
            await LoadEvidence(competing.Select(filing => filing.Key).ToList()),
            concepts
        );
        if (claims.Count == 0)
            return RevenueTotals.None;

        var totals = RevenueTotalProof.Settle(
            claims,
            await LoadStatements(
                financialFactRepository,
                claims.Select(claim => claim.Filing).ToList(),
                cancellationToken
            ),
            history
        );
        if (totals.Claims.Count == 0)
            return RevenueTotals.None;

        // What the part's tag is in the filings that stay on it, the cheapest proof first: the total's
        // tag at the same figure, then the filing's own sums, then its income statement.
        var readings = RevenueTotalProof.PartReadings(totals, history);
        var standing = RevenueTotalProof.Restated(totals, history);
        var open = Open();
        if (open.Count > 0)
            standing.UnionWith(
                RevenueTotalProof.Weigh(
                    open,
                    await LoadEvidence(open.Select(filing => filing.Key).ToList()),
                    concepts,
                    Array.Empty<ReportedStatementPayload>().ToLookup(_ => "")
                )
            );
        open = Open();
        if (open.Count > 0)
            standing.UnionWith(
                RevenueTotalProof.Weigh(
                    open,
                    [],
                    concepts,
                    await LoadStatements(
                        financialFactRepository,
                        open.Select(filing => filing.Key).ToList(),
                        cancellationToken
                    )
                )
            );
        return new RevenueTotals(totals.Claims, standing);

        List<IGrouping<RevenueFiling, FinancialFact>> Open() =>
            readings
                .Where(filing =>
                    filing.Any(f =>
                        !standing.Contains(new RevenueFigure(filing.Key, f.FinancialConceptId))
                    )
                )
                .ToList();

        async Task<List<FinancialFact>> LoadEvidence(IReadOnlyCollection<RevenueFiling> filings)
        {
            var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
            var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
            return await financialFactRepository
                .GetConsolidatedByIssuerIds(issuers)
                .Where(f =>
                    evidenceIds.Contains(f.FinancialConceptId)
                    && f.PeriodType == FactPeriodType.Duration
                    && accessions.Contains(f.AccessionNumber)
                )
                .ToListAsync(cancellationToken);
        }
    }

    // The income statements of the filings; a filer without other comprehensive income
    // presents one under that kind too.
    private static async Task<ILookup<string, ReportedStatementPayload>> LoadStatements(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueFiling> filings,
        CancellationToken cancellationToken
    )
    {
        var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
        var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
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
