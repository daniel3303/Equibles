using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Listings;
using Equibles.DelayedTrades.BusinessLogic.Prints;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

// One market, one fetch: the current session feeds LatestDelayedTrade, the previous session feeds the price store.
// A fetch may bring companion files (DelayedTradeFile.Companions), whose prints are the same session's; one that
// cannot be read leaves the session partial (DelayedTradeImportService.Members.cs), never failed.
// A venue that publishes each session as many parts is read part by part (DelayedTradeImportService.Parts.cs).
// Every other settled session's file is kept until the session sinks took it (DelayedTradeImportService.Deliveries.cs).
[Service]
public partial class DelayedTradeImportService(
    IServiceScopeFactory scopeFactory,
    DelayedTradeBarWriter barWriter,
    IOptions<DelayedTradeScraperOptions> options,
    ILogger<DelayedTradeImportService> logger
)
{
    internal DelayedTradeSessionFileStore SessionStore =>
        new(options.Value.PartCacheDirectory ?? DelayedTradeSessionFileStore.DefaultRoot);

    public async Task<DelayedTradeIntradayResult> PollIntraday(
        EquityMarket market,
        IDelayedTradeSource source,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        if (source is IIncrementalDelayedTradeSource incremental)
            return await PollIntradayParts(market, incremental, utcNow, cancellationToken);
        var zone = DelayedTradeClock.Zone(market);
        var fetched = await source.Fetch(
            market.DelayedTradeLocationCode,
            DelayedTradeWindow.CurrentSession,
            cancellationToken
        );
        if (fetched.Outcome != DelayedTradeFetchOutcome.Served)
        {
            await RecordCapture(market, fetched, 0, null, cancellationToken);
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

        var members = SessionMembers.Read(source, fetched, zone);
        var file = members.File;
        var counters = new DelayedTradeParseCounters();
        var rows = new List<int>();
        var lastPrints = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var ledger = DelayedTradeModificationLedger.Build(
            ReadMembers(source, file, counters, rows)
                .Select(read =>
                {
                    if (
                        !lastPrints.TryGetValue(read.File.SourceUrl, out var last)
                        || last < read.Print.PublishedAtUtc
                    )
                        lastPrints[read.File.SourceUrl] = read.Print.PublishedAtUtc;
                    return read.Print;
                })
        );
        var map = await LoadListings(market, cancellationToken);
        var delay = TimeSpan.FromMinutes(Math.Max(0, options.Value.PublicationDelayMinutes));
        var droppedAsFresh = 0;
        var unmatched = new HashSet<(string, string)>();
        var printedBy = new Dictionary<(string, string), DelayedTradeFile>();
        var firstFileKeys = new HashSet<(string, string)>();
        // The second pass streams into the aggregator, so a million-print file is never held as a list;
        // the counters it fills are complete once Aggregate returns.
        IEnumerable<DelayedTradePrint> Matched()
        {
            foreach (
                var (member, print) in ReadMembers(source, file, new DelayedTradeParseCounters())
            )
            {
                if (!ledger.IsEffective(print) || !DelayedTradePrintFilter.IsCounted(print))
                    continue;
                if (!DelayedTradePrintFilter.IsDelayed(print, file.FetchedAtUtc, delay))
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
                if (ReferenceEquals(member, file))
                    firstFileKeys.Add((print.Isin, print.Venue));
                else
                    printedBy[(print.Isin, print.Venue)] = member;
                yield return print;
            }
        }
        var aggregation = DelayedTradeSessionAggregator.Aggregate(
            Matched(),
            zone,
            options.Value.DetectDuplicateTradeIds
        );
        var sessionDate = SessionDateOf(aggregation, firstFileKeys);
        await members.Resolve(
            sessionDate,
            (companion, day) => ServedForSession(market, companion, day, cancellationToken)
        );
        var local = DelayedTradeClock.Local(utcNow, zone);
        // Complete once the closing auction's own prints have aged past the delay the poll enforces.
        var complete =
            sessionDate != null
            && (
                sessionDate < DateOnly.FromDateTime(local)
                || TimeOnly.FromDateTime(local)
                    > DelayedTradeSchedule.CompletionTime(market, options.Value)
            );
        var matchedListings = aggregation.Bars.Count(bar => bar.HasBar);
        // Kept before anything is saved: the file alone can still settle a session whose readings or ledger rows were lost.
        var keptClosingSnapshot =
            complete
            && members.File.Outcome == DelayedTradeFetchOutcome.Served
            && matchedListings > 0
            && KeepClosingSession(
                market,
                sessionDate.Value,
                members.File,
                members.IsWhole,
                members.UncoveredCount,
                lastPrints
            );
        // A partial read withdraws only readings a file it read could have printed: a companion it went without
        // still holds its lines' prints of the session.
        var written = await UpsertLatestTrades(
            market,
            source,
            file,
            map,
            aggregation,
            sessionDate,
            complete,
            cancellationToken,
            fileOf: bar => printedBy.GetValueOrDefault((bar.Isin, bar.Venue), file),
            withdrawFrom: members.IsWhole ? null : members.Covering
        );
        await RecordCapture(
            market,
            members.File,
            rows,
            members.CaptureSessions(sessionDate),
            cancellationToken
        );
        LogUnread(market, sessionDate, members);
        IReadOnlyList<DateOnly> expiredClosingSessions =
            complete && matchedListings > 0
                ? ExpiredClosingSessions(market, DateOnly.FromDateTime(local))
                : [];
        logger.LogInformation(
            "{Market} intraday: {Rows} rows, {Matched} listings updated, {Unmatched} unmatched ISIN/venue keys, {Fresh} prints younger than the delay",
            market.Code,
            counters.Rows,
            written,
            unmatched.Count,
            droppedAsFresh
        );
        return new DelayedTradeIntradayResult(
            matchedListings == 0
                ? DelayedTradeIntradayOutcome.NothingMatched
                : DelayedTradeIntradayOutcome.Updated,
            sessionDate,
            counters.Rows,
            matchedListings,
            unmatched.Count,
            droppedAsFresh,
            written
        )
        {
            UnreadFiles = members.Unread,
            IsSessionComplete = complete,
            KeptClosingSnapshot = keptClosingSnapshot,
            ExpiredClosingSessions = expiredClosingSessions,
        };
    }

    public async Task<DelayedTradeSettleResult> SettleSession(
        EquityMarket market,
        IDelayedTradeSource source,
        bool rederive,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        if (source is IIncrementalDelayedTradeSource incremental)
            return await SettleParts(market, incremental, rederive, utcNow, cancellationToken);
        var zone = DelayedTradeClock.Zone(market);
        var fetched = await source.Fetch(
            market.DelayedTradeLocationCode,
            DelayedTradeWindow.PreviousSession,
            cancellationToken
        );
        if (fetched.Outcome != DelayedTradeFetchOutcome.Served)
        {
            await RecordCapture(market, fetched, 0, null, cancellationToken);
            return new DelayedTradeSettleResult(
                DelayedTradeSettleOutcome.NoSession,
                null,
                null,
                null
            );
        }

        SessionMembers members = null;
        if (!rederive)
        {
            // The venue still serves the files the latest marker was derived from: nothing new to parse,
            // unless a previous-session file is superseding a marker written from another URL (such as a
            // closing-session fallback) whose bytes hash identically.
            var latest = await LatestMarker(market, cancellationToken);
            var authoritativeUpgrade =
                latest != null
                && fetched.Window == DelayedTradeWindow.PreviousSession
                && !string.Equals(latest.SourceUrl, fetched.SourceUrl, StringComparison.Ordinal);
            if (
                latest != null
                && latest.FileSha256 == fetched.SessionSha256
                && !authoritativeUpgrade
            )
            {
                if (latest.UnreadFileCount == 0)
                {
                    await RecordCapture(
                        market,
                        fetched,
                        await RowsOfFiles(market, fetched, cancellationToken),
                        latest.PartitionDate,
                        cancellationToken
                    );
                    var unchangedFailures = await DeliverSession(
                        market,
                        source,
                        fetched,
                        zone,
                        latest,
                        DelayedTradeSettleOutcome.AlreadyImported,
                        null,
                        null,
                        cancellationToken
                    );
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.AlreadyImported,
                        latest.PartitionDate,
                        latest,
                        null
                    )
                    {
                        SinkFailures = unchangedFailures,
                    };
                }
                // Settled without a companion, from these same files: only the companions are read again, to learn
                // whether one now reads whole (one that failed and now answers missing, never served for the session:
                // nothing of it traded). A partial session was offered when it was derived, so nothing is offered.
                members = SessionMembers.Read(source, fetched, zone);
                await members.Resolve(
                    latest.PartitionDate,
                    (companion, day) => ServedForSession(market, companion, day, cancellationToken)
                );
                if (!members.IsWhole)
                {
                    await RecordCapture(
                        market,
                        members.File,
                        await RowsOfFiles(market, members.File, cancellationToken),
                        members.CaptureSessions(latest.PartitionDate),
                        cancellationToken
                    );
                    LogUnread(market, latest.PartitionDate, members);
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.AlreadyImported,
                        latest.PartitionDate,
                        latest,
                        null
                    )
                    {
                        UnreadFiles = members.Unread,
                    };
                }
                rederive = true;
            }
        }

        members ??= SessionMembers.Read(source, fetched, zone);
        return await SettleFile(
            market,
            source,
            members,
            zone,
            rederive,
            utcNow,
            null,
            cancellationToken
        );
    }

    // Settles due owed sessions oldest-first from kept closing files on disk. Existing markers are never
    // overwritten, every served member's SHA-256 and resolved session date are verified before any bar write,
    // and disk replay never fabricates new capture rows.
    public async Task<IReadOnlyList<DelayedTradeFallbackEntry>> SettleKeptSessions(
        EquityMarket market,
        IDelayedTradeSource source,
        IReadOnlyCollection<DateOnly> owedDueSessions,
        DateTime utcNow,
        CancellationToken cancellationToken
    )
    {
        if (
            source is IIncrementalDelayedTradeSource
            || owedDueSessions == null
            || owedDueSessions.Count == 0
        )
            return [];
        var zone = DelayedTradeClock.Zone(market);
        var entries = new List<DelayedTradeFallbackEntry>();
        foreach (var day in owedDueSessions.Distinct().OrderBy(date => date))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                DelayedTradeImportPartition existing;
                using (var scope = scopeFactory.CreateScope())
                {
                    existing = await scope
                        .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                        .GetMarker(
                            DelayedTradeDataset.SettledBars,
                            day,
                            market.Code,
                            cancellationToken
                        );
                }
                if (existing != null)
                {
                    entries.Add(
                        new DelayedTradeFallbackEntry(
                            day,
                            new DelayedTradeSettleResult(
                                DelayedTradeSettleOutcome.AlreadyImported,
                                day,
                                existing,
                                null
                            ),
                            KeptFileMissing: false
                        )
                    );
                    continue;
                }
                // A read that fails is this day's error, retried like any other; only an absent or invalid snapshot is
                // a missing one, as a missing one ends in a gap (SkippedSessionService).
                var kept = SessionStore.Read(market.Code, day);
                if (kept == null)
                {
                    entries.Add(new DelayedTradeFallbackEntry(day, null, KeptFileMissing: true));
                    continue;
                }
                var members = SessionMembers.Read(source, kept.File, zone);
                var result = await SettleFile(
                    market,
                    source,
                    members,
                    zone,
                    rederive: false,
                    utcNow,
                    emptyDay: null,
                    cancellationToken,
                    restateReadings: false,
                    recordCapture: false,
                    expectedSessionDate: day
                );
                entries.Add(new DelayedTradeFallbackEntry(day, result, KeptFileMissing: false));
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                logger.LogError(
                    exception,
                    "{Market} fallback delayed-trades settle failed for {Session}",
                    market.Code,
                    day
                );
                entries.Add(
                    new DelayedTradeFallbackEntry(
                        day,
                        null,
                        KeptFileMissing: false,
                        Error: exception
                    )
                );
            }
        }
        return entries;
    }

    // The kept closing sessions past retention. They are pruned only once each is accounted for, so a report that fails
    // still finds them after a restart.
    public IReadOnlyList<DateOnly> ExpiredClosingSessions(
        EquityMarket market,
        DateOnly localToday
    ) => PastRetention(market, localToday, SessionStore.Expired);

    public IReadOnlyList<DateOnly> PruneClosingSessions(EquityMarket market, DateOnly localToday) =>
        PastRetention(market, localToday, SessionStore.Prune);

    private IReadOnlyList<DateOnly> PastRetention(
        EquityMarket market,
        DateOnly localToday,
        Func<string, DateOnly, IReadOnlyList<DateOnly>> read
    )
    {
        var retentionDays = Math.Max(1, options.Value.ClosingSessionRetentionDays);
        var oldestKept = localToday.AddDays(-retentionDays);
        try
        {
            return read(market.Code, oldestKept);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market}: kept closing sessions could not be pruned",
                market.Code
            );
            return [];
        }
    }

    private bool KeepClosingSession(
        EquityMarket market,
        DateOnly sessionDate,
        DelayedTradeFile file,
        bool isWhole,
        int unreadCount,
        IReadOnlyDictionary<string, DateTime> lastPrints
    )
    {
        try
        {
            return SessionStore.Keep(
                market.Code,
                sessionDate,
                file,
                isWhole,
                unreadCount,
                lastPrints
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market} {Session}: closing session could not be kept on disk",
                market.Code,
                sessionDate
            );
            return false;
        }
    }

    // Derives a served session file into the price store and marks it. emptyDay is the session a source that
    // names its sessions says the file holds: a file of that day with no row at all is a session the venue
    // filed without trading (a holiday), not a broken map. restateReadings also replaces the session's readings
    // with the whole session's, for a venue whose intraday read never sees all of it.
    private Task<DelayedTradeSettleResult> SettleFile(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        TimeZoneInfo zone,
        bool rederive,
        DateTime utcNow,
        DateOnly? emptyDay,
        CancellationToken cancellationToken,
        bool restateReadings = false
    ) =>
        SettleFile(
            market,
            source,
            SessionMembers.Read(source, file, zone),
            zone,
            rederive,
            utcNow,
            emptyDay,
            cancellationToken,
            restateReadings
        );

    // A session settled without a companion is marked with the count it went without (UnreadFileCount), so a
    // later settle derives it again, and never withdraws a reading or deletes what that companion printed.
    private async Task<DelayedTradeSettleResult> SettleFile(
        EquityMarket market,
        IDelayedTradeSource source,
        SessionMembers members,
        TimeZoneInfo zone,
        bool rederive,
        DateTime utcNow,
        DateOnly? emptyDay,
        CancellationToken cancellationToken,
        bool restateReadings = false,
        bool recordCapture = true,
        DateOnly? expectedSessionDate = null
    )
    {
        var file = members.File;
        var counters = new DelayedTradeParseCounters();
        var rows = new List<int>();
        var ledger = DelayedTradeModificationLedger.Build(
            ReadSession(source, file, counters, rows)
        );
        if (counters.Rows == 0 && emptyDay != null)
        {
            if (recordCapture)
                await RecordCapture(market, file, 0, emptyDay, cancellationToken);
            return new DelayedTradeSettleResult(
                DelayedTradeSettleOutcome.NoSession,
                emptyDay,
                null,
                null
            );
        }
        var map = await LoadListings(market, cancellationToken);
        var partition = new DelayedTradeImportPartition
        {
            Dataset = DelayedTradeDataset.SettledBars,
            ScopeKey = market.Code,
            SourceUrl = file.SourceUrl,
            TermsUrl = file.TermsUrl,
            FileSha256 = file.SessionSha256,
            FileBytes = file.SessionBytes,
            CancelledCount = ledger.CancelledCount,
            AmendedCount = ledger.AmendedCount,
        };
        var unmatched = new HashSet<(string, string)>();
        var ambiguous = new HashSet<(string, string)>();
        var mismatched = new HashSet<(string, string)>();
        var isins = new HashSet<string>(StringComparer.Ordinal);
        var firstFileKeys = new HashSet<(string, string)>();
        // Streams into the aggregator like the intraday pass; the sets and counters are complete once it returns.
        IEnumerable<DelayedTradePrint> Matched()
        {
            foreach (
                var (member, print) in ReadMembers(source, file, new DelayedTradeParseCounters())
            )
            {
                if (!ledger.IsEffective(print) || !DelayedTradePrintFilter.IsCounted(print))
                    continue;
                isins.Add(print.Isin);
                if (!map.TryResolve(print.Isin, print.Venue, out var listing))
                {
                    if (map.IsAmbiguous(print.Isin, print.Venue))
                        ambiguous.Add((print.Isin, print.Venue));
                    else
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
                {
                    partition.CurrencyMismatchCount++;
                    mismatched.Add((print.Isin, print.Venue));
                    continue;
                }
                if (ReferenceEquals(member, file))
                    firstFileKeys.Add((print.Isin, print.Venue));
                yield return print;
            }
        }
        var aggregation = DelayedTradeSessionAggregator.Aggregate(
            Matched(),
            zone,
            options.Value.DetectDuplicateTradeIds
        );
        partition.PrintCount = aggregation.PrintCount;
        partition.LitPrintCount = aggregation.LitPrintCount;
        partition.DarkPrintCount = aggregation.DarkPrintCount;
        partition.DuplicateCount = aggregation.DuplicateCount;
        partition.IsinCount = isins.Count;
        partition.UnmatchedCount = unmatched.Count;
        partition.AmbiguousCount = ambiguous.Count;

        var sessionDate = SessionDateOf(aggregation, firstFileKeys);
        await members.Resolve(
            sessionDate,
            (companion, day) => ServedForSession(market, companion, day, cancellationToken)
        );
        file = members.File;
        var unread = members.Unread;
        partition.UnreadFileCount = members.UncoveredCount;
        if (recordCapture)
            await RecordCapture(
                market,
                file,
                rows,
                members.CaptureSessions(sessionDate),
                cancellationToken
            );
        LogUnread(market, sessionDate, members);
        if (sessionDate == null)
        {
            // A file that matches no verified listing is a broken map or an empty market, never a settled session.
            logger.LogError(
                "{Market} settle: {Rows} rows and no print matched a verified listing; the session stays unmarked",
                market.Code,
                counters.Rows
            );
            return new DelayedTradeSettleResult(
                DelayedTradeSettleOutcome.Refused,
                null,
                partition,
                "no print matched a verified listing"
            )
            {
                UnreadFiles = unread,
            };
        }
        if (expectedSessionDate != null && sessionDate != expectedSessionDate)
        {
            logger.LogWarning(
                "{Market} fallback settle {Expected}: kept closing file resolved to {Actual}; refusing fallback",
                market.Code,
                expectedSessionDate,
                sessionDate
            );
            return new DelayedTradeSettleResult(
                DelayedTradeSettleOutcome.Refused,
                sessionDate,
                partition,
                $"kept closing file resolved to {sessionDate:yyyy-MM-dd}, expected {expectedSessionDate:yyyy-MM-dd}"
            )
            {
                UnreadFiles = unread,
            };
        }
        partition.PartitionDate = sessionDate.Value;
        if (restateReadings)
            await UpsertLatestTrades(
                market,
                source,
                file,
                map,
                aggregation,
                sessionDate,
                complete: true,
                cancellationToken,
                withdrawFrom: members.IsWhole ? null : members.Covering
            );

        DelayedTradeImportPartition marker;
        DelayedTradeSettleOutcome settled;
        DelayedTradeSinkFailure keepFailure = null;
        var offerAlreadyImported = false;
        // Serialize marker check -> bar writes -> MarkImported per (market, sessionDate) across overlapping
        // workers so a fallback settle can never write bars over an authoritative settle that commits in between.
        await using (
            var settleLock = await AcquireSessionSettleLock(
                market.Code,
                sessionDate.Value,
                cancellationToken
            )
        )
        {
            DelayedTradeImportPartition existing;
            using (var scope = scopeFactory.CreateScope())
            {
                existing = await scope
                    .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                    .GetMarker(
                        DelayedTradeDataset.SettledBars,
                        sessionDate.Value,
                        market.Code,
                        cancellationToken
                    );
            }
            // A current-session fallback never overwrites any existing marker or writes bars over it.
            if (existing != null && file.Window == DelayedTradeWindow.CurrentSession)
                return new DelayedTradeSettleResult(
                    DelayedTradeSettleOutcome.AlreadyImported,
                    sessionDate,
                    existing,
                    null
                );

            var authoritativeUpgrade =
                existing != null
                && file.Window == DelayedTradeWindow.PreviousSession
                && !string.Equals(existing.SourceUrl, file.SourceUrl, StringComparison.Ordinal);

            // A session marked without a companion is derived again whatever the pass, so the lines it went without are
            // settled once their file reads. A previous-session file also supersedes a marker from another URL
            // (such as a closing-session fallback) even when the bytes hash identically.
            if (
                existing != null
                && !rederive
                && !authoritativeUpgrade
                && existing.UnreadFileCount == 0
            )
            {
                marker = existing;
                settled = DelayedTradeSettleOutcome.AlreadyImported;
                offerAlreadyImported = true;
            }
            else
            {
                var localToday = DelayedTradeClock.LocalDate(utcNow, zone);
                var currencyToken = market.Currency;
                var provisional = await ProvisionalBars(
                    market,
                    sessionDate.Value,
                    cancellationToken
                );
                var provisionalSettle = new ProvisionalBarSettle(
                    market.Code,
                    provisional.Select(ProvisionalBarRecord.PriceId).ToHashSet()
                );
                var failures = 0;
                var unchanged = 0;
                var kept = 0;
                foreach (var bar in aggregation.Bars)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bar.SessionDate != sessionDate)
                    {
                        partition.OutOfSessionCount += bar.PrintCount;
                        continue;
                    }
                    if (!bar.HasBar)
                    {
                        partition.BarsSkippedInvalid++;
                        continue;
                    }
                    if (!map.TryResolve(bar.Isin, bar.Venue, out var listing))
                        continue;
                    partition.MatchedCount++;
                    try
                    {
                        var token = bar.LastPriceForming?.Currency ?? currencyToken;
                        var outcome = await barWriter.Write(
                            listing,
                            bar,
                            token,
                            localToday,
                            cancellationToken,
                            provisionalSettle
                        );
                        if (outcome == DelayedTradeBarOutcome.Unchanged)
                            unchanged++;
                        else if (outcome == DelayedTradeBarOutcome.KeptFeedBar)
                            kept++;
                        else
                            Count(partition, outcome);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        failures++;
                        logger.LogWarning(
                            exception,
                            "{Market} settle: bar write failed for {Isin} on {Venue} {Date}",
                            market.Code,
                            bar.Isin,
                            bar.Venue,
                            bar.SessionDate
                        );
                    }
                }

                if (partition.MatchedCount == 0)
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.Refused,
                        sessionDate,
                        partition,
                        "no bar matched a verified listing"
                    )
                    {
                        UnreadFiles = unread,
                    };
                if (failures > 0)
                {
                    logger.LogWarning(
                        "{Market} settle {Date}: {Failures} bar writes failed; the session stays retryable",
                        market.Code,
                        sessionDate,
                        failures
                    );
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.Refused,
                        sessionDate,
                        partition,
                        $"{failures} bar writes failed"
                    )
                    {
                        UnreadFiles = unread,
                    };
                }

                // The session marker makes the next ordinary pass skip the file. Leave it unwritten while any matched bar is owed.
                var settledBars =
                    partition.BarsInserted
                    + partition.BarsOverwroteFeedBar
                    + partition.BarsRederived
                    + unchanged
                    + kept;
                if (settledBars < partition.MatchedCount)
                {
                    var progress =
                        settledBars == 0
                            ? "no bar landed"
                            : $"{settledBars} of {partition.MatchedCount} matched bars settled";
                    var refusal =
                        $"{progress}: {partition.BarsUnsettled} unsettled, {partition.BarsSkippedIdentity} identity skips, {partition.BarsSkippedBasis} basis skips, {partition.BarsSkippedInvalid} invalid, {kept} kept feed bars";
                    logger.LogWarning(
                        "{Market} settle {Date}: {Refusal}; the session stays unmarked",
                        market.Code,
                        sessionDate,
                        refusal
                    );
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.Refused,
                        sessionDate,
                        partition,
                        refusal
                    )
                    {
                        UnreadFiles = unread,
                    };
                }

                // A line the file prints but could not be matched, or a row that could not be read, is not an absent line.
                var provesAbsence =
                    file.Window == DelayedTradeWindow.PreviousSession
                    && counters.MalformedRows == 0
                    && members.ProvesAbsence(sessionDate.Value);
                var priced = aggregation
                    .Bars.Where(bar => bar.HasBar && bar.SessionDate == sessionDate)
                    .Select(bar => (bar.Isin, bar.Venue))
                    .ToList();
                var pricedListings = priced
                    .Select(line =>
                        map.TryResolve(line.Isin, line.Venue, out var listing)
                            ? listing.EquityListingId
                            : Guid.Empty
                    )
                    .ToHashSet();
                var printed = priced
                    .Concat(unmatched)
                    .Concat(ambiguous)
                    .Concat(mismatched)
                    .Select(line => VenuePriceSource.Key(line.Item2, line.Item1))
                    .ToHashSet(StringComparer.Ordinal);
                var unresolved = await ResolveProvisionalBars(
                    market,
                    sessionDate.Value,
                    price =>
                        pricedListings.Contains(price.EquityListingId)
                            ? ProvisionalBarVerdict.Priced
                        : provesAbsence && !printed.Contains(price.SourceTicker)
                            ? ProvisionalBarVerdict.Absent
                        : ProvisionalBarVerdict.Unproven,
                    cancellationToken
                );
                if (unresolved > 0)
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.Refused,
                        sessionDate,
                        partition,
                        $"{unresolved} provisional daily bars could not be checked"
                    )
                    {
                        UnreadFiles = unread,
                    };

                keepFailure = KeepForSinks(
                    market,
                    sessionDate.Value,
                    file,
                    partition.UnreadFileCount,
                    existing
                );
                var allowOverwrite = file.Window != DelayedTradeWindow.CurrentSession;
                var (writtenMarker, existed) = await MarkImported(
                    partition,
                    allowOverwrite,
                    cancellationToken
                );
                if (existed && !allowOverwrite)
                    return new DelayedTradeSettleResult(
                        DelayedTradeSettleOutcome.AlreadyImported,
                        sessionDate,
                        writtenMarker,
                        null
                    );
                marker = writtenMarker;
                logger.LogInformation(
                    "{Market} settle {Date}: {Prints} prints, {Matched} listings, {Inserted} inserted, {Overwrote} filled feed rows, {Kept} kept feed bars, {Rederived} re-derived, {Basis} basis skips, {Unmatched} unmatched keys",
                    market.Code,
                    sessionDate,
                    partition.PrintCount,
                    partition.MatchedCount,
                    partition.BarsInserted,
                    partition.BarsOverwroteFeedBar,
                    kept,
                    partition.BarsRederived,
                    partition.BarsSkippedBasis,
                    partition.UnmatchedCount
                );
                settled =
                    existing == null
                        ? DelayedTradeSettleOutcome.Imported
                        : DelayedTradeSettleOutcome.Rederived;
            }
        }

        var sinkFailures =
            file.Content == null
                ? await OfferSession(
                    market,
                    source,
                    file,
                    zone,
                    sessionDate.Value,
                    settled,
                    ledger,
                    map,
                    cancellationToken,
                    whole: members.IsWhole
                )
                : await DeliverSession(
                    market,
                    source,
                    file,
                    zone,
                    marker,
                    settled,
                    ledger,
                    map,
                    cancellationToken
                );
        return new DelayedTradeSettleResult(settled, sessionDate, marker, null)
        {
            SinkFailures = keepFailure == null ? sinkFailures : [.. sinkFailures, keepFailure],
            UnreadFiles = offerAlreadyImported ? [] : unread,
        };
    }

    private async Task<List<DelayedTradeImportPartition>> ProvisionalBars(
        EquityMarket market,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
            .GetByMarketItems(DelayedTradeDataset.ProvisionalBar, market.Code)
            .AsNoTracking()
            .Where(record => record.PartitionDate == sessionDate)
            .ToListAsync(cancellationToken);
    }

    // Judges every bar of the session that was inserted provisionally, one an earlier file confirmed included, and returns
    // how many failed: the session then stays unmarked, so the next settle checks them again.
    private async Task<int> ResolveProvisionalBars(
        EquityMarket market,
        DateOnly sessionDate,
        Func<EquityDailyStockPrice, ProvisionalBarVerdict> judge,
        CancellationToken cancellationToken
    )
    {
        var failures = 0;
        var records = await ProvisionalBars(market, sessionDate, cancellationToken);
        foreach (var record in records)
        {
            try
            {
                await barWriter.ResolveProvisional(record, judge, cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                failures++;
                logger.LogWarning(
                    exception,
                    "{Market} settle {Date}: provisional daily bar {Record} could not be checked",
                    market.Code,
                    sessionDate,
                    record.ScopeKey
                );
            }
        }
        return failures;
    }

    private async Task<IAsyncDisposable> AcquireSessionSettleLock(
        string marketCode,
        DateOnly sessionDate,
        CancellationToken cancellationToken
    )
    {
        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            return await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
                .AcquireSessionSettleLock(marketCode, sessionDate, scope, cancellationToken);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    // Offers a settled session to every registered sink and returns the ones that threw. The marker is
    // already written, so nothing here may fail the settle: a sink that fails, or cannot even be built,
    // costs only its own output, and the settle is not repeated for it. taken names the sinks left out
    // (DelayedTradeDeliveryStore.SinkKey), and every sink that accepts is added to it.
    private async Task<IReadOnlyList<DelayedTradeSinkFailure>> OfferSession(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        TimeZoneInfo zone,
        DateOnly sessionDate,
        DelayedTradeSettleOutcome outcome,
        DelayedTradeModificationLedger ledger,
        DelayedTradeListingMap map,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<DelayedTradeFile>> fetchFile = null,
        bool whole = true,
        ISet<string> taken = null
    )
    {
        var failures = new List<DelayedTradeSinkFailure>();
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sinks = scope.ServiceProvider.GetServices<IDelayedTradeSessionSink>().ToList();
            if (sinks.Count == 0)
                return failures;
            // A pass that found the session already marked parsed nothing; the ledger and the listings
            // are built only when a sink asks for the prints, and a session read from parts is read only then.
            var session = new DelayedTradeSettledSession(
                market,
                sessionDate,
                zone,
                outcome,
                async token =>
                {
                    file ??= await fetchFile(token);
                    ledger ??= DelayedTradeModificationLedger.Build(
                        ReadSession(source, file, new DelayedTradeParseCounters())
                    );
                    map ??= await LoadListings(market, token);
                    return SessionPrints(source, file, ledger, map, zone, sessionDate);
                }
            )
            {
                IsWhole = whole,
            };
            foreach (var sink in sinks)
            {
                var key = DelayedTradeDeliveryStore.SinkKey(sink);
                if (taken?.Contains(key) == true)
                    continue;
                try
                {
                    await sink.Accept(session, cancellationToken);
                    taken?.Add(key);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "{Market} settle {Date}: session sink {Sink} failed; the settled bars stand",
                        market.Code,
                        sessionDate,
                        sink.GetType().Name
                    );
                    failures.Add(new DelayedTradeSinkFailure(sink.GetType().Name, exception));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Building the sinks or closing their scope failed, so no single sink can be named.
            logger.LogError(
                exception,
                "{Market} settle {Date}: the session sinks could not be offered the session; the settled bars stand",
                market.Code,
                sessionDate
            );
            failures.Add(new DelayedTradeSinkFailure(nameof(IDelayedTradeSessionSink), exception));
        }
        return failures;
    }

    // The session's prints by the rules its daily bars count them with, in the aggregator's own order and
    // with no counter touched: a sink may read them any number of times. A listing whose prints form no
    // price gets no daily bar and is read here all the same.
    private IEnumerable<DelayedTradeSessionPrint> SessionPrints(
        IDelayedTradeSource source,
        DelayedTradeFile file,
        DelayedTradeModificationLedger ledger,
        DelayedTradeListingMap map,
        TimeZoneInfo zone,
        DateOnly sessionDate
    )
    {
        var seen = options.Value.DetectDuplicateTradeIds
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;
        foreach (var print in ReadSession(source, file, new DelayedTradeParseCounters()))
        {
            if (!ledger.IsEffective(print) || !DelayedTradePrintFilter.IsCounted(print))
                continue;
            if (!map.TryResolve(print.Isin, print.Venue, out var listing))
                continue;
            if (
                !DelayedTradePrintFilter.MatchesQuotation(
                    print,
                    listing.TradingCurrency,
                    listing.QuoteUnitMultiplier
                )
            )
                continue;
            if (seen != null && !string.IsNullOrEmpty(print.TradeId) && !seen.Add(print.TradeId))
                continue;
            if (DelayedTradeSessionAggregator.SessionDate(print.TradedAtUtc, zone) != sessionDate)
                continue;
            yield return new DelayedTradeSessionPrint(listing, print);
        }
    }

    private void LogUnread(EquityMarket market, DateOnly? sessionDate, SessionMembers members)
    {
        foreach (var unread in members.Unread)
            logger.LogWarning(
                unread.Failure,
                "{Market} {Session}: {File} was not read; its lines keep what they hold until it reads",
                market.Code,
                sessionDate,
                unread.SourceUrl
            );
    }

    public async Task<int> PruneCaptures(DateTime utcNow, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        return await captures.PruneBefore(
            utcNow.AddDays(-Math.Max(1, options.Value.CaptureRetentionDays)),
            cancellationToken
        );
    }

    // The session a file describes is the date most of its counted prints fall on in the market's zone. With
    // companions only the first file's lines vote: the venue flips its files at different moments, and a companion
    // still holding the last session must never date the first file's prints to it.
    internal static DateOnly? SessionDateOf(
        DelayedTradeSessionAggregation aggregation,
        IReadOnlySet<(string Isin, string Venue)> firstFileKeys = null
    ) =>
        aggregation
            .Bars.Where(bar =>
                bar.HasBar
                && (firstFileKeys == null || firstFileKeys.Contains((bar.Isin, bar.Venue)))
            )
            .GroupBy(bar => bar.SessionDate)
            .OrderByDescending(group => group.Sum(bar => bar.PrintCount))
            .ThenByDescending(group => group.Key)
            .Select(group => (DateOnly?)group.Key)
            .FirstOrDefault();

    internal static void Count(
        DelayedTradeImportPartition partition,
        DelayedTradeBarOutcome outcome
    )
    {
        switch (outcome)
        {
            case DelayedTradeBarOutcome.Inserted:
                partition.BarsInserted++;
                break;
            case DelayedTradeBarOutcome.OverwroteFeedBar:
                partition.BarsOverwroteFeedBar++;
                break;
            case DelayedTradeBarOutcome.Rederived:
                partition.BarsRederived++;
                break;
            case DelayedTradeBarOutcome.SkippedBasis:
                partition.BarsSkippedBasis++;
                break;
            case DelayedTradeBarOutcome.SkippedInvalid:
                partition.BarsSkippedInvalid++;
                break;
            case DelayedTradeBarOutcome.SkippedIdentity:
                partition.BarsSkippedIdentity++;
                break;
            case DelayedTradeBarOutcome.Unsettled:
                partition.BarsUnsettled++;
                break;
        }
    }

    private async Task<DelayedTradeImportPartition> LatestMarker(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>()
            .GetLatestMarker(DelayedTradeDataset.SettledBars, market.Code, cancellationToken);
    }

    // The row counts of files already parsed once, one per member, so the ledger never records a served file as empty.
    private async Task<IReadOnlyList<int>> RowsOfFiles(
        EquityMarket market,
        DelayedTradeFile file,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        var rows = new List<int>();
        foreach (var member in file.Members())
            rows.Add(
                member.Sha256 == null
                    ? 0
                    : await captures.GetRowsOfFile(market.Code, member.Sha256, cancellationToken)
                        ?? 0
            );
        return rows;
    }

    // A session's prints: the file's own, then each companion's.
    private static IEnumerable<DelayedTradePrint> ReadSession(
        IDelayedTradeSource source,
        DelayedTradeFile file,
        DelayedTradeParseCounters counters,
        List<int> rows = null
    ) => ReadMembers(source, file, counters, rows).Select(read => read.Print);

    // A session's prints with the member file each came from. counters takes the totals and rows, when given, each
    // member's row count in member order, both once that member has streamed whole.
    private static IEnumerable<(DelayedTradeFile File, DelayedTradePrint Print)> ReadMembers(
        IDelayedTradeSource source,
        DelayedTradeFile file,
        DelayedTradeParseCounters counters,
        List<int> rows = null
    )
    {
        foreach (var member in file.Members())
        {
            var own = new DelayedTradeParseCounters();
            foreach (var print in source.Parse(member, own))
                yield return (member, print);
            counters.Rows += own.Rows;
            counters.MalformedRows += own.MalformedRows;
            rows?.Add(own.Rows);
        }
    }

    private async Task<DelayedTradeListingMap> LoadListings(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<LatestDelayedTradeRepository>();
        var listings = await repository
            .GetVerifiedListings(market.MarketIdentifierCodes)
            .ToListAsync(cancellationToken);
        return DelayedTradeListingMap.Build(listings);
    }

    // Replaces the market's rows of the session with a whole-session aggregation. A row of the session the
    // aggregation no longer prices lost its every price-forming print to a cancellation or an amendment, so it
    // goes: a cancelled trade never stands as the last price. Captures land in the same save, so a part's read
    // and the rows it moved are committed together; a venue read part by part also restates its pending volumes.
    private async Task<int> UpsertLatestTrades(
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        DelayedTradeListingMap map,
        DelayedTradeSessionAggregation aggregation,
        DateOnly? sessionDate,
        bool complete,
        CancellationToken cancellationToken,
        IReadOnlyCollection<DelayedTradeFileCapture> captures = null,
        bool holdUnpriced = false,
        Func<DelayedTradeSessionBar, DelayedTradeFile> fileOf = null,
        IReadOnlySet<string> withdrawFrom = null
    )
    {
        if (sessionDate == null)
            return 0;
        using var scope = scopeFactory.CreateScope();
        var captureRepository =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        await using var transaction =
            captures == null
                ? null
                : await captureRepository.LockPartReads(market.Code, cancellationToken);
        if (
            captures != null
            && await IsReadElsewhere(
                captureRepository,
                market,
                sessionDate.Value,
                captures,
                cancellationToken
            )
        )
            return 0;
        var repository = scope.ServiceProvider.GetRequiredService<LatestDelayedTradeRepository>();
        var existing = await repository
            .GetByMarket(market.Code)
            .ToDictionaryAsync(row => row.EquityListingId, cancellationToken);
        var pendingRepository = holdUnpriced
            ? scope.ServiceProvider.GetRequiredService<DelayedTradePendingVolumeRepository>()
            : null;
        var pending =
            pendingRepository == null
                ? []
                : await pendingRepository
                    .GetByMarket(market.Code)
                    .ToDictionaryAsync(row => row.EquityListingId, cancellationToken);
        var held = new HashSet<Guid>();
        var priced = new HashSet<Guid>();
        var written = 0;
        foreach (var bar in aggregation.Bars)
        {
            if (
                bar.SessionDate != sessionDate
                || !map.TryResolve(bar.Isin, bar.Venue, out var listing)
            )
                continue;
            if (!bar.HasBar)
            {
                if (pendingRepository != null && bar.PrintCount > 0)
                {
                    HoldWhole(pendingRepository, pending, market, listing, bar);
                    held.Add(listing.EquityListingId);
                }
                continue;
            }
            priced.Add(listing.EquityListingId);
            if (!existing.TryGetValue(listing.EquityListingId, out var row))
            {
                row = new LatestDelayedTrade { EquityListingId = listing.EquityListingId };
                repository.Add(row);
            }
            else if (row.SessionDate > bar.SessionDate)
                continue;
            // A reading's evidence is the member file that printed it.
            SetRow(row, market, source, fileOf?.Invoke(bar) ?? file, listing, bar, complete);
            written++;
        }
        var withdrawn = existing
            .Values.Where(row =>
                row.SessionDate == sessionDate
                && !priced.Contains(row.EquityListingId)
                && (withdrawFrom == null || withdrawFrom.Contains(row.SourceUrl))
            )
            .ToList();
        if (withdrawn.Count > 0)
        {
            repository.Delete(withdrawn);
            logger.LogWarning(
                "{Market} {Session}: {Count} listings lost every price-forming print to a correction; their readings are withdrawn",
                market.Code,
                sessionDate,
                withdrawn.Count
            );
        }
        // A pending volume the whole-session aggregation no longer holds was taken by a reading or corrected away.
        var released = pending.Values.Where(row => !held.Contains(row.EquityListingId)).ToList();
        if (pendingRepository != null && released.Count > 0)
            pendingRepository.Delete(released);
        if (captures != null)
            captureRepository.AddRange(captures);
        await repository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return written;
    }

    private static void HoldWhole(
        DelayedTradePendingVolumeRepository repository,
        Dictionary<Guid, DelayedTradePendingVolume> pending,
        EquityMarket market,
        DelayedTradeListingReference listing,
        DelayedTradeSessionBar bar
    )
    {
        if (!pending.TryGetValue(listing.EquityListingId, out var row))
        {
            row = new DelayedTradePendingVolume { EquityListingId = listing.EquityListingId };
            repository.Add(row);
            pending[listing.EquityListingId] = row;
        }
        row.MarketCode = market.Code;
        row.SessionDate = bar.SessionDate;
        row.Volume = bar.Volume;
        row.LitVolume = bar.LitVolume;
        row.PrintCount = bar.PrintCount;
        row.UpdatedAt = DateTime.UtcNow;
    }

    // The whole reading of one listing from one session bar.
    private static void SetRow(
        LatestDelayedTrade row,
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeFile file,
        DelayedTradeListingReference listing,
        DelayedTradeSessionBar bar,
        bool complete
    )
    {
        row.Isin = bar.Isin;
        row.Mic = bar.Venue;
        row.Currency = listing.TradingCurrency;
        row.SourceKey = source.SourceKey;
        row.MarketCode = market.Code;
        row.SessionDate = bar.SessionDate;
        row.LastPrice = bar.Close.Value;
        SetLast(row, bar.LastPriceForming);
        row.SessionOpen = bar.Open.Value;
        row.SessionHigh = bar.High.Value;
        row.SessionLow = bar.Low.Value;
        row.Volume = bar.Volume;
        row.LitVolume = bar.LitVolume;
        row.PrintCount = bar.PrintCount;
        row.IsSessionComplete = complete;
        SetEvidence(row, file);
    }

    private static void SetLast(LatestDelayedTrade row, DelayedTradePrint last)
    {
        row.LastQuantity = Math.Round(last.Quantity, 4, MidpointRounding.AwayFromZero);
        row.LastTradedAtUtc = last.TradedAtUtc;
        row.LastPublishedAtUtc = last.PublishedAtUtc;
        row.LastTradeId = last.TradeId.TruncateToFit(64);
    }

    private static void SetEvidence(LatestDelayedTrade row, DelayedTradeFile file)
    {
        row.SourceUrl = file.SourceUrl.TruncateToFit(500);
        row.TermsUrl = file.TermsUrl.TruncateToFit(500);
        row.FileSha256 = file.Sha256;
        row.CapturedAtUtc = file.FetchedAtUtc;
        row.UpdatedAt = DateTime.UtcNow;
    }

    private async Task<(DelayedTradeImportPartition Marker, bool AlreadyExisted)> MarkImported(
        DelayedTradeImportPartition partition,
        bool allowOverwrite,
        CancellationToken cancellationToken
    )
    {
        using var scope = scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();
        var marker = await repository.GetMarker(
            partition.Dataset,
            partition.PartitionDate,
            partition.ScopeKey,
            cancellationToken
        );
        if (marker == null)
        {
            marker = partition;
            marker.ImportedAt = DateTime.UtcNow;
            repository.Add(marker);
            await repository.SaveChanges();
            return (marker, false);
        }
        if (!allowOverwrite)
            return (marker, true);
        repository.Update(marker);
        Copy(partition, marker);
        marker.ImportedAt = DateTime.UtcNow;
        marker.RederivedCount++;
        await repository.SaveChanges();
        return (marker, true);
    }

    private static void Copy(DelayedTradeImportPartition from, DelayedTradeImportPartition to)
    {
        to.SourceUrl = from.SourceUrl;
        to.TermsUrl = from.TermsUrl;
        to.FileSha256 = from.FileSha256;
        to.FileBytes = from.FileBytes;
        to.PrintCount = from.PrintCount;
        to.LitPrintCount = from.LitPrintCount;
        to.DarkPrintCount = from.DarkPrintCount;
        to.CancelledCount = from.CancelledCount;
        to.AmendedCount = from.AmendedCount;
        to.DuplicateCount = from.DuplicateCount;
        to.OutOfSessionCount = from.OutOfSessionCount;
        to.IsinCount = from.IsinCount;
        to.MatchedCount = from.MatchedCount;
        to.UnmatchedCount = from.UnmatchedCount;
        to.AmbiguousCount = from.AmbiguousCount;
        to.CurrencyMismatchCount = from.CurrencyMismatchCount;
        to.BarsInserted = from.BarsInserted;
        to.BarsOverwroteFeedBar = from.BarsOverwroteFeedBar;
        to.BarsRederived = from.BarsRederived;
        to.BarsSkippedBasis = from.BarsSkippedBasis;
        to.BarsSkippedInvalid = from.BarsSkippedInvalid;
        to.BarsSkippedIdentity = from.BarsSkippedIdentity;
        to.BarsUnsettled = from.BarsUnsettled;
        to.UnreadFileCount = from.UnreadFileCount;
    }

    private Task RecordCapture(
        EquityMarket market,
        DelayedTradeFile file,
        int rows,
        DateOnly? sessionDate,
        CancellationToken cancellationToken
    ) => RecordCapture(market, file, [rows], [sessionDate], cancellationToken);

    private Task RecordCapture(
        EquityMarket market,
        DelayedTradeFile file,
        IReadOnlyList<int> rows,
        DateOnly? sessionDate,
        CancellationToken cancellationToken
    ) => RecordCapture(market, file, rows, [sessionDate], cancellationToken);

    // One ledger row per member file, each with its own rows and the session it holds (SessionMembers.CaptureSessions);
    // a companion the venue did not serve held no session.
    private async Task RecordCapture(
        EquityMarket market,
        DelayedTradeFile file,
        IReadOnlyList<int> rows,
        IReadOnlyList<DateOnly?> sessionDates,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var scope = scopeFactory.CreateScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        var index = 0;
        foreach (var member in file.Members())
        {
            captures.Add(
                new DelayedTradeFileCapture
                {
                    SourceKey = member.SourceKey,
                    LocationCode = member.LocationCode,
                    MarketCode = market.Code,
                    Window = member.Window,
                    Outcome = member.Outcome,
                    SourceUrl = member.SourceUrl.TruncateToFit(500),
                    TermsUrl = member.TermsUrl.TruncateToFit(500),
                    Sha256 = member.Sha256,
                    Bytes = member.Bytes,
                    Rows = index < rows.Count ? rows[index] : 0,
                    SessionDate =
                        index < sessionDates.Count ? sessionDates[index]
                        : member.Outcome == DelayedTradeFetchOutcome.Served ? sessionDates[0]
                        : null,
                    FetchedAtUtc = member.FetchedAtUtc,
                }
            );
            index++;
        }
        await captures.SaveChanges();
    }
}
