using Equibles.Core.Extensions;
using Equibles.DelayedTrades.BusinessLogic.Listings;
using Equibles.DelayedTrades.BusinessLogic.Prints;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// A venue that publishes each session as many parts. The intraday poll reads only the parts of today's session
// no capture row names yet, oldest first and at most a batch a poll, and folds them into each listing's reading;
// the parts' captures are saved with the readings, so a restart or an hours-long gap resumes where the last
// save left off and no part is read twice. The parts read are kept on disk until their session settles, so the
// settle, which reads the whole previous session into a spool file it deletes afterwards, fetches only the parts
// the poll never read.
public partial class DelayedTradeImportService
{
    private DelayedTradePartCache PartCache =>
        new(options.Value.PartCacheDirectory ?? DelayedTradePartCache.DefaultRoot);

    private async Task<DelayedTradeIntradayResult> PollIntradayParts(
        EquityMarket market,
        IIncrementalDelayedTradeSource source,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        var zone = DelayedTradeClock.Zone(market);
        var day = DelayedTradeClock.LocalDate(utcNow, zone);
        var listed = await source.ListParts(market.DelayedTradeLocationCode, cancellationToken);
        PruneParts(market, listed);
        var session = listed.Where(part => part.Day == day).ToList();
        if (session.Count == 0)
        {
            await RecordCapture(
                market,
                ListingFile(source, market, DelayedTradeWindow.CurrentSession, utcNow),
                0,
                null,
                cancellationToken
            );
            return new DelayedTradeIntradayResult(
                DelayedTradeIntradayOutcome.NoSession,
                null,
                0,
                0,
                0,
                0,
                0
            );
        }

        var read = await ReadParts(market, day, cancellationToken);
        var delay = TimeSpan.FromMinutes(Math.Max(0, options.Value.PublicationDelayMinutes));
        // A part is whole and old enough once its minute ended at least the delay ago.
        var unread = session
            .Where(part =>
                !read.ContainsKey(part.SourceUrl) && part.MinuteUtc.AddMinutes(1) <= utcNow - delay
            )
            .ToList();
        var batch = await FetchBatch(
            market,
            source,
            unread.Take(Math.Max(1, options.Value.MaxPartsPerPoll)).ToList(),
            cancellationToken
        );
        if (batch.Count == 0)
            return new DelayedTradeIntradayResult(
                DelayedTradeIntradayOutcome.NothingMatched,
                day,
                0,
                0,
                0,
                0,
                0
            );

        KeepParts(market, batch);
        var map = await LoadListings(market, cancellationToken);
        var counters = new DelayedTradeParseCounters();
        var ledger = DelayedTradeModificationLedger.Build(BatchPrints(source, batch, counters));
        var originals = new HashSet<string>(StringComparer.Ordinal);
        var corrections = new List<DelayedTradePrint>();
        var unmatched = new HashSet<(string, string)>();
        var droppedAsFresh = 0;
        var newest = batch.Max(entry => entry.File.FetchedAtUtc);
        IEnumerable<DelayedTradePrint> Matched()
        {
            foreach (var print in BatchPrints(source, batch, new DelayedTradeParseCounters()))
            {
                if (print.Modification != DelayedTradeModification.None)
                    corrections.Add(print);
                else if (ledger.IsModified(print.TradeId))
                    originals.Add(print.TradeId);
                if (!ledger.IsEffective(print) || !DelayedTradePrintFilter.IsCounted(print))
                    continue;
                if (!DelayedTradePrintFilter.IsDelayed(print, newest, delay))
                {
                    droppedAsFresh++;
                    continue;
                }
                if (!map.TryResolve(print.Isin, print.Venue, out var listing))
                {
                    unmatched.Add((print.Isin, print.Venue));
                    continue;
                }
                if (
                    !DelayedTradePrintFilter.MatchesQuotation(
                        print,
                        listing.TradingCurrency,
                        listing.QuoteUnitMultiplier
                    )
                )
                    continue;
                yield return print;
            }
        }
        var aggregation = DelayedTradeSessionAggregator.Aggregate(
            Matched(),
            zone,
            options.Value.DetectDuplicateTradeIds
        );
        var through = ThroughUtc(session, read, batch);
        var complete = IsPastClose(
            market,
            zone,
            through,
            Math.Max(0, options.Value.PartCompletionMinutes)
        );
        var captures = batch.Select(entry => Capture(market, entry.File, entry.Rows, day)).ToList();

        // A correction of a listed line's print an earlier poll already folded in cannot be undone by folding:
        // the session read so far is read again whole, from the kept parts, and replaces the readings.
        var late = corrections
            .Where(print =>
                !originals.Contains(print.TradeId) && map.TryResolve(print.Isin, print.Venue, out _)
            )
            .Select(print => print.TradeId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (late.Count > 0)
        {
            logger.LogWarning(
                "{Market} intraday {Session}: {Count} corrections of prints read by an earlier poll; reading the session again",
                market.Code,
                day,
                late.Count
            );
            var fetched = batch
                .Where(entry => entry.File.Content != null)
                .ToDictionary(entry => entry.Part.SourceUrl, entry => entry.File.Content);
            var rederived = await RederiveSessionSoFar(
                market,
                source,
                session
                    .Where(part =>
                        read.ContainsKey(part.SourceUrl) || fetched.ContainsKey(part.SourceUrl)
                    )
                    .ToList(),
                part =>
                    fetched.GetValueOrDefault(part.SourceUrl)
                    ?? HeldPart(market, part, read.GetValueOrDefault(part.SourceUrl)),
                map,
                day,
                complete,
                captures,
                cancellationToken
            );
            return new DelayedTradeIntradayResult(
                DelayedTradeIntradayOutcome.Updated,
                day,
                counters.Rows,
                rederived,
                unmatched.Count,
                droppedAsFresh,
                rederived
            );
        }

        var written = await FoldLatestTrades(
            market,
            source,
            batch[^1].File,
            map,
            aggregation,
            day,
            complete,
            captures,
            cancellationToken
        );
        var matchedListings = aggregation.Bars.Count(bar => bar.HasBar);
        logger.LogInformation(
            "{Market} intraday {Session}: read {Parts} new parts through {Through:HH:mm} UTC ({Unread} still unread), {Rows} rows, {Matched} listings updated, {Unmatched} unmatched ISIN/venue keys",
            market.Code,
            day,
            batch.Count,
            through,
            unread.Count - batch.Count,
            counters.Rows,
            written,
            unmatched.Count
        );
        return new DelayedTradeIntradayResult(
            matchedListings == 0
                ? DelayedTradeIntradayOutcome.NothingMatched
                : DelayedTradeIntradayOutcome.Updated,
            day,
            counters.Rows,
            matchedListings,
            unmatched.Count,
            droppedAsFresh,
            written
        );
    }

    private async Task<DelayedTradeSettleResult> SettleParts(
        EquityMarket market,
        IIncrementalDelayedTradeSource source,
        bool rederive,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        var zone = DelayedTradeClock.Zone(market);
        var today = DelayedTradeClock.LocalDate(utcNow, zone);
        var listed = await source.ListParts(market.DelayedTradeLocationCode, cancellationToken);
        var days = listed.Select(part => part.Day).Where(day => day < today).ToList();
        if (days.Count == 0)
        {
            await RecordCapture(
                market,
                ListingFile(source, market, DelayedTradeWindow.PreviousSession, utcNow),
                0,
                null,
                cancellationToken
            );
            return new DelayedTradeSettleResult(
                DelayedTradeSettleOutcome.NoSession,
                null,
                null,
                null
            );
        }
        PruneParts(market, listed);
        var sessionDay = days.Max();
        var parts = listed.Where(part => part.Day == sessionDay).ToList();
        // The parts the intraday poll read are taken from disk; only the rest are fetched.
        var read = await ReadParts(market, sessionDay, cancellationToken);
        var heldCount = 0;
        byte[] Held(DelayedTradePart part)
        {
            var content = HeldPart(market, part, read.GetValueOrDefault(part.SourceUrl));
            if (content != null)
                heldCount++;
            return content;
        }
        if (!rederive)
        {
            using var scope = scopeFactory.CreateScope();
            // A day the venue filed without a trade (a holiday) was read once and held nothing.
            if (
                await scope
                    .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
                    .HasEmptySessionRead(market.Code, sessionDay, cancellationToken)
            )
                return new DelayedTradeSettleResult(
                    DelayedTradeSettleOutcome.NoSession,
                    sessionDay,
                    null,
                    null
                );
            // A marked session is not read again: the sinks are offered it, and only one that does not hold it
            // yet makes the session be read.
            var marker = await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .GetMarker(
                    DelayedTradeDataset.SettledBars,
                    sessionDay,
                    market.Code,
                    cancellationToken
                );
            if (marker != null)
            {
                var spoolPath = SpoolPath(market, sessionDay);
                try
                {
                    var failures = await OfferSession(
                        market,
                        source,
                        null,
                        zone,
                        sessionDay,
                        DelayedTradeSettleOutcome.AlreadyImported,
                        null,
                        null,
                        cancellationToken,
                        token =>
                            source.FetchSession(
                                market.DelayedTradeLocationCode,
                                DelayedTradeWindow.PreviousSession,
                                parts,
                                spoolPath,
                                Held,
                                token
                            )
                    );
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.AlreadyImported,
                        sessionDay,
                        marker,
                        null
                    )
                    {
                        SinkFailures = failures,
                    };
                }
                finally
                {
                    DeleteSpool(spoolPath);
                }
            }
        }

        var path = SpoolPath(market, sessionDay);
        try
        {
            var file = await source.FetchSession(
                market.DelayedTradeLocationCode,
                DelayedTradeWindow.PreviousSession,
                parts,
                path,
                Held,
                cancellationToken
            );
            logger.LogInformation(
                "{Market} settle: read {Parts} parts of {Session} ({Bytes} bytes), {Held} kept from the intraday read and {Fetched} fetched",
                market.Code,
                parts.Count,
                sessionDay,
                file.Bytes,
                heldCount,
                parts.Count - heldCount
            );
            return await SettleFile(
                market,
                source,
                file,
                zone,
                rederive,
                utcNow,
                sessionDay,
                cancellationToken
            );
        }
        finally
        {
            DeleteSpool(path);
        }
    }

    // Folds a batch into the market's readings: a session's first reading takes the batch's bar, a later one
    // keeps its open, widens its range, moves its last print only forward in trade time and adds the volumes.
    // A listing whose prints formed no price yet holds their volume as pending, and its first reading takes it.
    private async Task<int> FoldLatestTrades(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile newestPart,
        DelayedTradeListingMap map,
        DelayedTradeSessionAggregation aggregation,
        DateOnly sessionDate,
        bool complete,
        IReadOnlyCollection<DelayedTradeFileCapture> captures,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LatestDelayedTradeRepository>();
        var pendingRepository =
            scope.ServiceProvider.GetRequiredService<DelayedTradePendingVolumeRepository>();
        var existing = await repository
            .GetByMarket(market.Code)
            .ToDictionaryAsync(row => row.EquityListingId, cancellationToken);
        var pending = await PendingOfSession(
            pendingRepository,
            market,
            sessionDate,
            cancellationToken
        );
        var written = 0;
        foreach (var bar in aggregation.Bars)
        {
            if (
                bar.SessionDate != sessionDate
                || !map.TryResolve(bar.Isin, bar.Venue, out var listing)
            )
                continue;
            existing.TryGetValue(listing.EquityListingId, out var row);
            if (row != null && row.SessionDate > sessionDate)
                continue;
            if (row == null || row.SessionDate < sessionDate)
            {
                pending.TryGetValue(listing.EquityListingId, out var held);
                if (!bar.HasBar)
                {
                    Hold(pendingRepository, pending, held, market, listing, bar, sessionDate);
                    continue;
                }
                if (row == null)
                {
                    row = new LatestDelayedTrade { EquityListingId = listing.EquityListingId };
                    repository.Add(row);
                    existing[listing.EquityListingId] = row;
                }
                SetRow(row, market, source, newestPart, listing, bar, complete);
                if (held != null)
                {
                    row.Volume += held.Volume;
                    row.LitVolume += held.LitVolume;
                    row.PrintCount += held.PrintCount;
                    pendingRepository.Delete(held);
                    pending.Remove(listing.EquityListingId);
                }
                written++;
                continue;
            }
            row.Volume += bar.Volume;
            row.LitVolume += bar.LitVolume;
            row.PrintCount += bar.PrintCount;
            if (bar.HasBar)
            {
                row.SessionHigh = Math.Max(row.SessionHigh, bar.High.Value);
                row.SessionLow = Math.Min(row.SessionLow, bar.Low.Value);
                var last = bar.LastPriceForming;
                if (
                    last.TradedAtUtc > row.LastTradedAtUtc
                    || (
                        last.TradedAtUtc == row.LastTradedAtUtc
                        && last.PublishedAtUtc > row.LastPublishedAtUtc
                    )
                )
                {
                    row.LastPrice = bar.Close.Value;
                    SetLast(row, last);
                }
            }
            row.IsSessionComplete = complete;
            SetEvidence(row, newestPart);
            written++;
        }
        // Once the parts read reach past the closing auction, every reading of the session is its last.
        if (complete)
            foreach (
                var row in existing.Values.Where(row =>
                    row.SessionDate == sessionDate && !row.IsSessionComplete
                )
            )
                row.IsSessionComplete = true;
        scope
            .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
            .AddRange(captures);
        await repository.SaveChanges();
        return written;
    }

    // The market's pending volumes of the session; those of an earlier session are dropped, since that session's
    // volume is settled from its whole parts. The deletions land with the caller's save.
    private static async Task<Dictionary<Guid, DelayedTradePendingVolume>> PendingOfSession(
        DelayedTradePendingVolumeRepository repository,
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        var rows = await repository.GetByMarket(market.Code).ToListAsync(cancellationToken);
        var stale = rows.Where(row => row.SessionDate != sessionDate).ToList();
        if (stale.Count > 0)
            repository.Delete(stale);
        return rows.Where(row => row.SessionDate == sessionDate)
            .ToDictionary(row => row.EquityListingId);
    }

    private static void Hold(
        DelayedTradePendingVolumeRepository repository,
        Dictionary<Guid, DelayedTradePendingVolume> pending,
        DelayedTradePendingVolume held,
        EquityMarket market,
        DelayedTradeListingReference listing,
        DelayedTradeSessionBar bar,
        DateOnly sessionDate
    )
    {
        if (held == null)
        {
            held = new DelayedTradePendingVolume
            {
                EquityListingId = listing.EquityListingId,
                MarketCode = market.Code,
                SessionDate = sessionDate,
            };
            repository.Add(held);
            pending[listing.EquityListingId] = held;
        }
        held.Volume += bar.Volume;
        held.LitVolume += bar.LitVolume;
        held.PrintCount += bar.PrintCount;
        held.UpdatedAt = DateTime.UtcNow;
    }

    private async Task<int> RederiveSessionSoFar(
        EquityMarket market,
        IIncrementalDelayedTradeSource source,
        IReadOnlyList<DelayedTradePart> parts,
        Func<DelayedTradePart, byte[]> held,
        DelayedTradeListingMap map,
        DateOnly day,
        bool complete,
        IReadOnlyCollection<DelayedTradeFileCapture> captures,
        CancellationToken cancellationToken
    )
    {
        var path = SpoolPath(market, day);
        try
        {
            var file = await source.FetchSession(
                market.DelayedTradeLocationCode,
                DelayedTradeWindow.CurrentSession,
                parts,
                path,
                held,
                cancellationToken
            );
            var zone = DelayedTradeClock.Zone(market);
            var ledger = DelayedTradeModificationLedger.Build(
                source.Parse(file, new DelayedTradeParseCounters())
            );
            var prints = source
                .Parse(file, new DelayedTradeParseCounters())
                .Where(print =>
                    ledger.IsEffective(print)
                    && DelayedTradePrintFilter.IsCounted(print)
                    && map.TryResolve(print.Isin, print.Venue, out var listing)
                    && DelayedTradePrintFilter.MatchesQuotation(
                        print,
                        listing.TradingCurrency,
                        listing.QuoteUnitMultiplier
                    )
                );
            var aggregation = DelayedTradeSessionAggregator.Aggregate(
                prints,
                zone,
                options.Value.DetectDuplicateTradeIds
            );
            return await UpsertLatestTrades(
                market,
                source,
                file,
                map,
                aggregation,
                day,
                complete,
                cancellationToken,
                captures,
                holdUnpriced: true
            );
        }
        finally
        {
            DeleteSpool(path);
        }
    }

    // Fetches a batch's parts in order. A part that fails ends the batch at the parts before it, which still
    // land; the failure is thrown only when nothing was read, so a flaky part never stalls the whole poll.
    private async Task<List<PartRead>> FetchBatch(
        EquityMarket market,
        IIncrementalDelayedTradeSource source,
        IReadOnlyList<DelayedTradePart> parts,
        CancellationToken cancellationToken
    )
    {
        var batch = new List<PartRead>();
        foreach (var part in parts)
        {
            DelayedTradeFile file;
            try
            {
                file = await source.FetchPart(
                    market.DelayedTradeLocationCode,
                    part,
                    cancellationToken
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (batch.Count > 0)
            {
                logger.LogWarning(
                    exception,
                    "{Market} intraday: part {Part} failed; the batch ends before it",
                    market.Code,
                    part.Name
                );
                break;
            }
            batch.Add(new PartRead(part, file));
        }
        return batch;
    }

    // The batch's prints in part order, line numbers running on across parts so the last amendment row of a
    // trade is the one read last.
    private static IEnumerable<DelayedTradePrint> BatchPrints(
        IDelayedTradeSource source,
        IReadOnlyList<PartRead> batch,
        DelayedTradeParseCounters counters
    )
    {
        var offset = 0;
        foreach (var entry in batch)
        {
            var partCounters = new DelayedTradeParseCounters();
            var last = 0;
            foreach (var print in source.Parse(entry.File, partCounters))
            {
                last = Math.Max(last, print.LineNumber);
                yield return print with
                {
                    LineNumber = offset + print.LineNumber,
                };
            }
            entry.Rows = partCounters.Rows;
            counters.Rows += partCounters.Rows;
            counters.MalformedRows += partCounters.MalformedRows;
            offset += last + 1;
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadParts(
        EquityMarket market,
        DateOnly day,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
            .GetReadParts(market.Code, day, cancellationToken);
    }

    // The cache only saves requests; failing to keep, read or prune it costs a fetch, never a read.
    private void KeepParts(EquityMarket market, IReadOnlyList<PartRead> batch)
    {
        try
        {
            foreach (var entry in batch.Where(entry => entry.File.Content != null))
                PartCache.Keep(market.Code, entry.Part, entry.File.Content);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market}: the parts read could not be kept on disk",
                market.Code
            );
        }
    }

    private byte[] HeldPart(EquityMarket market, DelayedTradePart part, string sha256)
    {
        try
        {
            return PartCache.Read(market.Code, part, sha256);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market}: kept part {Part} could not be read",
                market.Code,
                part.Name
            );
            return null;
        }
    }

    private void PruneParts(EquityMarket market, IReadOnlyList<DelayedTradePart> listed)
    {
        try
        {
            PartCache.Prune(market.Code, listed.Select(part => part.Day).Distinct());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "{Market}: kept parts could not be pruned", market.Code);
        }
    }

    // The end of the newest minute read so far.
    private static DateTime ThroughUtc(
        IReadOnlyList<DelayedTradePart> session,
        IReadOnlyDictionary<string, string> read,
        IReadOnlyList<PartRead> batch
    ) =>
        session
            .Where(part => read.ContainsKey(part.SourceUrl))
            .Select(part => part.MinuteUtc)
            .Concat(batch.Select(entry => entry.Part.MinuteUtc))
            .Max()
            .AddMinutes(1);

    // Past the closing auction and the prints that follow it at its price, read by publication minute.
    private static bool IsPastClose(
        EquityMarket market,
        TimeZoneInfo zone,
        DateTime throughUtc,
        int marginMinutes
    )
    {
        var local = DelayedTradeClock.Local(throughUtc, zone);
        var (_, auctionEnd) = market.CloseOn(DateOnly.FromDateTime(local));
        return local
            > DateOnly.FromDateTime(local).ToDateTime(auctionEnd).AddMinutes(marginMinutes);
    }

    private static DelayedTradeFileCapture Capture(
        EquityMarket market,
        DelayedTradeFile file,
        int rows,
        DateOnly day
    ) =>
        new()
        {
            SourceKey = file.SourceKey,
            LocationCode = file.LocationCode,
            MarketCode = market.Code,
            Window = file.Window,
            Outcome = file.Outcome,
            SourceUrl = file.SourceUrl.TruncateToFit(500),
            TermsUrl = file.TermsUrl.TruncateToFit(500),
            Sha256 = file.Sha256,
            Bytes = file.Bytes,
            Rows = rows,
            SessionDate = day,
            FetchedAtUtc = file.FetchedAtUtc,
        };

    private static DelayedTradeFile ListingFile(
        IDelayedTradeSource source,
        EquityMarket market,
        DelayedTradeWindow window,
        DateTime utcNow
    ) =>
        new(
            source.SourceKey,
            market.DelayedTradeLocationCode,
            window,
            DelayedTradeFetchOutcome.NoSession,
            $"{source.SourceKey}:{market.DelayedTradeLocationCode}",
            source.Attribution.TermsUrl,
            null,
            0,
            utcNow,
            null
        );

    private static string SpoolPath(EquityMarket market, DateOnly day) =>
        Path.Combine(
            Path.GetTempPath(),
            $"delayed-trades-{market.Code}-{day:yyyyMMdd}-{Guid.NewGuid():N}.spool"
        );

    private void DeleteSpool(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Delayed-trades spool {Path} could not be deleted", path);
        }
    }

    private sealed class PartRead(DelayedTradePart part, DelayedTradeFile file)
    {
        public DelayedTradePart Part { get; } = part;
        public DelayedTradeFile File { get; } = file;
        public int Rows { get; set; }
    }
}
