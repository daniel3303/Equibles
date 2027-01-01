using Equibles.DelayedTrades.BusinessLogic.Listings;
using Equibles.DelayedTrades.BusinessLogic.Prints;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// How a file venue's settled session reaches the sinks. Its file is on disk before the daily marker is written and goes
// once every sink took it, so nothing between the two can strand a sink. A parts venue's session is not kept this way.
public partial class DelayedTradeImportService
{
    internal DelayedTradeDeliveryStore DeliveryStore =>
        new(options.Value.PartCacheDirectory ?? DelayedTradeSessionFileStore.DefaultRoot);

    // Delivers again, from disk alone, every marked session a sink still lacks, oldest first. offered names the sessions
    // this pass already offered in vain. Nothing is fetched and no daily bar or marker is written. A loss is only found
    // here: the caller reports it, then drops it (DropLostDelivery).
    public async Task<IReadOnlyList<DelayedTradeDeliveryEntry>> RedeliverSessions(
        EquityMarket market,
        IDelayedTradeSource source,
        IReadOnlySet<DateOnly> offered,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        if (source is IIncrementalDelayedTradeSource)
            return [];
        var zone = DelayedTradeClock.Zone(market);
        var retentionDays = Math.Max(1, options.Value.ClosingSessionRetentionDays);
        var oldestKept = DelayedTradeClock.LocalDate(utcNow, zone).AddDays(-retentionDays);
        var store = DeliveryStore;
        var entries = new List<DelayedTradeDeliveryEntry>();
        foreach (var day in store.Days(market.Code).Where(day => !offered.Contains(day)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var settleLock = await AcquireSessionSettleLock(
                    market.Code,
                    day,
                    cancellationToken
                );
                var marker = await SettledMarker(market, day, cancellationToken);
                if (marker == null || !store.Holds(market.Code, marker))
                {
                    // Left by a derivation that never reached its marker, or expired unsettled, which its gap reports. An
                    // unmarked session within retention is the settle's own: the next attempt keeps its file again.
                    if (marker != null || day < oldestKept)
                        store.Drop(market.Code, day);
                    continue;
                }
                var kept = store.Read(market.Code, marker);
                if (kept == null)
                {
                    entries.Add(
                        new DelayedTradeDeliveryEntry(
                            day,
                            [],
                            marker,
                            DelayedTradeDeliveryLoss.Damaged
                        )
                    );
                    continue;
                }
                // An expired session is offered too, once: no worker may have run since it was kept or corrected.
                var failures = await Deliver(
                    market,
                    source,
                    kept.File,
                    zone,
                    marker,
                    OwedOutcome(marker),
                    null,
                    null,
                    cancellationToken
                );
                if (failures.Count > 0)
                    entries.Add(
                        new DelayedTradeDeliveryEntry(
                            day,
                            failures,
                            marker,
                            day < oldestKept
                                ? DelayedTradeDeliveryLoss.Expired
                                : DelayedTradeDeliveryLoss.None
                        )
                    );
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                logger.LogError(
                    exception,
                    "{Market} {Session}: the kept file could not be delivered to the session sinks",
                    market.Code,
                    day
                );
                entries.Add(
                    new DelayedTradeDeliveryEntry(
                        day,
                        [new DelayedTradeSinkFailure(nameof(DelayedTradeDeliveryStore), exception)]
                    )
                );
            }
        }
        return entries;
    }

    // Drops the file of a delivery reported lost. The report is made without the settle lock, so what was lost is judged
    // again under it: a session derived again since has a file of its own to deliver, and a damaged file can have been
    // kept again. Returns false for one that stays and is delivered after all.
    public async Task<bool> DropLostDelivery(
        EquityMarket market,
        DelayedTradeDeliveryEntry lost,
        CancellationToken cancellationToken
    )
    {
        await using var settleLock = await AcquireSessionSettleLock(
            market.Code,
            lost.SessionDate,
            cancellationToken
        );
        var store = DeliveryStore;
        var marker = await SettledMarker(market, lost.SessionDate, cancellationToken);
        if (
            marker == null
            || !NamesSameFile(marker, lost.Partition)
            || marker.RederivedCount != lost.Partition.RederivedCount
            || (
                lost.Loss == DelayedTradeDeliveryLoss.Damaged
                && store.Read(market.Code, marker) != null
            )
        )
            return false;
        store.DropVersion(market.Code, marker);
        return true;
    }

    private static bool NamesSameFile(
        DelayedTradeImportPartition marker,
        DelayedTradeImportPartition other
    ) =>
        marker.FileSha256 == other.FileSha256 && marker.UnreadFileCount == other.UnreadFileCount;

    // Keeps the exact file a marker is about to name, under the settle lock and before that marker is written. A disk
    // that refuses it never stops the settle, whose sinks are offered the session from memory; the failure is reported.
    private DelayedTradeSinkFailure KeepForSinks(
        EquityMarket market,
        DateOnly sessionDate,
        DelayedTradeFile file,
        int unreadCount,
        DelayedTradeImportPartition standing
    )
    {
        if (file.Content == null || !HasSinks())
            return null;
        try
        {
            DeliveryStore.Keep(market.Code, sessionDate, file, unreadCount, standing);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(
                exception,
                "{Market} {Session}: the settled file could not be kept for the session sinks",
                market.Code,
                sessionDate
            );
            return new DelayedTradeSinkFailure(nameof(DelayedTradeDeliveryStore), exception);
        }
    }

    // Offers a session the caller just marked, or found marked, to the sinks. The settle lock is held throughout and the
    // marker read again under it, so an overlapping worker's later derivation is never followed by this older file.
    private async Task<IReadOnlyList<DelayedTradeSinkFailure>> DeliverSession(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        TimeZoneInfo zone,
        DelayedTradeImportPartition settled,
        DelayedTradeSettleOutcome outcome,
        DelayedTradeModificationLedger ledger,
        DelayedTradeListingMap map,
        CancellationToken cancellationToken
    )
    {
        if (!HasSinks())
            return [];
        try
        {
            await using var settleLock = await AcquireSessionSettleLock(
                market.Code,
                settled.PartitionDate,
                cancellationToken
            );
            var marker = await SettledMarker(market, settled.PartitionDate, cancellationToken);
            if (marker == null || !NamesSameFile(marker, settled))
                return [];
            // Found marked, the session may be served by now as another file than the marker's: a later one, or one whose
            // companion did not read. Neither may pass for the marked session, so the kept file is offered or none.
            if (
                outcome == DelayedTradeSettleOutcome.AlreadyImported
                && !await IsMarkedFile(market, file, marker, cancellationToken)
            )
                file = null;
            return await Deliver(
                market,
                source,
                file,
                zone,
                marker,
                outcome,
                ledger,
                map,
                cancellationToken
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            logger.LogError(
                exception,
                "{Market} settle {Date}: the session could not be delivered to its sinks; the settled bars stand",
                market.Code,
                settled.PartitionDate
            );
            return [new DelayedTradeSinkFailure(nameof(IDelayedTradeSessionSink), exception)];
        }
    }

    // Whether a served file is the very one a whole marker names. The hash alone does not say so: a companion that could
    // not be read has none, and neither has one the venue answered missing because nothing of it traded.
    private async Task<bool> IsMarkedFile(
        EquityMarket market,
        DelayedTradeFile file,
        DelayedTradeImportPartition marker,
        CancellationToken cancellationToken
    )
    {
        if (file.SessionSha256 != marker.FileSha256)
            return false;
        foreach (var companion in file.Companions)
        {
            if (
                companion.Outcome == DelayedTradeFetchOutcome.Unreadable
                || (
                    companion.Outcome == DelayedTradeFetchOutcome.NoSession
                    && await ServedForSession(
                        market,
                        companion,
                        marker.PartitionDate,
                        cancellationToken
                    )
                )
            )
                return false;
        }
        return true;
    }

    // One delivery under the settle lock. file is the one the marker names, or null to take it from disk. It goes once
    // every sink took it; until then the sinks that did are remembered with it and left out.
    private async Task<IReadOnlyList<DelayedTradeSinkFailure>> Deliver(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        TimeZoneInfo zone,
        DelayedTradeImportPartition marker,
        DelayedTradeSettleOutcome outcome,
        DelayedTradeModificationLedger ledger,
        DelayedTradeListingMap map,
        CancellationToken cancellationToken
    )
    {
        var store = DeliveryStore;
        var taken = TakenOfKept(store, market, marker);
        var isKept = taken != null;
        taken ??= [];
        if (file == null)
        {
            // A damaged file is left for RedeliverSessions to report.
            file = isKept ? store.Read(market.Code, marker)?.File : null;
            ledger = null;
            if (file == null)
                return [];
        }
        if (isKept && outcome == DelayedTradeSettleOutcome.AlreadyImported)
            outcome = OwedOutcome(marker);
        var failures = await OfferSession(
            market,
            source,
            file,
            zone,
            marker.PartitionDate,
            outcome,
            ledger,
            map,
            cancellationToken,
            whole: marker.UnreadFileCount == 0,
            taken: taken
        );
        if (!isKept && failures.Count == 0)
            return failures;
        try
        {
            // Also repairs a damaged copy while its bytes are at hand.
            if (!isKept || (failures.Count > 0 && store.Read(market.Code, marker) == null))
                store.Keep(market.Code, marker.PartitionDate, file, marker.UnreadFileCount, marker);
            // First, so a file that cannot be deleted is still never delivered twice.
            store.MarkTaken(market.Code, marker, taken);
            if (failures.Count == 0)
                store.Drop(market.Code, marker.PartitionDate);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market} {Session}: what the session sinks took could not be recorded on disk",
                market.Code,
                marker.PartitionDate
            );
        }
        return failures;
    }

    // The sinks that took the marker's kept file, or null when none is kept. A disk that cannot be read counts as none: the
    // session in memory is still offered.
    private HashSet<string> TakenOfKept(
        DelayedTradeDeliveryStore store,
        EquityMarket market,
        DelayedTradeImportPartition marker
    )
    {
        try
        {
            return store.Holds(market.Code, marker) ? store.Taken(market.Code, marker) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market} {Session}: the file kept for the session sinks could not be inspected",
                market.Code,
                marker.PartitionDate
            );
            return null;
        }
    }

    // What a kept file is offered as. A sink skips a session it holds when nothing new was derived, so a correction whose
    // delivery failed must come back as one, or the sink would keep the figures it corrected.
    private static DelayedTradeSettleOutcome OwedOutcome(DelayedTradeImportPartition marker) =>
        marker.RederivedCount > 0
            ? DelayedTradeSettleOutcome.Rederived
            : DelayedTradeSettleOutcome.AlreadyImported;

    // Whether a sink is registered, asked without building one: a sink that cannot be built is still owed its sessions.
    private bool HasSinks()
    {
        using var scope = scopeFactory.CreateScope();
        return scope
                .ServiceProvider.GetService<IServiceProviderIsService>()
                ?.IsService(typeof(IDelayedTradeSessionSink))
            ?? true;
    }

    private async Task<DelayedTradeImportPartition> SettledMarker(
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
            .GetMarker(
                DelayedTradeDataset.SettledBars,
                sessionDate,
                market.Code,
                cancellationToken
            );
    }
}
