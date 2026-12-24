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
    /// state two revenue figures for one period, which few issuers have. It says which figure to read; a
    /// reader that compares figures asks <see cref="LoadComparable"/> instead.
    /// </summary>
    /// <param name="optIn">The host's registration; null, for a host without one, proves nothing.</param>
    public static async Task<RevenueTotals> Load(
        RevenueTotalsOptIn optIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    ) =>
        (
            await Prove(
                optIn,
                financialFactRepository,
                financialConceptRepository,
                issuerIds,
                cancellationToken
            )
        )?.Totals
        ?? RevenueTotals.None;

    /// <summary>
    /// The same totals with the evidence a comparison takes, off one read of the history. That evidence is
    /// nearly half the cost of the verdict, so a reader that only shows figures asks <see cref="Load"/>; an
    /// issuer without a proven total costs nothing more.
    /// </summary>
    /// <param name="optIn">The host's registration; null, for a host without one, proves nothing.</param>
    public static async Task<ComparableRevenueTotals> LoadComparable(
        RevenueTotalsOptIn optIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        var proven = await Prove(
            optIn,
            financialFactRepository,
            financialConceptRepository,
            issuerIds,
            cancellationToken
        );
        if (proven == null)
            return ComparableRevenueTotals.None;

        var totals = proven.Totals;
        var issuers = totals.Claims.Select(claim => claim.Filing.IssuerId).ToHashSet();
        var history = proven.History.Where(f => issuers.Contains(f.EquityIssuerId)).ToList();
        // What the part's tag is in the filings that stay on it. Their statements are always asked: one
        // that names another total outweighs any other sign that the figure is one.
        var readings = RevenueTotalProof.PartReadings(totals, history);
        var restatements = RevenueTotalProof.Restatements(totals, readings, history);
        var filings = readings.Select(filing => filing.Key).ToList();
        var statements = await LoadStatements(
            financialFactRepository,
            [.. filings, .. restatements.SelectMany(witnesses => witnesses)],
            cancellationToken
        );
        return RevenueTotalProof.Weigh(
            totals,
            readings,
            restatements,
            await LoadEvidence(
                financialFactRepository,
                filings,
                proven.EvidenceIds,
                cancellationToken
            ),
            proven.Concepts,
            statements.Payloads,
            statements.SharedFilings
        );
    }

    private sealed record Proven(
        RevenueTotals Totals,
        List<FinancialFact> History,
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> Concepts,
        List<Guid> EvidenceIds
    );

    // Null where no total is proven.
    private static async Task<Proven> Prove(
        RevenueTotalsOptIn optIn,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (optIn == null || issuerIds.Count == 0)
            return null;

        var (concepts, revenueIds, evidenceIds) = await ResolveConcepts(
            financialConceptRepository,
            cancellationToken
        );
        var history = await LoadHistory(
            financialFactRepository,
            issuerIds,
            revenueIds,
            cancellationToken
        );
        var competing = RevenueTotalProof.Competing(history);
        if (competing.Count == 0)
            return null;

        var claims = RevenueTotalProof.Claims(
            competing,
            await LoadEvidence(
                financialFactRepository,
                competing.Select(filing => filing.Key).ToList(),
                evidenceIds,
                cancellationToken
            ),
            concepts
        );
        if (claims.Count == 0)
            return null;

        var statements = await LoadStatements(
            financialFactRepository,
            claims.Select(claim => claim.Filing).ToList(),
            cancellationToken
        );
        var totals = RevenueTotalProof.Settle(
            claims,
            statements.Payloads,
            history,
            statements.SharedFilings
        );
        return totals.Claims.Count == 0 ? null : new Proven(totals, history, concepts, evidenceIds);
    }

    private static async Task<(
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> Concepts,
        List<Guid> RevenueIds,
        List<Guid> EvidenceIds
    )> ResolveConcepts(
        FinancialConceptRepository financialConceptRepository,
        CancellationToken cancellationToken
    )
    {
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
        return (
            concepts,
            concepts.Where(c => revenuePairs.Contains(c.Value)).Select(c => c.Key).ToList(),
            concepts.Where(c => evidencePairs.Contains(c.Value)).Select(c => c.Key).ToList()
        );
    }

    private static Task<List<FinancialFact>> LoadHistory(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<Guid> revenueIds,
        CancellationToken cancellationToken
    ) =>
        financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            // Read only: a caller reading many issuers in one scope would otherwise hold every fact tracked.
            .AsNoTracking()
            .Where(f =>
                revenueIds.Contains(f.FinancialConceptId) && f.PeriodType == FactPeriodType.Duration
            )
            .ToListAsync(cancellationToken);

    private static Task<List<FinancialFact>> LoadEvidence(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueFiling> filings,
        IReadOnlyCollection<Guid> evidenceIds,
        CancellationToken cancellationToken
    )
    {
        var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
        var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
        return financialFactRepository
            .GetConsolidatedByIssuerIds(issuers)
            .AsNoTracking()
            .Where(f =>
                evidenceIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && accessions.Contains(f.AccessionNumber)
            )
            .ToListAsync(cancellationToken);
    }

    // The income statements of the filings; a filer without other comprehensive income
    // presents one under that kind too. One filing can cover several registrants, and a statement speaks
    // only for its own.
    private static async Task<(
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> Payloads,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> SharedFilings
    )> LoadStatements(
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
            .Select(s => new
            {
                s.EquityIssuerId,
                s.AccessionNumber,
                s.Payload,
                SharedFiling = false,
            })
            // Read the proof requirement and the eligible payloads from the same snapshot.
            .Concat(
                financialFactRepository
                    .GetTrackedReportedStatementFilings(issuers, accessions)
                    .Select(document => new
                    {
                        document.EquityIssuerId,
                        document.AccessionNumber,
                        Payload = (string)null,
                        SharedFiling = true,
                    })
            )
            .ToListAsync(cancellationToken);
        var shared = statements
            .Where(statement => statement.SharedFiling)
            .Select(statement => (statement.EquityIssuerId, statement.AccessionNumber))
            .ToHashSet();
        var payloads = statements
            .Where(s => !string.IsNullOrEmpty(s.Payload))
            .ToLookup(
                s => (s.EquityIssuerId, s.AccessionNumber),
                s => JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
            );
        return (payloads, shared);
    }
}
