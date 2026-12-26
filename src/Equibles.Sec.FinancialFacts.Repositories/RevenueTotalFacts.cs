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
    /// one-year statement and the fact series agree. The evidence is loaded only for the periods a filing
    /// states two revenue figures for, which few issuers have, and for the filings beside a proven total. It says which figure to read; a reader that compares figures asks
    /// <see cref="LoadComparable"/> instead.
    /// </summary>
    /// <param name="optIn">The host's registration; null, for a host without one, proves nothing.</param>
    public static async Task<RevenueTotals> Load(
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
        return proven == null
            ? RevenueTotals.None
            : await Weigh(proven, forComparison: false, financialFactRepository, cancellationToken);
    }

    /// <summary>
    /// The same totals with the evidence a comparison takes, off one read of the history: every filing's
    /// sums, not only those beside a proven total, since a figure under any tag can be set against one. A reader that only shows figures asks
    /// <see cref="Load"/>; an issuer without a proven total costs nothing more.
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
        return proven == null
            ? ComparableRevenueTotals.None
            : await Weigh(proven, forComparison: true, financialFactRepository, cancellationToken);
    }

    // A statement that names another total outweighs the filing's sums, so it is asked wherever it can.
    private static async Task<ComparableRevenueTotals> Weigh(
        Proven proven,
        bool forComparison,
        FinancialFactRepository financialFactRepository,
        CancellationToken cancellationToken
    )
    {
        var readings = RevenueTotalProof.Readings(proven.Totals, proven.History, forComparison);
        var evidence = await LoadEvidence(
            financialFactRepository,
            readings.Select(filing => filing.Key).ToList(),
            proven.EvidenceIds,
            cancellationToken
        );
        // The sums of a shared filing prove nothing without its own statement, so it is asked as well.
        var sharedFilings = await LoadSharedFilings(
            financialFactRepository,
            readings.Select(filing => filing.Key).ToList(),
            cancellationToken
        );
        var asked = RevenueTotalProof.StatementsToAsk(
            proven.Totals,
            readings,
            proven.History,
            evidence,
            proven.Concepts,
            sharedFilings
        );
        var statements = await LoadStatements(financialFactRepository, asked, cancellationToken);
        return RevenueTotalProof.Weigh(
            proven.Totals,
            readings,
            proven.History,
            evidence,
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
            statements.SharedFilings
        );
        var issuers = totals.Claims.Select(claim => claim.Filing.IssuerId).ToHashSet();
        return issuers.Count == 0
            ? null
            : new Proven(
                totals,
                history.Where(f => issuers.Contains(f.EquityIssuerId)).ToList(),
                concepts,
                evidenceIds
            );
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

    private static async Task<
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)>
    > LoadSharedFilings(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueFiling> filings,
        CancellationToken cancellationToken
    )
    {
        var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
        var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
        var shared = await financialFactRepository
            .GetTrackedReportedStatementFilings(issuers, accessions)
            .Select(document => new { document.EquityIssuerId, document.AccessionNumber })
            .ToListAsync(cancellationToken);
        return shared
            .Select(document => (document.EquityIssuerId, document.AccessionNumber))
            .ToHashSet();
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
