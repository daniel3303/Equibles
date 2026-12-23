using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>Queues 13F filings for another import after a pass changed what they resolve to.</summary>
internal static class HoldingsReplayQueue
{
    internal sealed record Filing(string AccessionNumber, string Cik, DateOnly FilingDate)
    {
        public bool CanBeRead =>
            !string.IsNullOrWhiteSpace(AccessionNumber) && !string.IsNullOrWhiteSpace(Cik);
    }

    /// <summary>
    /// Queues each filing once and returns how many. Called after the caller's deletes and inside
    /// its transaction: a filing with rows left is a stored replay, which no page warns about.
    /// </summary>
    internal static async Task<int> Enqueue(
        EquiblesFinancialDbContext dbContext,
        IEnumerable<Filing> filings,
        CancellationToken cancellationToken
    )
    {
        var due = filings
            .Where(filing => filing.CanBeRead)
            .DistinctBy(filing => filing.AccessionNumber)
            .ToList();
        if (due.Count == 0)
            return 0;

        var accessions = due.Select(filing => filing.AccessionNumber).ToList();
        var stored = await dbContext
            .Set<InstitutionalHolding>()
            .Where(holding => accessions.Contains(holding.AccessionNumber))
            .Select(holding => holding.AccessionNumber)
            .Distinct()
            .ToHashSetAsync(cancellationToken);
        var failures = new HoldingsImportFailureRepository(dbContext);
        foreach (var filing in due)
            await failures.EnqueueRecovery(
                filing.AccessionNumber,
                filing.Cik,
                filing.FilingDate,
                cancellationToken,
                // Whatever attempt is already waiting may have read the numbers as they were.
                supersedesActiveAttempt: true,
                reason: stored.Contains(filing.AccessionNumber)
                    ? HoldingsImportFailureReason.StoredReplay
                    : HoldingsImportFailureReason.PendingRecovery
            );
        return due.Count;
    }
}
