using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Withdraws the listed-CUSIP claims that belong to an earlier user of a fund's symbol
/// (<see cref="ReusedSymbolClaims"/>), with the positions stored through them, so a fund's page
/// never shows the holders of a company that used the symbol before the fund existed.
/// </summary>
/// <remarks>
/// The recorder refuses such a pair once its settlement dates are known; this pass withdraws the
/// ones recorded before that. Removing a claim announces no CUSIP change: the rescan it would queue
/// re-reads every archive for a number nothing resolves any more.
/// </remarks>
[Service]
public class ReusedSymbolClaimService(
    IServiceScopeFactory scopeFactory,
    ILogger<ReusedSymbolClaimService> logger
)
{
    /// <summary>What one pass withdrew, and the filings it queued for another import.</summary>
    public sealed record Result(
        int Symbols,
        int Claims,
        int Positions,
        int Replays,
        int InDoubt,
        int Failed = 0
    );

    public async Task<Result> Reconcile(CancellationToken cancellationToken)
    {
        List<ReusedSymbolClaim> named;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            named = await ReusedSymbolClaims.Query(dbContext).ToListAsync(cancellationToken);
        }

        var inDoubt = named.Where(claim => !claim.IsInvestmentCompany).ToList();
        if (inDoubt.Count > 0)
            logger.LogWarning(
                "Reused-symbol claims: {Count} claim(s) of issuers that are not funds stay in doubt, each can be the issuer's own former symbol: {Claims}",
                inDoubt.Count,
                string.Join(
                    ", ",
                    inDoubt
                        .OrderBy(claim => claim.ListedTicker, StringComparer.Ordinal)
                        .Select(claim => $"{claim.IssuerName} {claim.ListedTicker} {claim.Cusip}")
                )
            );

        var symbols = 0;
        var claims = 0;
        var positions = 0;
        var replays = 0;
        var failed = 0;
        foreach (
            var symbol in named
                .Where(claim => claim.IsInvestmentCompany)
                .GroupBy(claim => (claim.EquityIssuerId, claim.ListedTicker))
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var withdrawn = await Withdraw(
                    symbol.Key.EquityIssuerId,
                    symbol.Key.ListedTicker,
                    cancellationToken
                );
                if (withdrawn == null)
                    continue;
                symbols++;
                claims += withdrawn.Value.Claims;
                positions += withdrawn.Value.Positions;
                replays += withdrawn.Value.Replays;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Its transaction rolled back whole, so the next cycle retries the symbol.
                failed++;
                logger.LogWarning(
                    exception,
                    "Reused-symbol claims: {ListedTicker} was not reconciled",
                    symbol.Key.ListedTicker
                );
            }
        }
        return new Result(symbols, claims, positions, replays, inDoubt.Count, failed);
    }

    // Null when the proof, read again under the locks, no longer names a claim of the symbol.
    private async Task<(int Claims, int Positions, int Replays)?> Withdraw(
        Guid issuerId,
        string listedTicker,
        CancellationToken cancellationToken
    )
    {
        // One scope per symbol: a failure leaves no tracked state for the next.
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        // The CUSIP identity lock comes before the issuer lock, the order every identity writer
        // takes them in; an import holds the issuer lock while it writes, so none is in flight.
        await using var transaction = await issuers.BeginCusipIdentityWrite(cancellationToken);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = {issuerId} FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        var claims = (
            await ReusedSymbolClaims.Query(dbContext, issuerId).ToListAsync(cancellationToken)
        )
            .Where(claim => claim.IsInvestmentCompany && claim.ListedTicker == listedTicker)
            .ToList();
        if (claims.Count == 0)
            return null;

        var removed = new List<RemovedPosition>();
        foreach (var claim in claims)
            removed.AddRange(await ReadPositions(dbContext, claim, cancellationToken));
        var ids = removed.Select(position => position.Id).ToArray();
        await dbContext
            .Set<InstitutionalHolding>()
            .Where(holding => ids.Contains(holding.Id))
            .ExecuteDeleteAsync(cancellationToken);
        var evidenceIds = claims.Select(claim => claim.EvidenceId).ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM "EquityListingCusipEvidence" WHERE "Id" = ANY ({evidenceIds}::uuid[])
            """,
            cancellationToken
        );

        await HoldingsRollupRefresher.WithdrawFromFilings(
            dbContext,
            [
                .. removed
                    .Where(position => position.AccessionNumber != null)
                    .GroupBy(position => position.AccessionNumber, StringComparer.Ordinal)
                    .Select(filing =>
                        (filing.Key, filing.Count(), filing.Sum(position => position.Value))
                    ),
            ],
            cancellationToken
        );
        var replays = await QueueMergedFilings(
            dbContext,
            issuerId,
            listedTicker,
            removed,
            cancellationToken
        );
        // The removal and its rebuild intent commit together: once the positions are gone, a retry
        // cannot tell which quarters held them.
        await HoldingsRollupRefresher.MarkAumSnapshotsDirty(
            dbContext,
            [.. removed.Select(position => position.ReportDate).Distinct()],
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);

        logger.LogWarning(
            "Reused-symbol claims: withdrew {Claims} claim(s) ({Cusips}) an earlier user of {ListedTicker} left on {Issuer}, with {Positions} stored position(s); {Replays} filing(s) queued for another import",
            claims.Count,
            string.Join(", ", claims.Select(claim => claim.Cusip)),
            listedTicker,
            claims[0].IssuerName,
            removed.Count,
            replays
        );
        return (claims.Count, removed.Count, replays);
    }

    // Every filing type, whatever case the filer spelled the CUSIP in. Label and no label are read
    // separately, since an index serves each and not the two together.
    private static async Task<List<RemovedPosition>> ReadPositions(
        EquiblesFinancialDbContext dbContext,
        ReusedSymbolClaim claim,
        CancellationToken cancellationToken
    )
    {
        var holdings = dbContext
            .Set<InstitutionalHolding>()
            .Where(holding =>
                holding.EquityIssuerId == claim.EquityIssuerId
                && holding.Cusip.ToUpper() == claim.Cusip
            );
        var positions = new List<RemovedPosition>();
        foreach (
            var labelled in new[]
            {
                holdings.Where(holding => holding.ListedTicker == claim.ListedTicker),
                holdings.Where(holding => holding.ListedTicker == null),
            }
        )
            positions.AddRange(
                await labelled
                    .Select(holding => new RemovedPosition(
                        holding.Id,
                        holding.InstitutionalHolderId,
                        holding.AccessionNumber,
                        holding.InstitutionalHolder.Cik,
                        holding.FilingDate,
                        holding.ReportDate,
                        holding.FilingType,
                        holding.Value,
                        holding.ManagerEntries.Count,
                        holding.ReportDate > claim.LastSettledOn,
                        holding.ReportDate >= claim.FirstTradedOn
                    ))
                    .ToListAsync(cancellationToken)
            );
        return positions;
    }

    // Some filers go on reporting the earlier number beside the fund's own, and an import stores
    // the two as one position under whichever came first, with one manager entry per filed line.
    // So a removed position of several lines, from a quarter the fund traded in, can hold the
    // fund's shares, and a surviving one of a filer that reported the earlier number after it
    // stopped settling can hold the earlier security's. Only the filing says; it is read again.
    private static async Task<int> QueueMergedFilings(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        string listedTicker,
        List<RemovedPosition> removed,
        CancellationToken cancellationToken
    )
    {
        var removed13F = removed
            .Where(position => position.FilingType == FilingType.Form13F)
            .ToList();
        var filings = removed13F
            .Where(position => position.FundTraded && position.Lines != 1)
            .Select(position => new MergedFiling(
                position.AccessionNumber,
                position.Cik,
                position.FilingDate
            ))
            .ToList();
        var lateFilers = removed13F
            .Where(position => position.AfterLastSettlement)
            .Select(position => position.InstitutionalHolderId)
            .Distinct()
            .ToList();
        if (lateFilers.Count > 0)
            filings.AddRange(
                await dbContext
                    .Set<InstitutionalHolding>()
                    .Where(holding =>
                        holding.EquityIssuerId == issuerId
                        && holding.ListedTicker == listedTicker
                        && holding.FilingType == FilingType.Form13F
                        && lateFilers.Contains(holding.InstitutionalHolderId)
                        && holding.ManagerEntries.Count > 1
                    )
                    .Select(holding => new MergedFiling(
                        holding.AccessionNumber,
                        holding.InstitutionalHolder.Cik,
                        holding.FilingDate
                    ))
                    .ToListAsync(cancellationToken)
            );
        var due = filings
            .Where(filing =>
                !string.IsNullOrWhiteSpace(filing.AccessionNumber)
                && !string.IsNullOrWhiteSpace(filing.Cik)
            )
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
                // Whatever attempt is already waiting may have read the claim this pass withdrew.
                supersedesActiveAttempt: true,
                reason: stored.Contains(filing.AccessionNumber)
                    ? HoldingsImportFailureReason.StoredReplay
                    : HoldingsImportFailureReason.PendingRecovery
            );
        return due.Count;
    }

    private sealed record RemovedPosition(
        Guid Id,
        Guid InstitutionalHolderId,
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        DateOnly ReportDate,
        FilingType FilingType,
        long Value,
        int Lines,
        bool AfterLastSettlement,
        bool FundTraded
    );

    private sealed record MergedFiling(string AccessionNumber, string Cik, DateOnly FilingDate);
}
