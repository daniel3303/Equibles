using System.Net;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Models;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Files the historical FINRA daily short volume of US listings that have since been delisted, which
/// <see cref="ShortVolumeImportService"/> never reads because it maps today's symbols. It only adds
/// rows a listing does not have, and keeps its own partition dataset: consumers read the live
/// dataset's markers as proof that the live universe is complete.
/// </summary>
[Service]
public class RetiredShortVolumeImportService
{
    public const string Dataset = "daily-short-volume-retired-v1";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RetiredShortVolumeImportService> _logger;
    private readonly IFinraClient _finraClient;
    private readonly TickerMapService _tickerMapService;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly FinraScraperOptions _finraOptions;
    private readonly FinraImportPartitionTracker _partitionTracker;
    private readonly TimeProvider _timeProvider;

    public RetiredShortVolumeImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<RetiredShortVolumeImportService> logger,
        IFinraClient finraClient,
        TickerMapService tickerMapService,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        IOptions<FinraScraperOptions> finraOptions,
        FinraImportPartitionTracker partitionTracker,
        TimeProvider timeProvider
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _finraClient = finraClient;
        _tickerMapService = tickerMapService;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
        _finraOptions = finraOptions.Value;
        _partitionTracker = partitionTracker;
        _timeProvider = timeProvider;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var floor = ShortVolumeImportService.ResolveFloor(_workerOptions);
        var today = DateOnly.FromDateTime(now);
        var lastCovered = _finraOptions.RetiredShortVolumeDelistedBefore.AddDays(-1);
        var endDate = today < lastCovered ? today : lastCovered;
        if (floor > endDate)
            return;

        var plan = await BuildPlan(cancellationToken);
        if (plan.Admitted.Count == 0)
            return;

        var completed = await _partitionTracker.GetCompletedScopeKeysByDate(
            Dataset,
            floor,
            endDate,
            cancellationToken
        );
        var pending = PendingDates(plan, floor, endDate, completed).ToList();
        if (pending.Count == 0)
            return;

        var batch = pending
            .Take(Math.Max(1, _finraOptions.RetiredShortVolumeBackfillDatesPerCycle))
            .ToList();
        _logger.LogInformation(
            "Backfilling the short volume of retired listings on {Attempted} of {Remaining} remaining dates in {Start}..{End}; {Admitted} listings admitted, {Refused} refused ({Reasons})",
            batch.Count,
            pending.Count,
            floor,
            endDate,
            plan.Admitted.Count,
            plan.Refused.Count,
            string.Join(
                ", ",
                plan.Refused.CountBy(refusal => refusal.Reason)
                    .OrderBy(entry => entry.Key)
                    .Select(entry => $"{entry.Key}: {entry.Value}")
            )
        );
        foreach (var (date, scopeKey) in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ImportSingleDay(plan, date, scopeKey, now, cancellationToken);
        }
    }

    /// <summary>
    /// The retired listings the backfill would file history for, their dates, and the ones it refuses.
    /// Reads the database only.
    /// </summary>
    public async Task<RetiredShortVolumePlan> BuildPlan(CancellationToken cancellationToken)
    {
        var floor = ShortVolumeImportService.ResolveFloor(_workerOptions);
        var delistedBefore = _finraOptions.RetiredShortVolumeDelistedBefore;
        var (activeHolders, _) = await _tickerMapService.BuildUnfilteredNativeListed(
            cancellationToken,
            StringComparer.Ordinal
        );
        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);

        using var scope = _scopeFactory.CreateScope();
        // Read after the map of current holders: a listing that retires in between then counts as an
        // active holder and a retired one, so its symbol waits for the next cycle.
        var listings = await UsListings(
                scope.ServiceProvider.GetRequiredService<EquityListingRepository>().GetAll()
            )
            .ToListAsync(cancellationToken);
        var candidates = listings
            .Where(listing => RetiredShortVolumePlanner.IsCandidate(listing, floor, delistedBefore))
            .ToList();
        var symbols = candidates
            .Select(listing => TickerNormalizer.NormalizeIdentity(listing.Ticker))
            .Where(symbol => symbol != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var claims = (
            await scope
                .ServiceProvider.GetRequiredService<EquityIssuerTickerEvidenceRepository>()
                .GetByTickers(symbols)
                .GroupBy(row => new { row.Ticker, row.EquityIssuerId })
                .Select(group => new
                {
                    group.Key.Ticker,
                    group.Key.EquityIssuerId,
                    FirstFiled = group.Min(row => row.FiledDate),
                    LastFiled = group.Max(row => row.FiledDate),
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(
            row => row.Ticker,
            row => new ListingSymbolStartRule.SymbolClaim(
                row.EquityIssuerId,
                row.FirstFiled,
                row.LastFiled
            ),
            StringComparer.Ordinal
        );
        var contestedIds = candidates
            .Where(listing =>
                claims[TickerNormalizer.NormalizeIdentity(listing.Ticker) ?? ""]
                    .Any(claim => claim.EquityIssuerId != listing.EquityIssuerId)
            )
            .Select(listing => listing.Id)
            .ToList();
        // Only the rows under the listing's own symbol: a renamed line's earlier symbol says nothing
        // about who held this one.
        var storedDates = await scope
            .ServiceProvider.GetRequiredService<DailyShortVolumeRepository>()
            .GetAll()
            .Where(row =>
                contestedIds.Contains(row.EquityListingId) && row.ListedTicker == row.Listing.Ticker
            )
            .Select(row => new { row.EquityListingId, row.Date })
            .ToListAsync(cancellationToken);

        return RetiredShortVolumePlanner.Plan(
            new RetiredShortVolumePlanInputs
            {
                Listings = listings,
                ActiveHolders = activeHolders,
                SymbolStarts = symbolStarts,
                FormerSymbols = formerSymbols,
                Claims = claims,
                StoredDates = storedDates.ToLookup(row => row.EquityListingId, row => row.Date),
                TickersToSync = _workerOptions.TickersToSync,
                Floor = floor,
                DelistedBefore = delistedBefore,
            }
        );
    }

    private static IQueryable<RetiredShortVolumeListing> UsListings(
        IQueryable<EquityListing> listings
    ) =>
        listings
            .Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => new RetiredShortVolumeListing(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker,
                listing.Active,
                listing.ListedOn,
                listing.DelistedOn
            ));

    // Keeps only the scope of each date: years of admitted sets would hold millions of entries at
    // once, and an imported date builds its own again.
    private IEnumerable<(DateOnly Date, string ScopeKey)> PendingDates(
        RetiredShortVolumePlan plan,
        DateOnly floor,
        DateOnly endDate,
        ILookup<DateOnly, string> completed
    )
    {
        for (var date = endDate; date >= floor; date = date.AddDays(-1))
        {
            if (!UsMarketCalendar.IsTradingDay(date))
                continue;

            var admitted = plan.AdmittedOn(date);
            if (admitted.Count == 0)
                continue;

            var scopeKey = FinraImportScope.ResolveRetiredImportScope(
                admitted,
                _workerOptions.TickersToSync
            );
            if (!completed[date].Contains(scopeKey))
                yield return (date, scopeKey);
        }
    }

    private async Task ImportSingleDay(
        RetiredShortVolumePlan plan,
        DateOnly date,
        string scopeKey,
        DateTime importedAt,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var admitted = plan.AdmittedOn(date);
            var records = await _finraClient.GetDailyShortVolume(date, cancellationToken);
            var volumes = ShortVolumeImportService.AggregateVolumesByStock(records, admitted, date);
            var (inserted, outdated) = await InsertMissing(
                plan,
                admitted,
                volumes.Values,
                date,
                cancellationToken
            );
            if (outdated > 0)
            {
                // The scope names listings the date was not filed for. Marked complete, it would skip
                // them forever once they retire again; the next cycle plans the date anew.
                _logger.LogInformation(
                    "{Outdated} retired listings changed while the short volume for {Date} was read; leaving the date retryable",
                    outdated,
                    date
                );
                return;
            }

            await _partitionTracker.MarkImported(
                Dataset,
                scopeKey,
                date,
                importedAt,
                cancellationToken
            );
            _logger.LogDebug(
                "Added {Count} short volume records of retired listings for {Date}",
                inserted,
                date
            );
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug(
                "FINRA has no short-volume files for {Date}; leaving the retired partition retryable",
                date
            );
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch the short volume of retired listings for {Date}, skipping",
                date
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error importing the short volume of retired listings for {Date}",
                date
            );
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "RetiredShortVolume.ImportDate",
                ex,
                $"date: {date}"
            );
        }
    }

    // A stored row always stands, whichever symbol it was filed under. The plan is minutes old by the
    // last date, so it is checked again with the directory held still until the rows commit: a listing
    // that trades again, or shares its symbol with a new one, is left out. Every admitted listing is
    // checked, not only those in the file, since the date's scope names them all.
    private async Task<(int Inserted, int Outdated)> InsertMissing(
        RetiredShortVolumePlan plan,
        IReadOnlyDictionary<string, EquityListingReference> admitted,
        IReadOnlyCollection<DailyShortVolume> volumes,
        DateOnly date,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repository = scope.ServiceProvider.GetRequiredService<DailyShortVolumeRepository>();
        await using var transaction = await issuers.BeginDirectoryIdentityHold(cancellationToken);

        var symbols = admitted.Keys.ToList();
        var outdated = plan.Outdated(
            admitted,
            await UsListings(listings.GetAll().Where(listing => symbols.Contains(listing.Ticker)))
                .ToListAsync(cancellationToken)
        );
        var listingIds = volumes.Select(volume => volume.EquityListingId).ToList();
        var stored = (
            await repository
                .GetByDate(date)
                .Where(row => listingIds.Contains(row.EquityListingId))
                .Select(row => row.EquityListingId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var missing = volumes
            .Where(volume =>
                !outdated.Contains(volume.EquityListingId)
                && !stored.Contains(volume.EquityListingId)
            )
            .ToList();
        repository.AddRange(missing);
        await repository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return (missing.Count, outdated.Count);
    }
}
