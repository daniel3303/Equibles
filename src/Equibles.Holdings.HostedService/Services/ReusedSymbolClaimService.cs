using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Withdraws the listed-CUSIP claims that belong to an earlier user of a fund's symbol
/// (<see cref="ReusedSymbolClaims"/>), with the positions stored through them, so a fund's page
/// never shows the holders of a company that used the symbol before the fund existed. It does the same
/// for the claims under a company's former symbol that a stored verdict proves to be another
/// security's (<see cref="WithdrawnCusips"/>).
/// </summary>
/// <remarks>
/// The recorder refuses such a pair when its settlement dates and the fund's first trading day say
/// so; this pass withdraws the ones already stored. Removing a claim announces no CUSIP change: the
/// rescan it would queue re-reads every archive for a number nothing resolves any more.
/// </remarks>
[Service(ServiceLifetime.Singleton)]
public class ReusedSymbolClaimService(
    IServiceScopeFactory scopeFactory,
    HoldingsRealtimeReplaySignal signal,
    ILogger<ReusedSymbolClaimService> logger
)
{
    // Kept for the life of the process: the worker opens a scope per cycle.
    private string _loggedInDoubt = "";
    private string _loggedKept = "";

    /// <summary>What one pass withdrew, and the filings it queued for another import.</summary>
    public sealed record Result(
        int Symbols,
        int Claims,
        int Positions,
        int Replays,
        int InDoubt,
        int Failed = 0,
        int Kept = 0
    );

    public async Task<Result> Reconcile(CancellationToken cancellationToken)
    {
        int keptCount;
        List<ReusedSymbolClaim> named;
        List<WithdrawnCusipClaim> anothers;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
            named = await ReusedSymbolClaims.Query(dbContext).ToListAsync(cancellationToken);
            (anothers, var kept) = await Withdrawable(
                dbContext,
                await WithdrawnCusips.Query(dbContext, null).ToListAsync(cancellationToken),
                cancellationToken
            );
            LogKept(kept);
            keptCount = kept.Count;
        }

        var inDoubt = named.Where(claim => !claim.IsInvestmentCompany).ToList();
        LogInDoubt(inDoubt);

        var symbols = 0;
        var claims = 0;
        var positions = 0;
        var replays = 0;
        var failed = 0;
        var firstReports = new Dictionary<Guid, FirstReportRead>();
        var withdrawals = named
            .Where(claim => claim.IsInvestmentCompany)
            .GroupBy(claim => (claim.EquityIssuerId, claim.ListedTicker))
            .Select(symbol =>
                (
                    symbol.Key.ListedTicker,
                    Run: (Func<Task<(int Claims, int Positions, int Replays)?>>)(
                        () =>
                            Withdraw(
                                symbol.Key.EquityIssuerId,
                                symbol.Key.ListedTicker,
                                cancellationToken
                            )
                    )
                )
            )
            .Concat(
                anothers.Select(claim =>
                    (
                        claim.ListedTicker,
                        Run: (Func<Task<(int Claims, int Positions, int Replays)?>>)(
                            () => WithdrawAnothers(claim, firstReports, cancellationToken)
                        )
                    )
                )
            )
            .ToList();
        foreach (var (listedTicker, run) in withdrawals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var withdrawn = await run();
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
                    listedTicker
                );
            }
        }
        // Until a queued filing is read again, what a merged position held of the fund is missing.
        if (replays > 0)
            signal.RequestRecovery();
        return new Result(symbols, claims, positions, replays, inDoubt.Count, failed, keptCount);
    }

    // What a proof alone may not decide. A number with a proven owner moves there with its holders. A
    // later user of a symbol the issuer still lists is a listing on the wrong issuer, not a stray
    // number. And positions no record gives to anyone stay readable, unless the number stopped before
    // the issuer existed: that proof needs no owner.
    private static async Task<(
        List<WithdrawnCusipClaim> Withdraw,
        List<(WithdrawnCusipClaim Claim, string Reason)> Kept
    )> Withdrawable(
        EquiblesFinancialDbContext dbContext,
        List<WithdrawnCusipClaim> named,
        CancellationToken cancellationToken
    )
    {
        var withdraw = new List<WithdrawnCusipClaim>();
        var kept = new List<(WithdrawnCusipClaim, string)>();
        if (named.Count == 0)
            return (withdraw, kept);
        var facts = await MovedSymbolNumbers.Load(
            dbContext,
            [.. named.Select(claim => claim.Cusip)],
            cancellationToken
        );
        foreach (var claim in named)
        {
            var reason =
                claim.Proof == CusipWithdrawalProof.InDoubt ? "in doubt"
                : MovedSymbolRule.OwnerOf(facts, claim.Cusip) != null ? "waits for its owner"
                : facts
                    .Listings(MovedSymbolFacts.SymbolOf(claim.ListedTicker))
                    .Any(listing =>
                        listing.EquityIssuerId == claim.EquityIssuerId && listing.Active
                    )
                    ? "the issuer lists the symbol live"
                : claim.Proof != CusipWithdrawalProof.BeforeFirstReport
                && await HasPositions(dbContext, claim, cancellationToken)
                    ? "has positions and no known owner"
                : null;
            if (reason == null)
                withdraw.Add(claim);
            else
                kept.Add((claim, reason));
        }
        return (withdraw, kept);
    }

    // Under any label: a position stored under another symbol of the issuer loses its claim as well.
    private static Task<bool> HasPositions(
        EquiblesFinancialDbContext dbContext,
        WithdrawnCusipClaim claim,
        CancellationToken cancellationToken
    ) => PositionsUnderAnyLabel(dbContext, AsReused(claim)).AnyAsync(cancellationToken);

    private void LogKept(List<(WithdrawnCusipClaim Claim, string Reason)> kept)
    {
        var claims = string.Join(
            ", ",
            kept.Select(row =>
                    $"{row.Claim.IssuerName} {row.Claim.ListedTicker} {row.Claim.Cusip} ({row.Claim.Proof}: {row.Reason})"
                )
                .Order(StringComparer.Ordinal)
        );
        var changed = Interlocked.Exchange(ref _loggedKept, claims) != claims;
        if (kept.Count > 0)
            logger.Log(
                changed ? LogLevel.Warning : LogLevel.Debug,
                "Reused-symbol claims: {Count} claim(s) that read as another security's stay: {Claims}",
                kept.Count,
                claims
            );
    }

    // The set hardly ever changes, so only a change is worth a warning.
    private void LogInDoubt(List<ReusedSymbolClaim> inDoubt)
    {
        var claims = string.Join(
            ", ",
            inDoubt
                .Select(claim => $"{claim.IssuerName} {claim.ListedTicker} {claim.Cusip}")
                .Order(StringComparer.Ordinal)
        );
        var changed = Interlocked.Exchange(ref _loggedInDoubt, claims) != claims;
        if (inDoubt.Count > 0)
            logger.Log(
                changed ? LogLevel.Warning : LogLevel.Debug,
                "Reused-symbol claims: {Count} claim(s) of issuers that are not funds stay in doubt, each can be the issuer's own former symbol: {Claims}",
                inDoubt.Count,
                claims
            );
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
        await using var transaction = await LockIssuer(
            scope,
            dbContext,
            issuerId,
            cancellationToken
        );
        var claims = (
            await ReusedSymbolClaims.Query(dbContext, issuerId).ToListAsync(cancellationToken)
        )
            .Where(claim => claim.IsInvestmentCompany && claim.ListedTicker == listedTicker)
            .ToList();
        if (claims.Count == 0)
            return null;
        // A number with a proven owner is nobody's leftover. On the owner it is an earlier number of
        // a fund that changed trust, whose new prices can start after it stopped settling. On
        // another issuer it waits there for the transfer, which may have failed this cycle.
        var facts = await MovedSymbolNumbers.Load(
            dbContext,
            [.. claims.Select(claim => claim.Cusip)],
            cancellationToken
        );
        claims.RemoveAll(claim => MovedSymbolRule.OwnerOf(facts, claim.Cusip) != null);
        if (claims.Count == 0)
            return null;

        var removed = await Remove(
            dbContext,
            issuerId,
            listedTicker,
            claims,
            transaction,
            cancellationToken
        );
        logger.LogWarning(
            "Reused-symbol claims: withdrew {Claims} claim(s) ({Cusips}) an earlier user of {ListedTicker} left on {Issuer}, with {Positions} stored position(s); {Replays} filing(s) queued for another import",
            claims.Count,
            string.Join(", ", claims.Select(claim => claim.Cusip)),
            listedTicker,
            claims[0].IssuerName,
            removed.Positions,
            removed.Replays
        );
        return (claims.Count, removed.Positions, removed.Replays);
    }

    // Null when the proof or what allowed the withdrawal, read again under the locks, is gone.
    private async Task<(int Claims, int Positions, int Replays)?> WithdrawAnothers(
        WithdrawnCusipClaim named,
        Dictionary<Guid, FirstReportRead> firstReports,
        CancellationToken cancellationToken
    )
    {
        // Before the locks, so EDGAR is never waited for while they are held.
        if (
            named.Proof == CusipWithdrawalProof.BeforeFirstReport
            && !firstReports.ContainsKey(named.EquityIssuerId)
        )
        {
            await using var reading = scopeFactory.CreateAsyncScope();
            firstReports[named.EquityIssuerId] = await reading
                .ServiceProvider.GetRequiredService<CusipWithdrawalProver>()
                .ReadFirstReport(named.EquityIssuerId, cancellationToken);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await using var transaction = await LockIssuer(
            scope,
            dbContext,
            named.EquityIssuerId,
            cancellationToken
        );
        var (claims, _) = await Withdrawable(
            dbContext,
            await WithdrawnCusips.Query(dbContext, named.EvidenceId).ToListAsync(cancellationToken),
            cancellationToken
        );
        if (claims is not [var claim])
            return null;
        var proof = await scope
            .ServiceProvider.GetRequiredService<CusipWithdrawalProver>()
            .Prove(
                claim.EquityIssuerId,
                claim.ListedTicker,
                claim.Cusip,
                firstReports.GetValueOrDefault(claim.EquityIssuerId),
                cancellationToken
            );
        if (proof != claim.Proof)
            return null;

        var removed = await Remove(
            dbContext,
            claim.EquityIssuerId,
            claim.ListedTicker,
            [AsReused(claim)],
            transaction,
            cancellationToken
        );
        logger.LogWarning(
            "Reused-symbol claims: withdrew {Cusip} under {ListedTicker} from {Issuer}, another security's number ({Proof}), with {Positions} stored position(s); {Replays} filing(s) queued for another import",
            claim.Cusip,
            claim.ListedTicker,
            claim.IssuerName,
            claim.Proof,
            removed.Positions,
            removed.Replays
        );
        return (1, removed.Positions, removed.Replays);
    }

    // The company's own shares can only be in a merged position from the time the other security used
    // the symbol, so that use's first day stands where a fund's first trading day does.
    private static ReusedSymbolClaim AsReused(WithdrawnCusipClaim claim) =>
        new()
        {
            EvidenceId = claim.EvidenceId,
            EquityIssuerId = claim.EquityIssuerId,
            IssuerName = claim.IssuerName,
            ListedTicker = claim.ListedTicker,
            Cusip = claim.Cusip,
            FirstTradedOn = claim.FirstSettledOn,
        };

    // The CUSIP identity lock comes before the issuer lock, the order every identity writer takes them
    // in; an import holds the issuer lock while it writes, so none is in flight.
    private static async Task<IDbContextTransaction> LockIssuer(
        AsyncServiceScope scope,
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        var transaction = await scope
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .BeginCusipIdentityWrite(cancellationToken);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = {issuerId} FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        return transaction;
    }

    // Deletes the claims with their positions, adjusts what was added up from them and commits.
    private static async Task<(int Positions, int Replays)> Remove(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        string listedTicker,
        List<ReusedSymbolClaim> claims,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken
    )
    {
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
                .. removed.Select(position => new HoldingsRollupRefresher.WithdrawnPosition(
                    position.AccessionNumber,
                    position.InstitutionalHolderId,
                    position.FilingDate,
                    position.ReportDate,
                    position.IsAmendment,
                    position.FilingType,
                    position.Value
                )),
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
        return (removed.Count, replays);
    }

    // Every filing type, whatever case the filer spelled the CUSIP in. Label and no label are read
    // separately, since an index serves each and not the two together.
    private static IQueryable<InstitutionalHolding>[] PositionsOf(
        EquiblesFinancialDbContext dbContext,
        ReusedSymbolClaim claim
    )
    {
        var holdings = PositionsUnderAnyLabel(dbContext, claim);
        return
        [
            holdings.Where(holding => holding.ListedTicker == claim.ListedTicker),
            holdings.Where(holding => holding.ListedTicker == null),
        ];
    }

    private static IQueryable<InstitutionalHolding> PositionsUnderAnyLabel(
        EquiblesFinancialDbContext dbContext,
        ReusedSymbolClaim claim
    ) =>
        dbContext
            .Set<InstitutionalHolding>()
            .Where(holding =>
                holding.EquityIssuerId == claim.EquityIssuerId
                && holding.Cusip.ToUpper() == claim.Cusip
            );

    private static async Task<List<RemovedPosition>> ReadPositions(
        EquiblesFinancialDbContext dbContext,
        ReusedSymbolClaim claim,
        CancellationToken cancellationToken
    )
    {
        var positions = new List<RemovedPosition>();
        foreach (var labelled in PositionsOf(dbContext, claim))
            positions.AddRange(
                await labelled
                    .Select(holding => new RemovedPosition(
                        holding.Id,
                        holding.InstitutionalHolderId,
                        holding.AccessionNumber,
                        holding.InstitutionalHolder.Cik,
                        holding.FilingDate,
                        holding.ReportDate,
                        holding.IsAmendment,
                        holding.FilingType,
                        holding.Value,
                        holding.ManagerEntries.Count,
                        holding.ReportDate >= claim.FirstTradedOn
                    ))
                    .ToListAsync(cancellationToken)
            );
        return positions;
    }

    // Some filers go on reporting the earlier number beside the fund's own, and an import stores
    // the two as one position under whichever came first, with one manager entry per filed line.
    // So a removed position of several lines, from a quarter the fund traded in, can hold the
    // fund's shares, and any surviving one of several lines the earlier security's. Only the filing
    // says; it is read again.
    private static async Task<int> QueueMergedFilings(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        string listedTicker,
        List<RemovedPosition> removed,
        CancellationToken cancellationToken
    )
    {
        var filings = removed
            .Where(position =>
                position.FilingType == FilingType.Form13F
                && position.FundTraded
                && position.Lines != 1
            )
            .Select(position => new HoldingsReplayQueue.Filing(
                position.AccessionNumber,
                position.Cik,
                position.FilingDate
            ))
            .ToList();
        filings.AddRange(
            await dbContext
                .Set<InstitutionalHolding>()
                .Where(holding =>
                    holding.EquityIssuerId == issuerId
                    && holding.ListedTicker == listedTicker
                    && holding.FilingType == FilingType.Form13F
                    && holding.ManagerEntries.Count > 1
                )
                .Select(holding => new HoldingsReplayQueue.Filing(
                    holding.AccessionNumber,
                    holding.InstitutionalHolder.Cik,
                    holding.FilingDate
                ))
                .ToListAsync(cancellationToken)
        );
        return await HoldingsReplayQueue.Enqueue(dbContext, filings, cancellationToken);
    }

    private sealed record RemovedPosition(
        Guid Id,
        Guid InstitutionalHolderId,
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        DateOnly ReportDate,
        bool IsAmendment,
        FilingType FilingType,
        long Value,
        int Lines,
        bool FundTraded
    );
}
