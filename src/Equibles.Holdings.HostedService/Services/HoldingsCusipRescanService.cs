using System.Data;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Holdings.HostedService.Services;

[Service]
public class HoldingsCusipRescanService(
    HoldingsCusipRescanRepository requests,
    HoldingsReplayBatchRepository batches,
    ProcessedDataSetRepository processed,
    RealtimeSweepStateRepository sweepStates,
    HoldingsDataSetClient dataSets,
    HoldingsImportFailureRepository failures,
    InstitutionalHoldingRepository holdings,
    EquityIssuerRepository issuers,
    HoldingsRescanSignal signal,
    HoldingsRealtimeReplaySignal realtimeSignal,
    ILogger<HoldingsCusipRescanService> logger,
    IOptions<WorkerOptions> options = null
)
{
    // Bounds one stored-position read, which walks every row of its filings: 500 filings took
    // 5.7 s on the production store, and an archive names several thousand.
    private const int StoredLookupFilings = 200;

    // Bump when a scan reads more CUSIPs or more of an archive than before: an open request's
    // cursor covers only what its rule read, so it restarts from the first archive.
    internal const int ScanRuleVersion = 1;

    public async Task Scan(DateOnly minReportDate, CancellationToken cancellationToken)
    {
        // Snapshot this batch: new events never reset an in-flight archive cursor.
        // A request is settled only by a scan under the current rule: one an older release closed
        // or left part-way is scanned again from the first archive.
        List<HoldingsCusipRescan> pending;
        await using (
            var transaction = await requests.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            )
        )
        {
            // A renewal not committed yet would otherwise hold again what this scan found released.
            await batches.LockUnfinished(cancellationToken);
            pending = await requests
                .GetReleased(DateTime.UtcNow)
                .Where(row => row.CompletedAt == null || row.ScanRuleVersion != ScanRuleVersion)
                .OrderBy(row => row.RequestedAt)
                .Take(1000)
                .ToListAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        if (pending.Count == 0)
            return;
        var outdated = pending.Where(row => row.ScanRuleVersion != ScanRuleVersion).ToList();
        if (outdated.Count != 0)
        {
            foreach (var request in outdated)
            {
                request.ScannedThrough = null;
                request.CompletedAt = null;
                request.ScanRuleVersion = ScanRuleVersion;
            }
            await requests.SaveChanges();
        }
        var claimed = await LoadClaimedCusips(pending, cancellationToken);
        // Requests stored before the column existed, or by a release that did not write it.
        var unnamed = pending.Where(row => row.AffectedIssuerIds == null).ToList();
        if (unnamed.Count != 0)
        {
            foreach (var request in unnamed)
                request.AffectedIssuerIds = AffectedIssuers(request, claimed.Owner);
            await requests.SaveChanges();
        }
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
            var requestsByCusip = batch
                .SelectMany(row =>
                    ScannedCusips(row, claimed)
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Select(value => (Cusip: value.Trim(), RescanId: row.Id))
                )
                .ToLookup(
                    pair => pair.Cusip,
                    pair => pair.RescanId,
                    StringComparer.OrdinalIgnoreCase
                );
            var cusips = requestsByCusip
                .Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var source = await dataSets.DownloadDataSet(archive.Name, cancellationToken);
            var named = await HoldingsCusipArchiveScanner.FindAffectedFilings(
                source,
                cusips,
                minReportDate,
                cancellationToken,
                // The replay check compares stored quantities and already treats present but
                // unparseable VALUE cells as zero.
                requireNumericFiledValues: false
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
            await requests.RecordFilings(
                affected
                    .SelectMany(filing =>
                        filing
                            .Positions.Keys.SelectMany(position => requestsByCusip[position.Cusip])
                            .Distinct()
                            .Select(rescanId => new HoldingsRescanFiling
                            {
                                RescanId = rescanId,
                                AccessionNumber = filing.AccessionNumber,
                            })
                    )
                    .ToList(),
                cancellationToken
            );
            foreach (var request in batch)
                request.ScannedThrough = archive.End;
            await requests.SaveChanges();
            await transaction.CommitAsync(cancellationToken);
            if (affected.Count != 0)
                realtimeSignal.RequestReplay();
            logger.LogInformation(
                "CUSIP rescan checked {Archive} and queued {Count} affected filings; {Settled} need no replay",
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
            // One instant for the batch and its catch-up row, whose readers compare the two.
            var now = DateTime.UtcNow;
            var replayWasWaiting =
                await processed.QueueRescanRealtimeReplay(cancellationToken) == 0;
            if (
                !replayWasWaiting
                && !await IsCatchingUp(requests, processed, sweepStates, cancellationToken)
            )
                await processed.StartRescanCatchUp(now, cancellationToken);
            foreach (var request in pending)
                request.CompletedAt = now;
            await requests.SaveChanges();
            await transaction.CommitAsync(cancellationToken);
        }
        // Not for a request a replay batch holds, which the next scan would leave alone as well.
        if (
            await requests
                .GetReleased(DateTime.UtcNow)
                .AnyAsync(
                    row => row.CompletedAt == null || row.ScanRuleVersion != ScanRuleVersion,
                    cancellationToken
                )
        )
            signal.RequestRescan();
    }

    // Whether the sweep still has to reach the day of an earlier batch. Valid only when no replay
    // was waiting: a batch still owed its rewind looks caught up, as the sweep is past its day.
    internal static async Task<bool> IsCatchingUp(
        HoldingsCusipRescanRepository requests,
        ProcessedDataSetRepository processed,
        RealtimeSweepStateRepository sweepStates,
        CancellationToken cancellationToken
    )
    {
        if (await processed.GetRescanCatchUpSince(cancellationToken) is not { } since)
            return false;
        var lastScan = await requests
            .GetAll()
            .Where(row => row.CompletedAt >= since)
            .MaxAsync(row => row.CompletedAt, cancellationToken);
        if (lastScan is not { } completed)
            return false;
        var swept = await sweepStates
            .GetByWorker(Holdings13FRealtimeWorker.WorkerStateName)
            .Select(row => (DateOnly?)row.SweptThrough)
            .SingleOrDefaultAsync(cancellationToken);
        return swept == null || swept < DateOnly.FromDateTime(completed);
    }

    // A request naming the CUSIPs whose security changed, with those of the listings they left or
    // joined, is scanned for them and for every CUSIP that resolves to the same issuer and listing
    // now: the importer stores a listing's CUSIPs as one merged row, which can be judged only
    // whole. One that does not say is scanned for every CUSIP its issuer claims, and those of
    // whichever issuer now owns a CUSIP it names: an alias or a sibling listing is announced under
    // the presentation CUSIP, which did not change.
    private static IEnumerable<string> ScannedCusips(HoldingsCusipRescan row, ClaimedCusips claimed)
    {
        if (row.ChangedCusips is { Count: > 0 } changed)
            return changed.Concat(
                changed
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .SelectMany(value =>
                        claimed.Owner.TryGetValue(value.Trim(), out var owner)
                            ? claimed.ByListing.GetValueOrDefault(owner) ?? []
                            : []
                    )
            );
        var named = new[] { row.PreviousCusip, row.Cusip };
        return named
            .Concat(claimed.ByIssuer.GetValueOrDefault(row.EquityIssuerId) ?? [])
            .Concat(
                named
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .SelectMany(value =>
                        claimed.Owner.TryGetValue(value.Trim(), out var owner)
                            ? claimed.ByIssuer.GetValueOrDefault(owner.CommonStockId) ?? []
                            : []
                    )
            );
    }

    private static IEnumerable<string> NamedCusips(HoldingsCusipRescan row) =>
        new[] { row.PreviousCusip, row.Cusip }
            .Concat(row.ChangedCusips ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim());

    /// <summary>The security each CUSIP the requests name resolves to now, for every issuer.</summary>
    internal static async Task<Dictionary<string, CusipTarget>> LoadOwners(
        EquityIssuerRepository issuers,
        IReadOnlyCollection<HoldingsCusipRescan> rows,
        CancellationToken cancellationToken
    ) =>
        CusipResolution.Resolve(
            await CusipResolution.Load(
                issuers,
                issuers.GetAll(),
                rows.SelectMany(NamedCusips).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                cancellationToken
            ),
            contested: []
        );

    /// <summary>The issuers a request can leave incomplete: its own and each named CUSIP's owner.</summary>
    internal static List<Guid> AffectedIssuers(
        HoldingsCusipRescan row,
        IReadOnlyDictionary<string, CusipTarget> owners
    ) =>
        NamedCusips(row)
            .Where(owners.ContainsKey)
            .Select(cusip => owners[cusip].CommonStockId)
            .Prepend(row.EquityIssuerId)
            .Distinct()
            .ToList();

    // Every CUSIP claimed by a request's issuer and by whichever issuer now owns a CUSIP the
    // request names, by issuer and by the listing each resolves to.
    private async Task<ClaimedCusips> LoadClaimedCusips(
        List<HoldingsCusipRescan> pending,
        CancellationToken cancellationToken
    )
    {
        var owner = await LoadOwners(issuers, pending, cancellationToken);
        var issuerIds = pending
            .Select(row => row.EquityIssuerId)
            .Concat(owner.Values.Select(target => target.CommonStockId))
            .Distinct()
            .ToList();
        // Retired issuers included, as the importer resolves them: history names their CUSIPs.
        var claims = await CusipResolution.Load(
            issuers,
            issuers.GetAll().Where(issuer => issuerIds.Contains(issuer.Id)),
            cusips: null,
            cancellationToken
        );
        return new ClaimedCusips(
            claims
                .Securities.Select(claim => (claim.EquityIssuerId, claim.Cusip))
                .Concat(claims.Aliases.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
                .Concat(claims.Listed.Select(claim => (claim.EquityIssuerId, claim.Cusip)))
                .GroupBy(claim => claim.EquityIssuerId, claim => claim.Cusip)
                .ToDictionary(group => group.Key, group => group.Distinct().ToList()),
            CusipResolution
                .Resolve(claims, contested: [])
                .GroupBy(pair => pair.Value, pair => pair.Key)
                .ToDictionary(group => group.Key, group => group.ToList()),
            owner
        );
    }

    private sealed record ClaimedCusips(
        Dictionary<Guid, List<string>> ByIssuer,
        Dictionary<CusipTarget, List<string>> ByListing,
        Dictionary<string, CusipTarget> Owner
    );

    // A queued filing re-applies its filer's later ones, so a filing a replay cannot change is left
    // out. The proof is a full match of what the archive files for the scanned CUSIPs against what
    // the accession stores for them: each position the importer stores apart (shares or principal,
    // outright or as an option) is filed under one spelling and stored as exactly one row, under
    // that spelling, with the filed quantity, in the filing's quarter and at the issuer and listing
    // the CUSIP resolves to now, and the accession stores no other row under a scanned CUSIP.
    // The scanned set holds every CUSIP of each owner, so a merged total is seen whole.
    // Anything short of it is queued: a row the archive does not describe in full, a CUSIP nobody
    // claims now, a position merged into another row, a stale row in another quarter or under
    // another spelling, or a quantity the importer repaired or can now recover.
    // The one filing left out without that proof is one its filer restated within the archive,
    // while its accession stores nothing: the import drops it and the restatement, judged in its
    // own right, speaks for the quarter.
    internal async Task<IReadOnlyList<HoldingsCusipArchiveScanner.Filing>> WithoutSettledFilings(
        IReadOnlyList<HoldingsCusipArchiveScanner.Filing> named,
        HashSet<string> cusips,
        CancellationToken cancellationToken
    )
    {
        if (named.Count == 0)
            return named;
        var applied = await LateCoverage.Load(
            holdings,
            named.Select(f => f.AccessionNumber),
            options?.Value.EnforceLateCusipPositions == true,
            cancellationToken
        );
        var original = named.ToDictionary(f => f.AccessionNumber);
        named = named.Select(f => LateCoverage.Adjust(f, applied[f.AccessionNumber])).ToList();
        var numbers = cusips
            .Concat(named.SelectMany(f => f.Positions.Keys.Select(p => p.Cusip)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var owners = CusipResolution.Resolve(
            await CusipResolution.Load(issuers, issuers.GetAll(), numbers, cancellationToken),
            contested: []
        );
        var scanned = numbers.Select(cusip => cusip.ToUpperInvariant()).Distinct().ToList();
        var requested = named.ToDictionary(
            f => f.AccessionNumber,
            f => f.Positions.Keys.Select(p => p.Cusip).ToHashSet(StringComparer.OrdinalIgnoreCase)
        );
        var stored = new Dictionary<string, List<StoredPosition>>(StringComparer.Ordinal);
        foreach (var filings in named.Chunk(StoredLookupFilings))
        {
            var accessions = filings.Select(filing => filing.AccessionNumber).ToList();
            var rows = await holdings
                .Get13FByAccessionsAndCusips(accessions, scanned)
                .Select(row => new
                {
                    row.AccessionNumber,
                    row.Cusip,
                    row.ShareType,
                    row.OptionType,
                    row.EquityIssuerId,
                    row.ListedTicker,
                    row.ReportDate,
                    row.Shares,
                })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (
                    !cusips.Contains(row.Cusip)
                    && !requested[row.AccessionNumber].Contains(row.Cusip)
                )
                    continue;
                if (!stored.TryGetValue(row.AccessionNumber, out var positions))
                    stored[row.AccessionNumber] = positions = [];
                positions.Add(
                    new StoredPosition(
                        new HoldingsCusipArchiveScanner.Position(
                            row.Cusip,
                            row.ShareType,
                            row.OptionType
                        ),
                        row.EquityIssuerId,
                        row.ListedTicker,
                        row.ReportDate,
                        row.Shares
                    )
                );
            }
        }
        var restated = named
            .Where(filing => filing.Restated)
            .Select(filing => filing.AccessionNumber)
            .ToList();
        // Any row at all, not only one under a scanned CUSIP: a replay also clears what the
        // accession left in another quarter.
        var retained =
            restated.Count == 0
                ? []
                : (
                    await holdings
                        .GetRetained13FAccessionsAmong(restated)
                        .ToListAsync(cancellationToken)
                ).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return named
            .Where(filing => !filing.Restated || retained.Contains(filing.AccessionNumber))
            .Where(filing =>
                filing.Positions.Count != 0 || stored.ContainsKey(filing.AccessionNumber)
            )
            .Where(filing =>
                !filing.PositionsRead
                || !stored.TryGetValue(filing.AccessionNumber, out var positions)
                || positions.Count != filing.Positions.Count
                // Two rows of one position (the accession under two holders) must not stand in for
                // a position that is missing.
                || positions.Select(row => row.Position).Distinct().Count() != positions.Count
                // Nor two CUSIPs of one listing, which the importer stores as one merged row.
                || positions
                    .Select(row =>
                        (
                            row.IssuerId,
                            row.ListedTicker,
                            row.Position.ShareType,
                            row.Position.OptionType
                        )
                    )
                    .Distinct()
                    .Count() != positions.Count
                || !positions.All(row =>
                    filing.Positions.TryGetValue(row.Position, out var quantity)
                    && row.Shares == quantity
                    && row.ReportDate == filing.ReportDate
                    && owners.TryGetValue(row.Position.Cusip, out var owner)
                    && row.IssuerId == owner.CommonStockId
                    && string.Equals(row.ListedTicker, owner.ListedTicker, StringComparison.Ordinal)
                )
                // One spelling per position: the importer keeps the first of two for the merged
                // row, and a replay looks the other up among every filing of the filer.
                || filing
                    .Positions.Keys.Select(position =>
                        (
                            Cusip: position.Cusip.ToUpperInvariant(),
                            position.ShareType,
                            position.OptionType
                        )
                    )
                    .Distinct()
                    .Count() != filing.Positions.Count
            )
            .Select(filing => original[filing.AccessionNumber])
            .ToList();
    }

    private sealed record StoredPosition(
        HoldingsCusipArchiveScanner.Position Position,
        Guid IssuerId,
        string ListedTicker,
        DateOnly ReportDate,
        long Shares
    );
}
