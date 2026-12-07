using System.Data;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

[Service]
public class HoldingsCusipRescanService(
    HoldingsCusipRescanRepository requests,
    ProcessedDataSetRepository processed,
    HoldingsDataSetClient dataSets,
    HoldingsImportFailureRepository failures,
    InstitutionalHoldingRepository holdings,
    EquityIssuerRepository issuers,
    HoldingsRescanSignal signal,
    HoldingsRealtimeReplaySignal realtimeSignal,
    ILogger<HoldingsCusipRescanService> logger
)
{
    // Bounds one stored-position read, which walks every row of its filings: 500 filings took
    // 5.7 s on the production store, and an archive names several thousand.
    private const int StoredLookupFilings = 200;

    public async Task Scan(DateOnly minReportDate, CancellationToken cancellationToken)
    {
        // Snapshot this batch: new events never reset an in-flight archive cursor.
        var pending = await requests
            .GetAll()
            .Where(row => row.CompletedAt == null)
            .OrderBy(row => row.RequestedAt)
            .Take(1000)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
            return;
        // An alias or a sibling listing is announced under its issuer's presentation CUSIP, so a
        // request does not name the CUSIP that became resolvable. Scan every CUSIP its issuer claims.
        var claimed = await LoadClaimedCusips(pending, cancellationToken);
        var names = await processed
            .GetAll()
            .Select(row => row.FileName)
            .ToListAsync(cancellationToken);
        var archives = names
            .Select(name => new
            {
                Name = name,
                End = Holdings13FRealtimeWorker.ParseDataSetEndDate(name),
            })
            .Where(row => row.End >= minReportDate)
            .OrderBy(row => row.End)
            .ToList();
        foreach (var archive in archives)
        {
            var batch = pending
                .Where(row => row.ScannedThrough == null || row.ScannedThrough < archive.End)
                .ToList();
            if (batch.Count == 0)
                continue;
            var cusips = batch
                .SelectMany(row =>
                    new[] { row.PreviousCusip, row.Cusip }.Concat(
                        claimed.GetValueOrDefault(row.EquityIssuerId) ?? []
                    )
                )
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var source = await dataSets.DownloadDataSet(archive.Name, cancellationToken);
            var named = await HoldingsCusipArchiveScanner.FindAffectedFilings(
                source,
                cusips,
                minReportDate,
                cancellationToken
            );
            var affected = await WithoutSettledFilings(named, cusips, cancellationToken);
            // A filing whose every tracked position waited on the new identity stored nothing:
            // only one with stored rows is a replay that withholds no filing from its quarter.
            var stored =
                affected.Count == 0
                    ? []
                    : (
                        await holdings
                            .GetRetained13FAccessionsAmong(
                                affected.Select(filing => filing.AccessionNumber).ToList()
                            )
                            .ToListAsync(cancellationToken)
                    ).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await using var transaction = await requests.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            foreach (var filing in affected)
                await failures.EnqueueRecovery(
                    filing.AccessionNumber,
                    filing.Cik,
                    filing.FilingDate,
                    cancellationToken,
                    supersedesActiveAttempt: true,
                    reason: stored.Contains(filing.AccessionNumber)
                        ? HoldingsImportFailureReason.StoredReplay
                        : HoldingsImportFailureReason.PendingRecovery
                );
            foreach (var request in batch)
                request.ScannedThrough = archive.End;
            await requests.SaveChanges();
            await transaction.CommitAsync(cancellationToken);
            if (affected.Count != 0)
                realtimeSignal.RequestReplay();
            logger.LogInformation(
                "CUSIP rescan checked {Archive} and queued {Count} affected filings; {Settled} already store every rescanned position",
                archive.Name,
                affected.Count,
                named.Count - affected.Count
            );
        }

        // The unpublished tail has no bulk source yet. Preserve the existing ordered
        // realtime replay for that window, without invalidating any quarterly markers.
        await using (
            var transaction = await requests.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            )
        )
        {
            await processed.QueueRealtimeReplay(cancellationToken);
            foreach (var request in pending)
                request.CompletedAt = DateTime.UtcNow;
            await requests.SaveChanges();
            await transaction.CommitAsync(cancellationToken);
        }
        if (await requests.GetAll().AnyAsync(row => row.CompletedAt == null, cancellationToken))
            signal.RequestRescan();
    }

    private async Task<Dictionary<Guid, List<string>>> LoadClaimedCusips(
        List<HoldingsCusipRescan> pending,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = pending.Select(row => row.EquityIssuerId).Distinct().ToList();
        // Retired issuers included, as the importer resolves them: history names their CUSIPs.
        var claims = await CusipResolution.Load(
            issuers,
            issuers.GetAll().Where(issuer => issuerIds.Contains(issuer.Id)),
            cusips: null,
            cancellationToken
        );
        return claims
            .Securities.Select(claim => (claim.EquityIssuerId, claim.Cusip))
            .Concat(claims.Aliases.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
            .Concat(claims.Listed.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
            .GroupBy(claim => claim.EquityIssuerId, claim => claim.Cusip)
            .ToDictionary(group => group.Key, group => group.Distinct().ToList());
    }

    // A replay changes nothing for a filing that stores every scanned CUSIP it names under the
    // issuer the CUSIP resolves to now, and each queued filing re-applies its filer's later ones.
    // A replay keeps a stored row's listed ticker, so the ticker is no part of the proof. A CUSIP
    // nobody claims now, or one the filing stores under no row of its own, proves nothing.
    private async Task<IReadOnlyList<HoldingsCusipArchiveScanner.Filing>> WithoutSettledFilings(
        IReadOnlyList<HoldingsCusipArchiveScanner.Filing> named,
        HashSet<string> cusips,
        CancellationToken cancellationToken
    )
    {
        if (named.Count == 0)
            return named;
        var owners = CusipResolution.Resolve(
            await CusipResolution.Load(
                issuers,
                issuers.GetAll(),
                cusips.ToList(),
                cancellationToken
            ),
            contested: []
        );
        var scanned = cusips.Select(cusip => cusip.ToUpperInvariant()).Distinct().ToList();
        var storedOwners = new Dictionary<(string Accession, string Cusip), HashSet<Guid>>();
        foreach (var filings in named.Chunk(StoredLookupFilings))
        {
            var accessions = filings.Select(filing => filing.AccessionNumber).ToList();
            var rows = await holdings
                .Get13FByAccessionsAndCusips(accessions, scanned)
                .Select(row => new
                {
                    row.AccessionNumber,
                    Cusip = row.Cusip.ToUpper(),
                    row.EquityIssuerId,
                })
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                var key = (row.AccessionNumber, row.Cusip);
                if (!storedOwners.TryGetValue(key, out var stored))
                    storedOwners[key] = stored = [];
                stored.Add(row.EquityIssuerId);
            }
        }
        return named
            .Where(filing =>
                !filing.Cusips.All(cusip =>
                    owners.TryGetValue(cusip, out var owner)
                    && storedOwners.TryGetValue((filing.AccessionNumber, cusip), out var stored)
                    && stored.Count == 1
                    && stored.Contains(owner.CommonStockId)
                )
            )
            .ToList();
    }
}
