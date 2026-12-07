using System.Collections.Concurrent;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

public class FilingDiscoveryService : IFilingDiscoveryService
{
    internal const string DailyIndexStateName = "SecFilingDiscovery.DailyIndex";

    // Cross-cycle memos — the service is resolved per scrape cycle, so state
    // that must survive between cycles is static (same pattern as
    // CompanySyncService's blank-website memo). The worker is single-threaded;
    // the concurrent dictionary is for safety, not contention.
    private static DateTime _lastFeedPollAtUtc;
    private static DateTime _lastReleaseSweepAtUtc;
    private static readonly ConcurrentDictionary<string, DateTime> SeenFeedEntries = new();
    private static readonly TimeSpan SeenFeedEntryRetention = TimeSpan.FromHours(12);

    // Feed-flagged filings not yet confirmed by their company's submissions
    // enumeration, keyed "accession|numericCik" — the same two-sided discipline
    // as SeenFeedEntries, because one accession appears once per associated
    // entity and each tracked side needs its own confirmation. The submissions
    // JSON trails acceptance by minutes, so an enumeration run seconds after
    // the feed flag can miss the filing; entries here keep re-dirtying the
    // company until MarkAccessionsEnumerated sees the accession under that CIK,
    // else the filing silently waits ~a day for the daily-index backstop.
    private static readonly ConcurrentDictionary<
        string,
        PendingFeedAccession
    > PendingFeedAccessions = new();

    private static string PendingKey(string accessionNumber, long numericCik) =>
        $"{accessionNumber}|{numericCik}";

    private const int FeedPageSize = 100;

    // EDGAR holds what it accepts after 17:30 ET and releases it at 06:00 ET on the next filing day.
    private static readonly TimeSpan ReleaseTime = TimeSpan.FromHours(6);
    private static readonly TimeSpan HoldCutoff = new(17, 30, 0);
    private static readonly TimeSpan ReleaseSweepWindow = TimeSpan.FromHours(4);
    private static readonly TimeSpan ReleaseSweepInterval = TimeSpan.FromMinutes(10);

    private static readonly TimeZoneInfo EasternTimeZone = ResolveEasternTimeZone();

    private readonly ISecEdgarClient _secEdgarClient;
    private readonly BackfillStateRepository _backfillStateRepository;
    private readonly DocumentScraperOptions _options;
    private readonly ILogger<FilingDiscoveryService> _logger;
    private readonly IReadOnlyList<IRecentFilingSink> _recentFilingSinks;
    private readonly TimeProvider _clock;

    public FilingDiscoveryService(
        ISecEdgarClient secEdgarClient,
        BackfillStateRepository backfillStateRepository,
        IOptions<DocumentScraperOptions> options,
        ILogger<FilingDiscoveryService> logger,
        IEnumerable<IRecentFilingSink> recentFilingSinks = null,
        TimeProvider clock = null
    )
    {
        _clock = clock ?? TimeProvider.System;
        _secEdgarClient = secEdgarClient;
        _backfillStateRepository = backfillStateRepository;
        _options = options.Value;
        _logger = logger;
        _recentFilingSinks = [.. recentFilingSinks ?? []];
    }

    public Task<List<EquityIssuer>> DiscoverCompaniesWithNewFilings(
        IReadOnlyList<EquityIssuer> trackedCompanies,
        CancellationToken cancellationToken = default
    ) => Discover(trackedCompanies, includeDailyIndex: true, cancellationToken);

    /// <inheritdoc />
    public Task<List<EquityIssuer>> DiscoverCompaniesFromRecentFeed(
        IReadOnlyList<EquityIssuer> trackedCompanies,
        CancellationToken cancellationToken = default
    ) => Discover(trackedCompanies, includeDailyIndex: false, cancellationToken);

    private async Task<List<EquityIssuer>> Discover(
        IReadOnlyList<EquityIssuer> trackedCompanies,
        bool includeDailyIndex,
        CancellationToken cancellationToken
    )
    {
        var cikToCompany = BuildCikMap(trackedCompanies);
        var syncedForms = BuildSyncedFormSet();
        var dirty = new Dictionary<Guid, EquityIssuer>();

        // Captured before the collectors run so entries seeded during this
        // pass's feed poll can never look retry-due in this same pass, even
        // when a slow multi-page poll makes the pass span minutes.
        var utcNow = _clock.GetUtcNow().UtcDateTime;

        await CollectFromRecentFeed(cikToCompany, syncedForms, dirty, cancellationToken);
        if (includeDailyIndex)
            await CollectFromDailyIndex(cikToCompany, syncedForms, dirty, cancellationToken);
        ReflagPendingAccessions(cikToCompany, dirty, utcNow);

        return [.. dirty.Values];
    }

    /// <inheritdoc />
    public bool HasPendingFeedAccessions => !PendingFeedAccessions.IsEmpty;

    /// <inheritdoc />
    public void MarkAccessionsEnumerated(
        IReadOnlyCollection<(string AccessionNumber, string Cik)> enumeratedFilings
    )
    {
        if (enumeratedFilings == null || enumeratedFilings.Count == 0)
            return;
        if (PendingFeedAccessions.IsEmpty)
            return;

        foreach (var (accessionNumber, cik) in enumeratedFilings)
        {
            if (string.IsNullOrEmpty(accessionNumber) || !long.TryParse(cik, out var numericCik))
                continue;

            if (
                !PendingFeedAccessions.TryRemove(
                    PendingKey(accessionNumber, numericCik),
                    out var pending
                )
            )
                continue;

            if (pending.RetryLogged)
            {
                _logger.LogInformation(
                    "Feed-flagged filing {AccessionNumber} appeared in CIK {Cik}'s submissions enumeration {Minutes:F1} minutes after its feed flag",
                    accessionNumber,
                    numericCik,
                    (_clock.GetUtcNow().UtcDateTime - pending.FirstSeenAtUtc).TotalMinutes
                );
            }
        }
    }

    /// <summary>
    /// Keeps companies with unconfirmed feed-flagged filings dirty so they are
    /// re-enumerated until the submissions JSON catches up. Without this, a
    /// company enumerated inside the JSON's lag window is stamped as synced,
    /// its feed entry stays "seen" for 12h, and the filing silently waits for
    /// the next-morning daily index — exactly the after-the-bell earnings 8-Ks
    /// the realtime layer exists for. Retries are rate-limited per accession
    /// and give up after the configured expiry (the daily index still owns
    /// recovery past that).
    /// </summary>
    private void ReflagPendingAccessions(
        Dictionary<long, EquityIssuer> cikToCompany,
        Dictionary<Guid, EquityIssuer> dirty,
        DateTime utcNow
    )
    {
        if (PendingFeedAccessions.IsEmpty)
            return;

        var due = new List<(string Key, PendingFeedAccession Pending, EquityIssuer Company)>();

        foreach (var (key, pending) in PendingFeedAccessions)
        {
            var expired =
                utcNow - pending.FirstSeenAtUtc
                > TimeSpan.FromMinutes(_options.FeedPendingExpiryMinutes);
            if (expired || pending.RetryCount >= _options.FeedPendingMaxRetries)
            {
                PendingFeedAccessions.TryRemove(key, out _);
                _logger.LogWarning(
                    "Feed-flagged filing {PendingKey} never appeared in the submissions enumeration ({Reason}: {Retries} retries over {Minutes:F0} minutes) — abandoning the realtime retry; the daily index will backstop it",
                    key,
                    expired ? "expired" : "retries exhausted",
                    pending.RetryCount,
                    (utcNow - pending.FirstSeenAtUtc).TotalMinutes
                );
                continue;
            }

            // The filer left the tracked universe mid-retry (delisted or
            // dropped by company sync) — nothing to re-enumerate.
            if (!cikToCompany.TryGetValue(pending.Cik, out EquityIssuer company))
            {
                PendingFeedAccessions.TryRemove(key, out _);
                continue;
            }

            if (
                utcNow - pending.LastRetriedAtUtc
                < TimeSpan.FromSeconds(_options.FeedPendingRetrySeconds)
            )
                continue;

            due.Add((key, pending, company));
        }

        // Oldest first under a per-cycle cap: a submissions-JSON stall must not
        // turn every recently flagged filer into one simultaneous
        // re-enumeration storm against an already-degraded EDGAR.
        foreach (
            var (key, pending, company) in due.OrderBy(d => d.Pending.FirstSeenAtUtc)
                .Take(_options.MaxPendingReflagsPerCycle)
        )
        {
            pending.LastRetriedAtUtc = utcNow;
            pending.RetryCount++;
            dirty[company.Id] = company;

            // Expected-path event (the JSON routinely lags acceptance), so
            // Information — the warnings-only file sink stays reserved for the
            // abandonment above.
            if (!pending.RetryLogged)
            {
                pending.RetryLogged = true;
                _logger.LogInformation(
                    "Filing {PendingKey} for {Ticker} was feed-flagged {Minutes:F0} minutes ago but is not yet enumerable in the submissions JSON — keeping the company flagged for re-enumeration",
                    key,
                    company.Presentation?.Listing?.Ticker,
                    (utcNow - pending.FirstSeenAtUtc).TotalMinutes
                );
            }
            else
            {
                _logger.LogDebug(
                    "Re-flagging {Ticker} for pending feed accession {PendingKey}",
                    company.Presentation?.Listing?.Ticker,
                    key
                );
            }
        }
    }

    /// <summary>
    /// Polls the "Latest Filings" ATOM feed when the poll interval has elapsed
    /// and marks tracked filers dirty. Pages until it overlaps entries already
    /// seen by a previous poll (or the page cap), so a burst bigger than one
    /// page is still swept. A failed poll is only logged: the daily index and
    /// the reconciliation sweep guarantee eventual pickup.
    /// </summary>
    private async Task CollectFromRecentFeed(
        Dictionary<long, EquityIssuer> cikToCompany,
        HashSet<string> syncedForms,
        Dictionary<Guid, EquityIssuer> dirty,
        CancellationToken cancellationToken
    )
    {
        var fresh = new List<EdgarRecentFilingEntry>();
        await PollRecentFeed(cikToCompany, syncedForms, dirty, fresh, cancellationToken);
        await OfferToSinks(fresh, cancellationToken);
    }

    // A sink sees each entry once, on the poll that first reads it, whatever its form or filer.
    // A failing sink only loses those entries' early notice: its own lane's index sweep backstops.
    private async Task OfferToSinks(
        List<EdgarRecentFilingEntry> fresh,
        CancellationToken cancellationToken
    )
    {
        if (fresh.Count == 0)
            return;
        foreach (var sink in _recentFilingSinks)
        {
            try
            {
                await sink.Offer(fresh, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Latest-filings sink {Sink} failed on {Count} entries",
                    sink.GetType().Name,
                    fresh.Count
                );
            }
        }
    }

    private async Task PollRecentFeed(
        Dictionary<long, EquityIssuer> cikToCompany,
        HashSet<string> syncedForms,
        Dictionary<Guid, EquityIssuer> dirty,
        List<EdgarRecentFilingEntry> fresh,
        CancellationToken cancellationToken
    )
    {
        var utcNow = _clock.GetUtcNow().UtcDateTime;
        if (utcNow - _lastFeedPollAtUtc < TimeSpan.FromSeconds(_options.RecentFeedPollSeconds))
            return;
        _lastFeedPollAtUtc = utcNow;

        // The 06:00 ET release lists the held filings by acceptance time among the evening entries an earlier poll
        // read, so the overlap stop ended the walk on its first page and a released 8-K waited hours for a restart's
        // full walk (2026-11-27). After a release the walk goes on to the previous filing day's 17:30 ET.
        var release = LatestReleaseUtc(utcNow);
        var releaseSweep =
            utcNow - release < ReleaseSweepWindow
            && (
                _lastReleaseSweepAtUtc < release
                || utcNow - _lastReleaseSweepAtUtc >= ReleaseSweepInterval
            );
        var releaseDay = TimeZoneInfo.ConvertTimeFromUtc(release, EasternTimeZone).Date;
        DateTimeOffset? holdFloor = null;
        var reachedHoldFloor = false;
        var sawAnyKnownEntry = false;

        PruneSeenFeedEntries(utcNow);

        // EDGAR lists some filings twice under one filer (a fund's 485 filings), so an entry this
        // poll already read is a repeat, never the overlap with an earlier poll: counting it as
        // overlap ended the walk on its page, and after a restart every later page went unread.
        var readThisPoll = new HashSet<string>();

        for (var page = 0; page < _options.RecentFeedMaxPages; page++)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            List<EdgarRecentFilingEntry> entries;
            try
            {
                entries = await _secEdgarClient.GetRecentFilings(
                    page * FeedPageSize,
                    FeedPageSize,
                    cancellationToken
                );
            }
            // Best-effort layer: any fetch/parse failure (HTTP error, timeout —
            // which surfaces as TaskCanceledException, not HttpRequestException —
            // transport IO, malformed XML) must not abort the cycle and discard
            // the dirty set; only a genuine shutdown propagates.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Latest-filings feed poll failed on page {Page}; the daily index and reconciliation sweep will backstop",
                    page
                );
                return;
            }

            var sawKnownEntry = false;
            foreach (var entry in entries)
            {
                // The newest evening entry of an earlier weekday dates the filing day whose evening was released.
                // Entries the release day holds before 06:00 (the 00:15 ET effectiveness notices) are no filing day's
                // evening, and nor is any other entry outside one: EDGAR accepts the odd filing while it is closed, and
                // a floor dated by one (a Saturday morning's, 2026-11-28) ended Monday's sweep on its first page, above
                // the 8-Ks held since Friday evening.
                if (
                    releaseSweep
                    && entry.Updated is { } accepted
                    && TimeZoneInfo.ConvertTime(accepted, EasternTimeZone).Date < releaseDay
                )
                {
                    if (holdFloor == null && IsHeldEvening(accepted))
                        holdFloor = HoldFloorOf(accepted);
                    if (holdFloor is { } floor)
                        reachedHoldFloor |= accepted < floor;
                }

                // The same accession appears once per associated entity (filer,
                // subject, reporting owner), each with its own CIK — key on both
                // so a page boundary can't hide the tracked side of a filing.
                var seenKey = $"{entry.AccessionNumber}|{entry.Cik}";
                var firstReadThisPoll = readThisPoll.Add(seenKey);
                if (!SeenFeedEntries.TryAdd(seenKey, utcNow))
                {
                    if (firstReadThisPoll)
                        sawKnownEntry = true;
                    continue;
                }
                fresh.Add(entry);

                if (!syncedForms.Contains(entry.FormType))
                    continue;

                if (
                    !long.TryParse(entry.Cik, out var numericCik)
                    || !cikToCompany.TryGetValue(numericCik, out EquityIssuer company)
                    || !Syncs(entry.FormType, company)
                )
                    continue;

                dirty[company.Id] = company;

                // Track the accession until the company's enumeration confirms
                // it under this CIK — the submissions JSON may not list it yet
                // (see ReflagPendingAccessions). LastRetriedAtUtc starts now:
                // the company is already dirty this cycle, so the first re-flag
                // waits a full retry interval.
                if (!string.IsNullOrEmpty(entry.AccessionNumber))
                {
                    PendingFeedAccessions.TryAdd(
                        PendingKey(entry.AccessionNumber, numericCik),
                        new PendingFeedAccession
                        {
                            Cik = numericCik,
                            FirstSeenAtUtc = utcNow,
                            LastRetriedAtUtc = utcNow,
                        }
                    );
                }
            }

            // Overlap with the previous poll (or a short page) means the window
            // between polls is fully covered — stop paging.
            // Past the floor nothing was held, and its entries may be older than the seen-entry memo, so a sweep that
            // has met read entries stops there; one that has met none (after a restart) walks on as any first poll.
            sawAnyKnownEntry |= sawKnownEntry;
            var covered = releaseSweep ? reachedHoldFloor && sawAnyKnownEntry : sawKnownEntry;
            if (covered || entries.Count < FeedPageSize)
            {
                if (releaseSweep)
                    EndReleaseSweep(utcNow, page + 1, holdFloor, fresh.Count);
                return;
            }
        }

        if (releaseSweep)
            EndReleaseSweep(utcNow, _options.RecentFeedMaxPages, holdFloor, fresh.Count);
        _logger.LogWarning(
            "Latest-filings feed poll exhausted {Pages} pages without overlapping the previous poll — a burst may have scrolled entries out; the daily index will catch them",
            _options.RecentFeedMaxPages
        );
    }

    /// <summary>
    /// Walks the immutable per-day master indexes from the persisted watermark
    /// through the latest final day, marking tracked filers dirty. The
    /// watermark only advances past a day whose index was fetched and parsed,
    /// so throttles and outages hold it back and the gap is re-swept next
    /// cycle — never silently skipped. Cold start pins the watermark to the
    /// latest final day instead of replaying history: the reconciliation sweep
    /// owns historical coverage.
    /// </summary>
    private async Task CollectFromDailyIndex(
        Dictionary<long, EquityIssuer> cikToCompany,
        HashSet<string> syncedForms,
        Dictionary<Guid, EquityIssuer> dirty,
        CancellationToken cancellationToken
    )
    {
        var latestFinalDay = LatestFinalIndexDay(_clock.GetUtcNow().UtcDateTime);
        var state = await _backfillStateRepository.GetByName(DailyIndexStateName);

        if (state?.Floor == null)
        {
            if (state == null)
            {
                state = new BackfillState { Name = DailyIndexStateName };
                _backfillStateRepository.Add(state);
            }
            state.Floor = ToUtcDate(latestFinalDay);
            await _backfillStateRepository.SaveChanges();
            _logger.LogInformation(
                "Daily-index discovery watermark initialized at {Day:yyyy-MM-dd}",
                latestFinalDay
            );
            return;
        }

        var floor = DateOnly.FromDateTime(state.Floor.Value);
        var formPrefixes = syncedForms.ToList();
        var processedDays = 0;

        for (
            var day = floor.AddDays(1);
            day <= latestFinalDay && processedDays < _options.DailyIndexMaxDaysPerCycle;
            day = day.AddDays(1)
        )
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            List<EdgarDailyIndexEntry> entries;
            try
            {
                entries = await _secEdgarClient.GetDailyIndexForForms(
                    day,
                    formPrefixes,
                    cancellationToken
                );
            }
            // NEVER advance past a day that failed to fetch — that would
            // silently drop its filings until the reconciliation sweep. Broad
            // by design (timeouts surface as TaskCanceledException, transport
            // failures as IOException) with a guard so a genuine shutdown still
            // propagates; the watermark held below makes the failure safe.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Daily index fetch failed for {Day:yyyy-MM-dd}; holding discovery watermark at {Floor:yyyy-MM-dd}",
                    day,
                    floor
                );
                break;
            }

            foreach (var entry in entries)
            {
                // The client filter is prefix-based (so "4" also returns 424B2
                // rows); re-check with an exact match before dirtying a company.
                if (!syncedForms.Contains(entry.FormType))
                    continue;

                if (
                    TryResolveCompany(cikToCompany, entry.Cik, out EquityIssuer company)
                    && Syncs(entry.FormType, company)
                )
                    dirty[company.Id] = company;
            }

            state.Floor = ToUtcDate(day);
            floor = day;
            processedDays++;
        }

        if (processedDays > 0)
        {
            await _backfillStateRepository.SaveChanges();
            _logger.LogInformation(
                "Daily-index discovery advanced watermark to {Floor:yyyy-MM-dd} ({Days} day(s) processed, {Dirty} companies flagged so far)",
                floor,
                processedDays,
                dirty.Count
            );
        }
    }

    /// <summary>
    /// The most recent day whose master index is final. The index for day D
    /// keeps growing until EDGAR's evening batch completes, so D only becomes
    /// eligible from 06:00 Eastern on D+1 — processing it earlier would advance
    /// the watermark past filings that hadn't been written to the index yet.
    /// </summary>
    internal static DateOnly LatestFinalIndexDay(DateTime utcNow)
    {
        var easternNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, EasternTimeZone);
        var previousDay = DateOnly.FromDateTime(easternNow).AddDays(-1);
        return easternNow.Hour >= 6 ? previousDay : previousDay.AddDays(-1);
    }

    /// <summary>
    /// Maps every tracked CIK — primary and subsidiary — to its company,
    /// keyed numerically because EDGAR surfaces CIKs both zero-padded
    /// ("0000320193") and bare ("320193").
    /// </summary>
    internal static Dictionary<long, EquityIssuer> BuildCikMap(
        IReadOnlyList<EquityIssuer> trackedCompanies
    )
    {
        var map = new Dictionary<long, EquityIssuer>();
        foreach (EquityIssuer company in trackedCompanies)
        {
            if (long.TryParse(company.Cik, out var primaryCik))
                map.TryAdd(primaryCik, company);

            foreach (var secondaryCik in company.SecondaryCiks ?? [])
            {
                if (long.TryParse(secondaryCik, out var cik))
                    map.TryAdd(cik, company);
            }
        }

        return map;
    }

    private HashSet<string> BuildSyncedFormSet()
    {
        var forms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var documentType in _options.DocumentTypesToSync)
        {
            var secForm = SecForms.Find(documentType);
            if (secForm != null)
                forms.Add(secForm.EdgarForm);
        }

        return forms;
    }

    // The scraper skips a form the company is not followed for (SecForm.SyncsFor); flagging one would
    // only re-dirty the company until the pending accession expires.
    private static bool Syncs(string edgarForm, EquityIssuer company) =>
        SecForms.ForEdgarForm(edgarForm)?.SyncsFor(company) != false;

    private static bool TryResolveCompany(
        Dictionary<long, EquityIssuer> cikToCompany,
        string cik,
        out EquityIssuer company
    )
    {
        company = null;
        return long.TryParse(cik, out var numericCik)
            && cikToCompany.TryGetValue(numericCik, out company);
    }

    // BackfillState.Floor is a timestamptz; Npgsql rejects non-UTC kinds.
    private static DateTime ToUtcDate(DateOnly day) =>
        day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private static void PruneSeenFeedEntries(DateTime utcNow)
    {
        foreach (var entry in SeenFeedEntries)
        {
            if (utcNow - entry.Value > SeenFeedEntryRetention)
                SeenFeedEntries.TryRemove(entry.Key, out _);
        }
    }

    private void EndReleaseSweep(DateTime utcNow, int pages, DateTimeOffset? holdFloor, int fresh)
    {
        StampReleaseSweep(utcNow);
        _logger.LogInformation(
            "Latest-filings release sweep read {Pages} pages back to {HoldFloor:u} and found {Fresh} new entries",
            pages,
            holdFloor,
            fresh
        );
    }

    private static void StampReleaseSweep(DateTime utcNow) => _lastReleaseSweepAtUtc = utcNow;

    // The latest 06:00 ET at or before the instant, in UTC.
    private static DateTime LatestReleaseUtc(DateTime utcNow)
    {
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(utcNow, EasternTimeZone);
        var day = eastern.TimeOfDay >= ReleaseTime ? eastern.Date : eastern.Date.AddDays(-1);
        return TimeZoneInfo.ConvertTimeToUtc(day + ReleaseTime, EasternTimeZone);
    }

    // EDGAR holds what it accepts from 17:30 ET on a weekday; it is closed at weekends.
    private static bool IsHeldEvening(DateTimeOffset accepted)
    {
        var eastern = TimeZoneInfo.ConvertTime(accepted, EasternTimeZone);
        return eastern.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && eastern.TimeOfDay >= HoldCutoff;
    }

    // 17:30 ET on the Eastern day of the acceptance.
    private static DateTimeOffset HoldFloorOf(DateTimeOffset accepted)
    {
        var day = TimeZoneInfo.ConvertTime(accepted, EasternTimeZone).Date;
        return TimeZoneInfo.ConvertTimeToUtc(day + HoldCutoff, EasternTimeZone);
    }

    private static TimeZoneInfo ResolveEasternTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    // Test seam: the memos are static (they must outlive the per-cycle service),
    // so suites reset them to stay order-independent.
    internal static void ResetCrossCycleStateForTests()
    {
        _lastFeedPollAtUtc = default;
        _lastReleaseSweepAtUtc = default;
        SeenFeedEntries.Clear();
        PendingFeedAccessions.Clear();
    }
}
