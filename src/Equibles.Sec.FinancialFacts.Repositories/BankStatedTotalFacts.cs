using System.Text.Json;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// <see cref="BankStatedTotals"/> over the stored facts and statements, for every reader of a bank's revenue. Only a
/// reader that has finished its rows and still misses a period asks, and only a bank whose filings leave a line of its
/// statement untagged there costs a query: two for the figures under the other tag, then one for the statements of the
/// filings that close on them.
/// </summary>
public static class BankStatedTotalFacts
{
    /// <summary>Read the filed statements needed to prove revenue for an issuer's missing periods.</summary>
    /// <param name="factRepository">Bound to a past day, it reads what was filed by then.</param>
    /// <param name="proofs">What each issuer's filings prove (<see cref="BankTopLineFacts.LoadProofs"/>).</param>
    /// <param name="revenue">The issuers' whole revenue history as filed.</param>
    /// <param name="conceptsById">The variants <paramref name="revenue"/> is filed under.</param>
    /// <param name="isMissing">Whether the reader shows no revenue for this figure's period.</param>
    /// <param name="asOriginallyReported">Whether to consider printed totals that preceded later standard facts.</param>
    /// <param name="cancellationToken">Cancels the fact and statement reads.</param>
    public static async Task<BankStatedTotals> Load(
        FinancialFactRepository factRepository,
        IReadOnlyCollection<BankSumProof> proofs,
        IReadOnlyCollection<FinancialFact> revenue,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        Func<FinancialFact, bool> isMissing,
        bool asOriginallyReported = false,
        CancellationToken cancellationToken = default
    )
    {
        // A fiscal year keeps one measure, so a year with any revenue of its own is left as it is. A fee the filing
        // shows to be a part is no revenue, nor is a tag the reading leaves out beside a refused sum.
        var ownYears = revenue
            .Where(f =>
                f.PeriodType == FactPeriodType.Duration
                && !proofs.Any(proof =>
                    proof.WithholdsRevenueComponent(
                        f,
                        conceptsById.GetValueOrDefault(f.FinancialConceptId)
                    ) || proof.WithholdsRevenue(f, conceptsById, asOriginallyReported)
                )
            )
            .Select(f => (f.EquityIssuerId, f.FiscalYear))
            .ToHashSet();
        var candidates = BankStatedCandidates.Of(
            proofs,
            f => !ownYears.Contains((f.EquityIssuerId, f.FiscalYear)) && isMissing(f),
            asOriginallyReported
        );
        if (candidates.IsEmpty)
            return BankStatedTotals.None;

        var lines = await factRepository.ResolveUsGaap(
            [BankStatedTotals.TotalTag],
            cancellationToken
        );
        if (lines.Count == 0)
            return BankStatedTotals.None;
        var periodEnds = candidates.PeriodEnds;
        candidates = candidates.Closing(
            await factRepository
                .GetConsolidatedByIssuerIds(candidates.IssuerIds, lines)
                .AsNoTracking()
                .Where(f =>
                    f.PeriodType == FactPeriodType.Duration && periodEnds.Contains(f.PeriodEnd)
                )
                .ToListAsync(cancellationToken)
        );
        if (candidates.IsEmpty)
            return BankStatedTotals.None;

        var (issuerIds, accessions) = (candidates.IssuerIds, candidates.Accessions);
        return candidates.Prove(
            await LoadStatements(factRepository, issuerIds, accessions, cancellationToken)
        );
    }

    internal static async Task<List<PublishedIncomeStatement>> LoadStatements(
        FinancialFactRepository factRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<string> accessions,
        CancellationToken cancellationToken
    )
    {
        var statements = await factRepository
            .GetReportedStatements()
            .Where(s =>
                issuerIds.Contains(s.EquityIssuerId)
                && s.Kind == ReportedStatementKind.Income
                && accessions.Contains(s.AccessionNumber)
                && !s.IsParenthetical
                && !s.IsLimitedScope
            )
            .Select(s => new
            {
                s.EquityIssuerId,
                s.AccessionNumber,
                s.Form,
                s.FiledDate,
                s.PrimaryPeriodEnd,
                s.RoleShortName,
                s.Currency,
                s.Scale,
                s.Payload,
                s.DocumentId,
                FilingIssuerId = s.Document.EquityIssuerId,
                FilingAccession = s.Document.AccessionNumber,
                FilingForm = s.Document.DocumentType,
                FilingDate = s.Document.ReportingDate,
                FilingPeriodEnd = s.Document.ReportingForDate,
            })
            .ToListAsync(cancellationToken);
        return statements.ConvertAll(s => new PublishedIncomeStatement(
            s.EquityIssuerId,
            s.AccessionNumber,
            s.Form,
            s.FiledDate,
            s.PrimaryPeriodEnd,
            s.RoleShortName,
            s.Currency,
            s.Scale,
            new(
                s.DocumentId,
                s.FilingIssuerId,
                s.FilingAccession,
                s.FilingForm,
                s.FilingDate,
                s.FilingPeriodEnd
            ),
            string.IsNullOrEmpty(s.Payload)
                ? null
                : JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)
        ));
    }
}
