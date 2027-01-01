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

    /// <summary>
    /// Revenue aliases always take a total proven inside the selected filing. Only a host opting
    /// into the broader reading lets another filing replace a figure or supply the proof.
    /// </summary>
    /// <param name="held">The issuers' whole filed revenue, from a caller that already read it.</param>
    public static async Task<ComparableRevenueTotals> LoadAlias(
        RevenueTotalsOptIn optIn,
        FinancialFactRepository facts,
        FinancialConceptRepository concepts,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<FinancialFact> held = null
    ) =>
        optIn == null
            ? (
                await FiledRevenueTotals.Load(facts, concepts, issuerIds, cancellationToken, held)
            ).Verdict
            : await LoadComparable(optIn, facts, concepts, issuerIds, cancellationToken);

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
            proven.Evidence,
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
        List<ConceptKey> Evidence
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

        var (concepts, revenueLines, evidenceLines) = await ResolveConcepts(
            financialConceptRepository,
            cancellationToken
        );
        var history = await LoadHistory(
            financialFactRepository,
            issuerIds,
            revenueLines,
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
                evidenceLines,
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
                evidenceLines
            );
    }

    internal static async Task<(
        Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> Concepts,
        List<ConceptKey> RevenueLines,
        List<ConceptKey> EvidenceLines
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
        return (concepts, Lines(revenuePairs), Lines(evidencePairs));

        List<ConceptKey> Lines(HashSet<(FactTaxonomy, string)> wanted) =>
            concepts
                .Where(c => wanted.Contains(c.Value))
                .Select(c => new ConceptKey(c.Key, c.Value.Taxonomy, c.Value.Tag))
                .ToList();
    }

    internal static Task<List<FinancialFact>> LoadHistory(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<ConceptKey> revenueLines,
        CancellationToken cancellationToken
    ) =>
        financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds, revenueLines)
            // Read only: a caller reading many issuers in one scope would otherwise hold every fact tracked.
            .AsNoTracking()
            .Where(f => f.PeriodType == FactPeriodType.Duration)
            .ToListAsync(cancellationToken);

    internal static Task<List<FinancialFact>> LoadEvidence(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueFiling> filings,
        IReadOnlyCollection<ConceptKey> evidenceLines,
        CancellationToken cancellationToken
    )
    {
        var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
        var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
        return financialFactRepository
            .GetConsolidatedByIssuerIds(issuers, evidenceLines)
            .AsNoTracking()
            .Where(f =>
                f.PeriodType == FactPeriodType.Duration && accessions.Contains(f.AccessionNumber)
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
    internal static async Task<(
        ILookup<(Guid IssuerId, string AccessionNumber), ReportedStatementPayload> Payloads,
        IReadOnlySet<(Guid IssuerId, string AccessionNumber)> SharedFilings
    )> LoadStatements(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<RevenueFiling> filings,
        CancellationToken cancellationToken,
        IReadOnlyCollection<FinancialFact> sources = null
    )
    {
        var issuers = filings.Select(filing => filing.IssuerId).Distinct().ToList();
        var accessions = filings.Select(filing => filing.AccessionNumber).Distinct().ToList();
        var stamps = sources
            ?.Select(f => (f.EquityIssuerId, f.AccessionNumber, f.FiledDate, f.Form))
            .ToHashSet();
        var requireConsolidated = stamps != null;
        var statements = await financialFactRepository
            .GetReportedStatements()
            .Where(s =>
                issuers.Contains(s.EquityIssuerId)
                && (
                    s.Kind == ReportedStatementKind.Income
                    || s.Kind == ReportedStatementKind.ComprehensiveIncome
                )
                && !s.IsParenthetical
                && (!requireConsolidated || !s.IsLimitedScope)
                && accessions.Contains(s.AccessionNumber)
            )
            .Select(s => new
            {
                s.EquityIssuerId,
                s.AccessionNumber,
                s.Form,
                s.FiledDate,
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
                        Form = document.DocumentType,
                        FiledDate = document.ReportingDate,
                        Payload = (string)null,
                        SharedFiling = true,
                    })
            )
            .ToListAsync(cancellationToken);
        // Taken before the payload checks: a filing whose own statement they leave out is still shared.
        var shared = statements
            .Where(statement => statement.SharedFiling)
            .Select(statement => (statement.EquityIssuerId, statement.AccessionNumber))
            .ToHashSet();
        var payloads = statements
            .Where(s =>
                !string.IsNullOrWhiteSpace(s.Payload)
                && (
                    stamps == null
                    || stamps.Contains((s.EquityIssuerId, s.AccessionNumber, s.FiledDate, s.Form))
                )
            )
            .ToLookup(
                s => (s.EquityIssuerId, s.AccessionNumber),
                s => JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
            );
        return (payloads, shared);
    }
}
