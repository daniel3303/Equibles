using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Fred.HostedService.Services;

/// <summary>
/// Imports the US release calendar: links each stored series to its parent
/// release (/fred/series/release) and keeps the scheduled and realized
/// publication dates of every tracked release. It is the only writer of those
/// dates, and merges what the agencies, FRED and the budget office publish
/// before it stores, since FRED alone lists no date of the next year until late.
/// Runs after the observation import in the same scraper cycle.
/// </summary>
[Service]
public class FredReleaseCalendarImportService : IImporter
{
    // Any run of this many days holds a Saturday and the Sunday after it.
    private const int DaysHoldingAWeekend = 8;

    private static readonly DateOnly HistoryBackfillStart = new(2020, 1, 1);

    // Every backfilled release prints at least monthly, so a stored date this close to the floor
    // means its history is already in.
    private const int HistoryCoveredWithinMonths = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FredReleaseCalendarImportService> _logger;
    private readonly IFredClient _fredClient;
    private readonly UsReleaseScheduleReader _usSchedules;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;
    private readonly DateOnly _historyFloor;

    public FredReleaseCalendarImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<FredReleaseCalendarImportService> logger,
        IFredClient fredClient,
        UsReleaseScheduleReader usSchedules,
        ErrorReporter errorReporter,
        TimeProvider timeProvider = null,
        IOptions<FredScraperOptions> scraperOptions = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _fredClient = fredClient;
        _usSchedules = usSchedules;
        _errorReporter = errorReporter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _historyFloor =
            scraperOptions?.Value.HistoryStart is { } configured
            && DateOnly.FromDateTime(configured) > HistoryBackfillStart
                ? DateOnly.FromDateTime(configured)
                : HistoryBackfillStart;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        try
        {
            await LinkSeriesToReleases(cancellationToken);
            var (carriedForward, gdpCalendar) = await ImportReleaseDates(cancellationToken);
            await BackfillHistoricalReleaseDates(carriedForward, gdpCalendar, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FredUnavailableException ex)
        {
            // The worker's consecutive-failure streak owns reporting and backoff for an outage.
            _logger.LogWarning(
                "FRED unavailable while importing the release calendar ({Reason}); aborting this cycle",
                ex.Message
            );
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch the FRED release calendar, skipping cycle");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error importing the FRED release calendar");
            await _errorReporter.Report(
                ErrorSource.FredScraper,
                "FredReleaseCalendarImport.Import",
                ex
            );
        }
    }

    private async Task LinkSeriesToReleases(CancellationToken cancellationToken)
    {
        List<FredSeries> unlinkedSeries;
        using (var scope = _scopeFactory.CreateScope())
        {
            var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
            // The calendar covers US releases: a series from another publisher has no FRED release
            // to ask for (FRED would refuse its id and end the cycle), and a Canadian series on FRED
            // belongs to an OECD or BIS release, not the US calendar.
            unlinkedSeries = await seriesRepo
                .GetAll()
                .Where(s =>
                    s.FredReleaseId == null
                    && s.Source == IndicatorSource.Fred
                    && s.CountryCode == "US"
                )
                .ToListAsync(cancellationToken);
        }

        foreach (var series in unlinkedSeries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var record = await _fredClient.GetSeriesRelease(series.SeriesId);
            if (record == null)
            {
                _logger.LogWarning(
                    "FRED series {SeriesId} has no release in the API, skipping link",
                    series.SeriesId
                );
                continue;
            }

            using var scope = _scopeFactory.CreateScope();
            var releaseRepo = scope.ServiceProvider.GetRequiredService<FredReleaseRepository>();
            var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();

            var release = await releaseRepo
                .GetByReleaseId(record.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (release == null)
            {
                release = new FredRelease
                {
                    ReleaseId = record.Id,
                    Name = record.Name,
                    Link = record.Link,
                    PressRelease = record.PressRelease,
                    Importance = CuratedReleaseImportanceRegistry.Resolve(record.Id),
                };
                releaseRepo.Add(release);
                await releaseRepo.SaveChanges();

                _logger.LogInformation(
                    "Created FRED release {ReleaseId} ({Name})",
                    release.ReleaseId,
                    release.Name
                );
            }

            var dbSeries = await seriesRepo.Get(series.Id);
            dbSeries.FredReleaseId = release.Id;
            await seriesRepo.SaveChanges();

            _logger.LogDebug(
                "Linked FRED series {SeriesId} to release {ReleaseId} ({Name})",
                series.SeriesId,
                release.ReleaseId,
                release.Name
            );
        }
    }

    private async Task<(
        IReadOnlySet<int> CarriedForward,
        BeaGdpReleaseCalendar GdpCalendar
    )> ImportReleaseDates(CancellationToken cancellationToken)
    {
        Dictionary<int, Guid> trackedReleases;
        using (var scope = _scopeFactory.CreateScope())
        {
            var releaseRepo = scope.ServiceProvider.GetRequiredService<FredReleaseRepository>();
            var releases = await releaseRepo
                .GetAll()
                .Where(r => r.Source == IndicatorSource.Fred)
                .ToListAsync(cancellationToken);

            // Re-stamp importance from the curated map every cycle so editing the map
            // heals releases that were stored before their entry existed (or changed).
            var restamped = 0;
            foreach (var release in releases)
            {
                var importance = CuratedReleaseImportanceRegistry.Resolve(release.ReleaseId!.Value);
                if (release.Importance == importance)
                    continue;
                release.Importance = importance;
                restamped++;
            }
            if (restamped > 0)
            {
                await releaseRepo.SaveChanges();
                _logger.LogInformation(
                    "Re-stamped the curated importance tier on {Count} FRED releases",
                    restamped
                );
            }

            trackedReleases = releases.ToDictionary(r => r.ReleaseId!.Value, r => r.Id);
        }

        if (trackedReleases.Count == 0)
        {
            _logger.LogDebug("No FRED releases tracked yet, skipping release-date import");
            return (new HashSet<int>(), null);
        }

        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var windowStart = WindowStart(today);
        var fred = await ReadFred(trackedReleases.Keys, windowStart, cancellationToken);
        var published = await _usSchedules.Read(
            today,
            cancellationToken,
            trackedReleases.ContainsKey(BeaGdpReleaseSchedule.ReleaseId)
        );

        using var storeScope = _scopeFactory.CreateScope();
        var dateRepo = storeScope.ServiceProvider.GetRequiredService<FredReleaseDateRepository>();
        var releaseIds = trackedReleases.Values.ToList();
        // FRED's own answer decides how far back to compare, so a day it lists from before the
        // window is not stored twice.
        var storedFrom = fred.Values.SelectMany(listing => listing.Dates).Append(windowStart).Min();
        var carriedForward = trackedReleases
            .Where(release => fred[release.Key].IsCarriedForward)
            .Select(release => release.Value)
            .ToList();
        var gdp = trackedReleases.GetValueOrDefault(BeaGdpReleaseSchedule.ReleaseId);
        var stored = (
            await dateRepo
                .GetAll()
                .Where(d =>
                    releaseIds.Contains(d.FredReleaseId)
                    && (
                        d.Date >= storedFrom
                        || carriedForward.Contains(d.FredReleaseId)
                        || d.FredReleaseId == gdp
                    )
                )
                .ToListAsync(cancellationToken)
        ).ToLookup(d => d.FredReleaseId);

        var added = new List<FredReleaseDate>();
        var removed = new List<FredReleaseDate>();
        // An agency outranks FRED, so without its answer nothing about its releases can be judged.
        var judged = trackedReleases.Where(release =>
            !published.UnreadReleases.Contains(release.Key)
        );
        foreach (var (fredReleaseId, releaseId) in judged)
        {
            var listing = fred[fredReleaseId];
            var schedule = ReleaseScheduleMerge.Merge(
                ByPrecedence(fredReleaseId, published, listing)
            );
            // Upcoming days follow the merged schedule. Past ones are history: FRED's are added,
            // and none is removed but the fills of a release FRED carries forward. FRED has no
            // history of such a release, so its past days are its agency's.
            var history = listing.IsCarriedForward ? schedule.Dates : listing.Dates;
            var wanted = schedule
                .Dates.Where(date => date >= today)
                .Union(history.Where(date => date < today))
                .ToHashSet();
            removed.AddRange(
                stored[releaseId]
                    .Where(date =>
                        (date.Date >= today || listing.IsCarriedForward)
                        && !wanted.Contains(date.Date)
                        && !schedule.Dates.Contains(date.Date)
                        && schedule.Covers(date.Date)
                    )
            );
            wanted.ExceptWith(stored[releaseId].Select(date => date.Date));
            added.AddRange(
                wanted.Select(date => new FredReleaseDate
                {
                    FredReleaseId = releaseId,
                    Date = date,
                })
            );
        }

        // A missing file or a trimmed archive cannot restate earlier GDP announcements.
        if (published.GdpCalendar is { } calendar)
        {
            foreach (
                var date in stored[gdp]
                    .Except(removed)
                    .Where(date => date.Date >= calendar.EarliestEvent)
            )
            {
                SetGdpEstimate(date, calendar);
            }
        }

        // Match replacements to the pre-refresh row by release and date. A moved day must
        // get its own statement, while a re-created day can keep its last stated evidence.
        var priorGdpDates = stored[gdp].ToDictionary(date => date.Date);
        foreach (var date in added.Where(date => date.FredReleaseId == gdp))
        {
            SetGdpEstimate(date, published.GdpCalendar, priorGdpDates.GetValueOrDefault(date.Date));
        }

        // One save, so a moved date is never missing or shown twice between two writes.
        dateRepo.Delete(removed);
        dateRepo.AddRange(added);
        await dateRepo.SaveChanges();

        _logger.LogInformation(
            "Imported {Count} US release dates and removed {Removed} across {Releases} tracked releases",
            added.Count,
            removed.Count,
            trackedReleases.Count
        );
        return (
            fred.Where(listing => listing.Value.IsCarriedForward)
                .Select(listing => listing.Key)
                .ToHashSet(),
            published.GdpCalendar
        );
    }

    // The rolling import starts at the current month, so a release's past before it was first
    // tracked is filled once, from the realized dates alone. Low releases are daily levels whose
    // history would only bury the announcements. FRED has no history of a carried-forward release;
    // the FOMC's comes from FomcMeetingSchedule.
    private async Task BackfillHistoricalReleaseDates(
        IReadOnlySet<int> carriedForward,
        BeaGdpReleaseCalendar gdpCalendar,
        CancellationToken cancellationToken
    )
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var historyEnd = WindowStart(today).AddDays(-1);
        if (_historyFloor > historyEnd)
            return;

        var coveredBy = _historyFloor.AddMonths(HistoryCoveredWithinMonths);
        List<FredRelease> releases;
        using (var scope = _scopeFactory.CreateScope())
        {
            var releaseRepo = scope.ServiceProvider.GetRequiredService<FredReleaseRepository>();
            releases = await releaseRepo
                .GetAll()
                .Where(r =>
                    r.Source == IndicatorSource.Fred
                    && r.CountryCode == "US"
                    && r.ReleaseId != null
                    && r.ReleaseId != FomcMeetingSchedule.PressRelease
                    && r.Importance >= FredReleaseImportance.Medium
                    && !r.ReleaseDates.Any(d => d.Date <= coveredBy)
                )
                .OrderBy(r => r.ReleaseId)
                .ToListAsync(cancellationToken);
        }

        foreach (var release in releases.Where(r => !carriedForward.Contains(r.ReleaseId!.Value)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await BackfillRelease(release, historyEnd, gdpCalendar, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex is not FredUnavailableException)
            {
                // Nothing of the release was stored, so the next cycle asks for it again.
                _logger.LogWarning(
                    ex,
                    "Failed to fetch the release history of FRED release {ReleaseId}, retrying next cycle",
                    release.ReleaseId
                );
            }
        }
    }

    // Only adds. The dates skip FredReleaseListing.Read: realized dates hold no fills, and over
    // years one real weekend pair would cost the release its whole history.
    private async Task BackfillRelease(
        FredRelease release,
        DateOnly historyEnd,
        BeaGdpReleaseCalendar gdpCalendar,
        CancellationToken cancellationToken
    )
    {
        var records = await _fredClient.GetReleaseDates(
            release.ReleaseId!.Value,
            _historyFloor,
            historyEnd,
            includeDatesWithNoData: false
        );
        var missing = records
            .Select(record => FredReleaseListing.Date(record.Date))
            .OfType<DateOnly>()
            .Where(date => date >= _historyFloor && date <= historyEnd)
            .ToHashSet();

        using var scope = _scopeFactory.CreateScope();
        var dateRepo = scope.ServiceProvider.GetRequiredService<FredReleaseDateRepository>();
        missing.ExceptWith(
            await dateRepo
                .GetInRange(_historyFloor, historyEnd)
                .Where(d => d.FredReleaseId == release.Id)
                .Select(d => d.Date)
                .ToListAsync(cancellationToken)
        );
        if (missing.Count == 0)
            return;

        // One save: a part of the history could hold its first dates and pass for the whole.
        var dates = missing
            .Select(date => new FredReleaseDate { FredReleaseId = release.Id, Date = date })
            .ToList();
        if (release.ReleaseId == BeaGdpReleaseSchedule.ReleaseId)
        {
            foreach (var date in dates)
            {
                SetGdpEstimate(date, gdpCalendar);
            }
        }
        dateRepo.AddRange(dates);
        await dateRepo.SaveChanges();
        _logger.LogInformation(
            "Backfilled {Count} dates of FRED release {ReleaseId} ({Name}) from {From} to {To}",
            missing.Count,
            release.ReleaseId,
            release.Name,
            missing.Min(),
            missing.Max()
        );
    }

    private static void SetGdpEstimate(
        FredReleaseDate date,
        BeaGdpReleaseCalendar calendar,
        FredReleaseDate previous = null
    )
    {
        if (calendar != null && date.Date >= calendar.EarliestEvent)
        {
            var estimate = calendar.Estimates.GetValueOrDefault(date.Date);
            date.ReferencePeriod = estimate?.ReferencePeriod;
            date.ReleaseStage = estimate?.Stage;
        }
        else if (previous != null)
        {
            date.ReferencePeriod = previous.ReferencePeriod;
            date.ReleaseStage = previous.ReleaseStage;
        }
    }

    // The agency's own schedule, then FRED's calendar, then the budget office's yearly file. The
    // file is not heard while FRED's answer for the release is unknown.
    private static IEnumerable<ReleaseScheduleStatement> ByPrecedence(
        int fredReleaseId,
        UsReleaseSchedules published,
        FredReleaseListing listing
    )
    {
        if (published.Agencies.TryGetValue(fredReleaseId, out var agency))
            yield return agency;
        if (!listing.WasRead)
            yield break;
        if (listing.Statement is { } fred)
            yield return fred;
        if (published.BudgetOffice.TryGetValue(fredReleaseId, out var budgetOffice))
            yield return budgetOffice;
    }

    // The current month onward, and always a whole weekend: a carried-forward release is known by
    // one (FredReleaseListing), and a window without one would store its fills for a few days.
    private static DateOnly WindowStart(DateOnly today)
    {
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var weekendReach = today.AddDays(-DaysHoldingAWeekend);
        return weekendReach < monthStart ? weekendReach : monthStart;
    }

    // One cheap call per tracked release instead of paging the global /fred/releases/dates feed:
    // FRED reliably 504s that feed at offset >= 1000, and a single failed page aborted the whole
    // cycle, which froze the calendar at its last successful import. A failing release only skips
    // itself. Without a window start the endpoint returns all history back to 1776.
    private async Task<Dictionary<int, FredReleaseListing>> ReadFred(
        IEnumerable<int> fredReleaseIds,
        DateOnly windowStart,
        CancellationToken cancellationToken
    )
    {
        var listings = new Dictionary<int, FredReleaseListing>();
        foreach (var fredReleaseId in fredReleaseIds.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                listings[fredReleaseId] = FredReleaseListing.Read(
                    await _fredClient.GetReleaseDates(fredReleaseId, windowStart),
                    windowStart
                );
            }
            catch (HttpRequestException ex) when (ex is not FredUnavailableException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch FRED release dates for release {ReleaseId}, skipping it this cycle",
                    fredReleaseId
                );
                listings[fredReleaseId] = FredReleaseListing.Unread;
            }
        }
        return listings;
    }
}
