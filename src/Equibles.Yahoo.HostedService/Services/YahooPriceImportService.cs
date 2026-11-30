using System.Collections.Concurrent;
using System.Data;
using System.Net;
using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Yahoo;
using Equibles.Integrations.Yahoo.Contracts;
using Equibles.Integrations.Yahoo.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Worker;
using Equibles.Yahoo.Data.Models;
using Equibles.Yahoo.Data.Prices;
using Equibles.Yahoo.HostedService.Configuration;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Yahoo.HostedService.Services;

internal readonly record struct LockedPriceSeries(
    EquityIssuer Stock,
    bool IsPrimary,
    EquityListingRetirementEvidence HistoricalListing = null
);

// What a series replacement did with the venue-derived bars it found in its window.
internal readonly record struct VenueRowReconciliation(int Retained, int Rebased, int Unrefreshed);

internal readonly record struct AppliedSplitBoundary(
    Guid SplitId,
    DateTime AppliedTime,
    DateOnly EffectiveDate,
    decimal Numerator,
    decimal Denominator,
    decimal? CloseBefore,
    decimal? CloseAfter
);

internal readonly record struct SplitBasisDefinition(
    DateOnly EffectiveDate,
    decimal Numerator,
    decimal Denominator,
    StockSplitSource Source = StockSplitSource.Yahoo
);

[Service]
public class YahooPriceImportService
{
    private const double MinimumReferenceHistoryCoverageShare = 0.90;
    private const int InsertBatchSize = 500;
    private const int AppliedSplitBasisAuditLookbackDays = 180;
    private const decimal MaterialSplitRatioFloor = CertifiedSplitBasis.MaterialRatioFloor;
    private const decimal MaterialSplitRatioCeiling = CertifiedSplitBasis.MaterialRatioCeiling;
    private const decimal SplitRatioMatchTolerance = 0.25m;

    // The audit loads stored bars from this far before the same-event window, so the window's
    // first traded bar still has a predecessor to compare against.
    private const int SplitAuditPredecessorSlackDays = 30;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<YahooPriceImportService> _logger;
    private readonly IYahooFinanceClient _yahooClient;
    private readonly TickerMapService _tickerMapService;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly YahooPriceScraperOptions _scraperOptions;

    public bool HasEnrichmentBacklog { get; private set; }
    public bool HasCatalogPriceBacklog { get; private set; }

    public YahooPriceImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<YahooPriceImportService> logger,
        IYahooFinanceClient yahooClient,
        TickerMapService tickerMapService,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        IOptions<YahooPriceScraperOptions> scraperOptions
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _yahooClient = yahooClient;
        _tickerMapService = tickerMapService;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
        _scraperOptions = scraperOptions.Value;
    }

    public Task Import(CancellationToken cancellationToken) =>
        Import(includeEnrichment: true, cancellationToken);

    /// <summary>
    /// One price-sync cycle over the tracked universe. With <paramref name="includeEnrichment"/>
    /// false only the incremental chart fetch runs per stock (1 Yahoo call, and none at all for a
    /// stock that is already current — see the settled-trading-day gate in ImportTicker), so the
    /// worker can run frequent cheap price cycles. When true, a bounded batch of stocks whose
    /// persisted attempt time is due receives the key-statistics + company-profile calls (2 extra
    /// Yahoo calls per stock, the bulk of a cycle's traffic).
    /// </summary>
    public Task Import(bool includeEnrichment, CancellationToken cancellationToken) =>
        ImportUniverse(includeEnrichment, includeCatalog: true, cancellationToken);

    public Task ImportUsPrices(CancellationToken cancellationToken) =>
        ImportUniverse(includeEnrichment: false, includeCatalog: false, cancellationToken);

    /// <summary>
    /// One bounded key-statistics + company-profile batch over the due US presentation listings.
    /// No price pass runs first, so market-cap refreshes never wait for a whole-universe pass to
    /// outlive the worker process.
    /// </summary>
    public async Task ImportUsEnrichment(CancellationToken cancellationToken)
    {
        HasEnrichmentBacklog = false;
        var tickerMap = await _tickerMapService.Build(
            _workerOptions.TickersToSync,
            cancellationToken
        );
        var targets = await BuildPriceSeriesTargets(
            tickerMap.Values.Distinct().ToList(),
            cancellationToken
        );
        await ImportEnrichment(
            targets.Where(target => target.IsPrimary).ToList(),
            cancellationToken
        );
    }

    private async Task ImportUniverse(
        bool includeEnrichment,
        bool includeCatalog,
        CancellationToken cancellationToken
    )
    {
        HasEnrichmentBacklog = false;
        var tickerMap = await _tickerMapService.Build(
            _workerOptions.TickersToSync,
            cancellationToken
        );
        var priceTargets = await BuildPriceSeriesTargets(
            tickerMap.Values.Distinct().ToList(),
            cancellationToken
        );
        priceTargets.AddRange(await BuildHistoricalPriceTargets(cancellationToken));
        if (includeCatalog)
            priceTargets.AddRange(await BuildCatalogPriceTargets(cancellationToken));
        _logger.LogInformation(
            "Starting Yahoo price sync for {SeriesCount} listed symbols across {StockCount} stocks (enrichment: {Enrichment})",
            priceTargets.Count,
            priceTargets.Select(target => target.EquityIssuerId).Distinct().Count(),
            includeEnrichment ? "on" : "off"
        );

        // Before the forward-only incremental append: reconcile listed series whose captured split
        // or cash dividend is still pending. GetSyncStartDate only appends and cannot revisit old
        // rows, so re-pull the full provider-served history and replace the series atomically.
        await ReconcilePendingCorporateActions(
            DateOnly.FromDateTime(DateTime.UtcNow),
            cancellationToken
        );

        // Crawl current listings before historical recovery targets. Within each partition,
        // recently-active stocks lead stalest-first and the long-dormant tail follows (see
        // OrderByCrawlPriority for why the plain stalest-first order starved the daily lane).
        var crawlOrder = await OrderByCrawlPriority(priceTargets, cancellationToken);

        // Prices for the WHOLE universe first, enrichment only afterwards. The two used to be
        // interleaved per ticker, which made every stock cost three Yahoo calls instead of one and
        // stretched a full pass to hours — and since an interrupted cycle simply restarts from the
        // top, a worker that restarts more often than a pass takes (a deploy, say) would keep
        // re-walking the head and never reach the stocks missing yesterday's bar. Prices are the
        // time-critical half and are nearly free once a stock is current (the settled-trading-day
        // gate makes an up-to-date stock cost zero calls), so they must never queue behind
        // enrichment traffic for the stock in front.
        var totalInserted = await ImportPrices(crawlOrder, cancellationToken);

        _logger.LogInformation(
            "Yahoo price sync complete. Inserted {Count} new price records",
            totalInserted
        );

        if (includeEnrichment)
        {
            var primaryOrder = crawlOrder
                .Where(target => target.IsPrimary && !target.IsHistorical)
                .ToList();
            await ImportEnrichment(primaryOrder, cancellationToken);
        }
    }

    public async Task ImportCatalogPrices(
        CancellationToken cancellationToken,
        bool includeEnrichment = true
    )
    {
        HasCatalogPriceBacklog = false;
        HasEnrichmentBacklog = false;
        var targets = await BuildCatalogPriceTargets(cancellationToken);
        using var scope = _scopeFactory.CreateScope();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var ids = targets.Select(target => target.EquityListingId).ToArray();
        // Each indexed latest-row lookup avoids rescanning the complete price history per batch.
        var latest = await listings
            .GetAll()
            .Where(listing => ids.Contains(listing.Id))
            .Select(listing => new
            {
                listing.Id,
                Date = prices
                    .GetAllSeries()
                    .Where(price => price.EquityListingId == listing.Id)
                    .OrderByDescending(price => price.Date)
                    .Select(price => (DateOnly?)price.Date)
                    .FirstOrDefault(),
                Source = prices
                    .GetAllSeries()
                    .Where(price => price.EquityListingId == listing.Id)
                    .OrderByDescending(price => price.Date)
                    .Select(price => price.SourceTicker)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var lastDates = latest.ToDictionary(row => row.Id, row => row.Date);
        // A newest bar written by a venue marks the listing as covered, as ResolveCatalogStartDate decides.
        var venueCovered = latest
            .Where(row => VenuePriceSource.IsVenueKey(row.Source))
            .Select(row => row.Id)
            .ToHashSet();
        var now = DateTime.UtcNow;
        var coveredFetchInterval = TimeSpan.FromHours(
            Math.Max(1, _scraperOptions.CoveredListingFetchIntervalHours)
        );
        var order = YahooCatalogPriceQueue.Order(
            targets,
            lastDates,
            now,
            venueCovered,
            coveredFetchInterval
        );
        var firstAsks = YahooCatalogPriceQueue.FirstAsks(
            targets,
            lastDates,
            now,
            venueCovered,
            coveredFetchInterval
        );
        var result = await ImportPriceBatch(order, cancellationToken, 200, firstAsks);
        HasCatalogPriceBacklog = result.HasMore;
        _logger.LogInformation(
            "Yahoo catalog price batch complete: {Count} inserted; more prices: {HasMore}",
            result.Inserted,
            result.HasMore
        );
        if (includeEnrichment)
            await ImportEnrichment(
                targets.Where(target => target.IsPrimary).ToList(),
                cancellationToken,
                maximumBatchSize: 25
            );
    }

    private async Task<List<PriceSeriesTarget>> BuildPriceSeriesTargets(
        IReadOnlyCollection<Guid> stockIds,
        CancellationToken cancellationToken
    )
    {
        if (stockIds.Count == 0)
            return [];

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var delistedRows = await stockRepository
            .GetDelistedListings()
            .Where(listing => stockIds.Contains(listing.EquityIssuerId))
            .Select(listing => new { listing.EquityIssuerId, listing.ListedTicker })
            .ToListAsync(cancellationToken);
        var delistedByStock = delistedRows
            .GroupBy(listing => listing.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(listing => TickerNormalizer.NormalizeListed(listing.ListedTicker))
                        .Where(ticker => ticker != null)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase)
            );
        var stocks = await stockRepository
            .GetCurrentUsDirectoryByIds(stockIds)
            .Select(stock => new
            {
                stock.Id,
                PrimaryListingId = stock.Presentation.EquityListingId,
                Listings = stock
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing => listing.MarketCountryCode == "US")
                    .Select(listing => new
                    {
                        listing.Id,
                        listing.Ticker,
                        listing.Active,
                        listing.IsDirectoryListed,
                        listing.IsReferenceListed,
                        listing.PriceHistoryBackfilled,
                        listing.YahooEnrichmentAttemptedAt,
                        listing.YahooPriceSyncAttemptedAt,
                    })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var targets = new List<PriceSeriesTarget>();
        foreach (var stock in stocks)
        {
            var delistedTickers = delistedByStock.GetValueOrDefault(stock.Id) ?? [];
            // The U.S. adapter has no venue-qualified provider symbol. Two native claims
            // for the same symbol must remain unresolved, even within one issuer.
            foreach (
                var group in stock.Listings.GroupBy(
                    listing => listing.Ticker,
                    StringComparer.OrdinalIgnoreCase
                )
            )
            {
                if (group.Count() != 1)
                    continue;
                var listing = group.Single();
                var isPrimary = listing.Id == stock.PrimaryListingId;
                if (
                    !listing.Active
                    || !(isPrimary || listing.IsDirectoryListed || listing.IsReferenceListed)
                )
                    continue;
                var ticker = TickerNormalizer.NormalizeListed(listing.Ticker);
                if (ticker == null || delistedTickers.Contains(ticker))
                    continue;
                targets.Add(
                    new PriceSeriesTarget(
                        ticker,
                        stock.Id,
                        listing.Id,
                        IsPrimary: isPrimary,
                        RequiresFullHistory: listing.IsReferenceListed
                            && !listing.PriceHistoryBackfilled,
                        YahooEnrichmentAttemptedAt: isPrimary
                            ? listing.YahooEnrichmentAttemptedAt
                            : null,
                        YahooPriceSyncAttemptedAt: listing.YahooPriceSyncAttemptedAt
                    )
                );
            }
        }

        return targets;
    }

    // The lane serves US listings and every catalog market; a verified listing only exists because an adapter created it.
    private static bool IsCatalogMarket(PriceSeriesTarget target) =>
        target.IsUs || YahooListingSource.Market(target) != null;

    internal async Task<List<PriceSeriesTarget>> BuildCatalogPriceTargets(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var rows = new List<PriceSeriesTarget>();
        foreach (var market in EquityMarketCatalog.All)
        {
            var claims = MarketClaims(repository, market);
            rows.AddRange(
                await claims
                    .WithDirectoryInstrumentIdentity()
                    .Where(listing =>
                        listing.IdentityState == EquityIdentityState.Verified
                        && listing.TradingCurrency != null
                        && listing.QuoteUnitMultiplier != null
                        && claims.Count(other => other.Ticker == listing.Ticker) == 1
                    )
                    // The presentation listing is the issuer's enrichment target and carries the
                    // attempt stamp, so a verified venue issuer enriches once per interval, not per pass.
                    .Select(listing => new PriceSeriesTarget(
                        listing.Ticker,
                        listing.Security.EquityIssuerId,
                        listing.Id,
                        listing.Presentation != null,
                        false,
                        listing.Presentation != null ? listing.YahooEnrichmentAttemptedAt : null,
                        false,
                        null,
                        null,
                        listing.MarketCountryCode,
                        listing.MarketIdentifierCode,
                        listing.Security.Isin,
                        listing.TradingCurrency,
                        listing.QuoteUnitMultiplier,
                        listing.YahooPriceSyncAttemptedAt,
                        listing.EquitySecurityId,
                        listing.Security.SecurityType == EquitySecurityKind.ExchangeTradedFund
                    ))
                    .ToListAsync(cancellationToken)
            );
        }
        rows.RemoveAll(target => target.ProviderSymbol == null);
        if (_workerOptions.TickersToSync.Count == 0)
            return rows;
        var requested = _workerOptions.TickersToSync.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rows.Where(target =>
                requested.Contains(target.MarketIdentifierCode + ":" + target.Ticker)
            )
            .ToList();
    }

    // Every active claim on the market's venues; a symbol claimed twice stays unpriced until one retires.
    private static IQueryable<EquityListing> MarketClaims(
        EquityIssuerRepository repository,
        EquityMarket market
    )
    {
        var mics = market.MarketIdentifierCodes.ToList();
        return repository
            .GetSecurities()
            .SelectMany(security => security.Listings)
            .Where(listing =>
                listing.Active
                && listing.MarketCountryCode == market.CountryCode
                && mics.Contains(listing.MarketIdentifierCode)
            );
    }

    private static async Task<bool> HasCurrentIdentity(
        EquityIssuerRepository repository,
        PriceSeriesTarget target,
        CancellationToken token
    )
    {
        if (target.IsUs)
            return await repository.GetEquityListingId(target.EquityIssuerId, target.Ticker)
                == target.EquityListingId;
        var market = YahooListingSource.Market(target);
        if (market == null || target.IsHistorical)
            return false;
        var claims = await MarketClaims(repository, market)
            .Where(listing => listing.Ticker == target.Ticker)
            .Include(listing => listing.Security)
            .Take(2)
            .ToListAsync(token);
        return claims.Count == 1
            && YahooListingSource.MatchesListing(target, claims[0])
            && await repository
                .GetSecurities()
                .SelectMany(security => security.Listings)
                .WithDirectoryInstrumentIdentity()
                .AnyAsync(listing => listing.Id == target.EquityListingId, token);
    }

    private async Task<List<PriceSeriesTarget>> BuildHistoricalPriceTargets(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var retryBefore = DateTime.UtcNow.AddDays(
            -Math.Max(1, _scraperOptions.HistoricalBackfillRetryDays)
        );
        var historyFloor = PriceHistoryFloor();
        var prices = scope
            .ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>()
            .GetAllSeries();
        var ownedPrices = prices.YahooOwned();

        var listings = stockRepository
            .GetAll()
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US");
        // A symbol another issuer holds (EquityIssuerRepository.GetForeignSymbolClaims, inlined
        // here per row) is never fetched for this listing; it is selected only while it still
        // stores a bar the purge may remove: one dated after its delisting, or one written after
        // it retired on a date the holder also has a bar (PurgePricesAfterHistoricalCutoff then
        // removes them only when, as a whole, they copy the holder's series).
        var candidates = stockRepository
            .GetDelistedListings()
            .Where(evidence =>
                evidence.DelistedOn >= historyFloor
                && listings.Count(listing =>
                    listing.Security.EquityIssuerId == evidence.EquityIssuerId
                    && listing.Ticker == evidence.ListedTicker
                ) == 1
            )
            .SelectMany(
                evidence =>
                    listings.Where(listing =>
                        listing.Security.EquityIssuerId == evidence.EquityIssuerId
                        && listing.Ticker == evidence.ListedTicker
                        && !listing.Active
                        && listing.DelistedOn == evidence.DelistedOn
                    ),
                (evidence, listing) => new { Evidence = evidence, Listing = listing }
            )
            .Select(row => new
            {
                row.Evidence,
                row.Listing,
                Claimed = listings.Any(claim =>
                    claim.Ticker == row.Evidence.ListedTicker
                    && claim.Security.EquityIssuerId != row.Evidence.EquityIssuerId
                    && (
                        claim.Active
                        || claim.DelistedOn == null
                        || claim.DelistedOn >= row.Evidence.DelistedOn
                    )
                ),
                HoldsClaimedBars = listings.Any(claim =>
                    claim.Ticker == row.Evidence.ListedTicker
                    && claim.Security.EquityIssuerId != row.Evidence.EquityIssuerId
                    && (
                        claim.Active
                        || claim.DelistedOn == null
                        || claim.DelistedOn >= row.Evidence.DelistedOn
                    )
                    && ownedPrices.Any(own =>
                        own.EquityListingId == row.Listing.Id
                        && (
                            own.Date > row.Evidence.DelistedOn
                            || DateOnly.FromDateTime(own.CreationTime)
                                > row.Evidence.DelistedOn.AddDays(LiveWriteGraceDays)
                                && prices.Any(theirs =>
                                    theirs.EquityListingId == claim.Id && theirs.Date == own.Date
                                )
                        )
                    )
                ),
            })
            .Where(row =>
                (row.Claimed ? row.HoldsClaimedBars : !row.Listing.PriceHistoryBackfilled)
                && (
                    row.Evidence.HistoricalPriceBackfillAttemptedAt == null
                    || row.Evidence.HistoricalPriceBackfillAttemptedAt <= retryBefore
                )
            );
        return await candidates
            .OrderBy(row => row.Evidence.HistoricalPriceBackfillAttemptedAt ?? DateTime.MinValue)
            .ThenBy(row => row.Evidence.DelistedOn)
            .ThenBy(row => row.Evidence.ListedTicker)
            .Take(Math.Max(1, _scraperOptions.HistoricalBackfillBatchSize))
            .Select(row => new PriceSeriesTarget(
                row.Listing.Ticker,
                row.Evidence.EquityIssuerId,
                row.Listing.Id,
                IsPrimary: row.Listing.Presentation != null,
                RequiresFullHistory: true,
                YahooEnrichmentAttemptedAt: null,
                IsHistorical: true,
                HistoryEndDate: row.Evidence.DelistedOn,
                HistoricalEvidenceId: row.Evidence.Id
            ))
            .ToListAsync(cancellationToken);
    }

    // Yahoo serves a bare U.S. symbol as the series of whoever holds it now, so while another
    // issuer's listing holds this retired symbol no fetch of it is this listing's own history.
    private static IQueryable<EquityListing> ForeignSymbolClaims(
        EquityIssuerRepository stockRepository,
        PriceSeriesTarget target
    ) =>
        stockRepository.GetForeignSymbolClaims(
            target.EquityIssuerId,
            target.Ticker,
            target.HistoryEndDate!.Value
        );

    // Bars a listing receives while it trades can land a little after its last session (the
    // grouped file's lookback, a delayed confirm). Only a bar written later than this after the
    // delisting can be a copy of a later holder's series; nothing written while the listing
    // traded is ever purged as one.
    private const int LiveWriteGraceDays = 14;

    private async Task<bool> HasForeignSymbolClaim(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        if (!target.IsHistorical)
            return false;
        using var scope = _scopeFactory.CreateScope();
        var stockRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        return await ForeignSymbolClaims(stockRepository, target).AnyAsync(cancellationToken);
    }

    // Stamps the attempt instead of fetching, so the queue moves on; the purge already removed
    // any bars stored from inside the holder's window.
    private async Task<bool> RefuseForeignSymbolClaim(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        if (!await HasForeignSymbolClaim(target, cancellationToken))
            return false;
        _logger.LogInformation(
            "Skipped the historical price fetch for retired {Ticker}: another issuer's listing holds the symbol, so the provider series is not this listing's",
            target.Ticker
        );
        await StampHistoricalBackfillAttempt(target, cancellationToken);
        return true;
    }

    private static async Task<LockedPriceSeries?> LockPriceSeries(
        EquityIssuerRepository stockRepository,
        PriceSeriesTarget target,
        CancellationToken cancellationToken,
        bool admitForeignSymbolClaim = false
    )
    {
        if (!target.IsUs)
            await stockRepository.BeginDirectoryIdentityWrite(cancellationToken);
        EquityIssuer stock = await stockRepository.GetForUpdate(
            target.EquityIssuerId,
            cancellationToken
        );
        var listing = stock
            ?.Securities.SelectMany(security => security.Listings)
            .SingleOrDefault(candidate => candidate.Id == target.EquityListingId);
        if (
            listing == null
            || !YahooListingSource.MatchesListing(target, listing)
            || !await HasCurrentIdentity(stockRepository, target, cancellationToken)
        )
            return null;
        if (!target.IsUs)
            return new LockedPriceSeries(
                stock,
                stock.Presentation?.EquityListingId == target.EquityListingId
            );
        EquityListingRetirementEvidence historicalListing = null;
        if (target.IsHistorical)
        {
            if (target.HistoricalEvidenceId == null)
                return null;
            historicalListing = await stockRepository.GetDelistedListingForUpdate(
                target.HistoricalEvidenceId.Value,
                cancellationToken
            );
            if (
                historicalListing == null
                || historicalListing.EquityIssuerId != target.EquityIssuerId
                || historicalListing.DelistedOn != target.HistoryEndDate
                || !string.Equals(
                    historicalListing.ListedTicker,
                    target.Ticker,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                return null;
            // Every price write revalidates here, so a claim that appears mid-fetch still refuses it.
            if (
                !admitForeignSymbolClaim
                && await ForeignSymbolClaims(stockRepository, target).AnyAsync(cancellationToken)
            )
                return null;
        }
        if (!target.IsHistorical && stock.Presentation?.Listing?.Active != true)
            return null;

        var resolvedTicker =
            historicalListing?.ListedTicker
            ?? SecondaryTickerPolicy.ResolveListedTicker(stock, target.Ticker);
        if (
            resolvedTicker == null
            || !string.Equals(resolvedTicker, target.Ticker, StringComparison.OrdinalIgnoreCase)
        )
            return null;

        return new LockedPriceSeries(
            stock,
            stock.Presentation?.EquityListingId == target.EquityListingId,
            historicalListing
        );
    }

    // Pass 1 — the settled daily bars. One Yahoo call per listed symbol that actually needs one.
    private async Task<int> ImportPrices(
        List<PriceSeriesTarget> crawlOrder,
        CancellationToken cancellationToken
    ) => (await ImportPriceBatch(crawlOrder, cancellationToken, int.MaxValue)).Inserted;

    // US series carry no persisted attempt stamp, so a first ask is remembered per process: a
    // restart asks each series once more, which is the request it would make anyway.
    private static readonly ConcurrentDictionary<Guid, DateOnly> UsAskedThrough = new();

    // A fetch for a session nobody has asked for yet is urgent in the shared request budget;
    // re-asks of series that returned nothing and historical recovery are not.
    internal static bool IsFirstAsk(
        PriceSeriesTarget target,
        DateOnly settledBefore,
        IReadOnlySet<Guid> catalogFirstAsks
    )
    {
        if (!target.IsUs)
            return catalogFirstAsks?.Contains(target.EquityListingId) == true;
        if (target.IsHistorical)
            return false;
        var asked =
            UsAskedThrough.TryGetValue(target.EquityListingId, out var through)
            && through >= settledBefore;
        UsAskedThrough[target.EquityListingId] = settledBefore;
        return !asked;
    }

    private async Task<(int Inserted, bool HasMore)> ImportPriceBatch(
        List<PriceSeriesTarget> crawlOrder,
        CancellationToken cancellationToken,
        int attemptLimit,
        IReadOnlySet<Guid> catalogFirstAsks = null
    )
    {
        var totalInserted = 0;
        var fetched = 0;
        var fetchedWithNothingNew = 0;
        var attempted = 0;

        foreach (var target in crawlOrder)
        {
            if (attempted >= attemptLimit)
                return (totalInserted, true);
            var ticker = target.Ticker;
            cancellationToken.ThrowIfCancellationRequested();

            // Resolve per ticker: a long crawl can cross either a venue's post-close boundary
            // or UTC midnight. US and historical series retain their original UTC-date rule.
            var today = YahooListingSource.SettledBefore(target, DateTime.UtcNow);

            try
            {
                using var priority = YahooRequestPriority.UrgentScope(
                    IsFirstAsk(target, today, catalogFirstAsks)
                );
                var result = await ImportTicker(target, today, cancellationToken);
                totalInserted += result.Inserted;
                if (result.Fetched)
                {
                    attempted++;
                    fetched++;
                    if (result.Inserted == 0)
                        fetchedWithNothingNew++;
                }
            }
            catch (HttpRequestException ex)
            {
                attempted++;
                _logger.LogWarning(ex, "Failed to fetch prices for {Ticker}, skipping", ticker);
                await StampFailedAttempt(target, cancellationToken);
                if (ex.StatusCode == HttpStatusCode.NotFound)
                    await StampUsSymbolNotFound(target, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown, not a per-ticker fault — rethrow so the worker's cancellation
                // handling sees it instead of recording a phantom error row per deploy.
                throw;
            }
            catch (Exception ex)
            {
                attempted++;
                _logger.LogError(ex, "Error importing prices for {Ticker}", ticker);
                await StampFailedAttempt(target, cancellationToken);
                await _errorReporter.Report(
                    ErrorSource.YahooPriceScraper,
                    $"ImportTicker({ticker})",
                    ex
                );
            }
        }

        WarnIfUpstreamServedNothing(crawlOrder.Count, fetched, fetchedWithNothingNew);
        return (totalInserted, false);
    }

    // A barren fetch — one that called the provider and inserted nothing — is only evidence of an
    // upstream outage in AGGREGATE, and the aggregate that matters is the universe, not the cycle's
    // fetches. A quiet cycle legitimately looks close to 100% barren: once the active set is
    // current, the only stocks still fetched are the dormant tail and the thin lines that did not
    // trade the session (~600 of ~8,400 on a normal day), and every one of them returns nothing by
    // design. The outage signature differs in SIZE, not ratio — the whole universe fetching and
    // inserting nothing — so the warning requires the barren set to be a large share of the
    // universe, which a quiet cycle's tail (~7%) never reaches.
    //
    // This exists because that outage is otherwise INVISIBLE. On 2026-07-24 Yahoo served the entire
    // session's daily bars with null OHLC; the importer correctly refused to store them, so the lane
    // ran flat out — thousands of successful HTTP 200s — and wrote nothing, with every log line at
    // Information saying the cycle had started and completed normally. The per-fetch detail that
    // would have shown it is at Debug, which production does not emit.
    private void WarnIfUpstreamServedNothing(
        int universeSize,
        int fetched,
        int fetchedWithNothingNew
    )
    {
        if (universeSize <= 0 || fetched < MinFetchesForUpstreamWarning)
            return;

        var barrenRatio = (double)fetchedWithNothingNew / fetched;
        if (barrenRatio < BarrenFetchWarningRatio)
            return;

        if ((double)fetchedWithNothingNew / universeSize < BarrenUniverseShareForWarning)
            return;

        _logger.LogWarning(
            "Yahoo served no new settled bars for {Barren} of {Fetched} listed symbols that needed one "
                + "({Percent:P0} of the {Universe}-symbol universe). The price feed is likely "
                + "publishing incomplete bars upstream; stored prices will stay stale until it "
                + "recovers.",
            fetchedWithNothingNew,
            fetched,
            (double)fetchedWithNothingNew / universeSize,
            universeSize
        );
    }

    // Small crawls (a weekend no-op, a tiny configured universe) are not evidence of anything.
    private const int MinFetchesForUpstreamWarning = 200;

    // Deliberately high: a normal catch-up cycle inserts for nearly every stock it fetches, so this
    // only trips when the feed is broadly refusing to serve usable bars.
    private const double BarrenFetchWarningRatio = 0.9;

    // The size half of the signature. The real 2026-07-24 outage put ~73% of the universe in the
    // barren set; a healthy quiet cycle's dormant-plus-thin tail sits near 7%. Anything above a
    // quarter of the universe returning nothing is not a tail.
    private const double BarrenUniverseShareForWarning = 0.25;

    // Key statistics + company profile: two Yahoo calls per stock, so it runs in bounded batches
    // whose per-listing stamps survive restarts.
    private async Task ImportEnrichment(
        List<PriceSeriesTarget> crawlOrder,
        CancellationToken cancellationToken,
        int maximumBatchSize = int.MaxValue
    )
    {
        var interval = TimeSpan.FromHours(Math.Max(0, _scraperOptions.EnrichmentIntervalHours));
        var selection = SelectEnrichmentBatch(
            crawlOrder,
            DateTime.UtcNow,
            interval,
            Math.Min(maximumBatchSize, Math.Max(1, _scraperOptions.EnrichmentBatchSize))
        );
        HasEnrichmentBacklog = selection.Remaining > 0;
        if (selection.Targets.Count == 0)
            return;

        _logger.LogInformation(
            "Enriching {Count} due stocks; {Remaining} will continue in a later batch",
            selection.Targets.Count,
            selection.Remaining
        );

        foreach (var target in selection.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await EnrichTarget(target, cancellationToken);
        }
    }

    internal static (List<PriceSeriesTarget> Targets, int Remaining) SelectEnrichmentBatch(
        IReadOnlyCollection<PriceSeriesTarget> targets,
        DateTime now,
        TimeSpan interval,
        int batchSize
    )
    {
        var cutoff = now - interval;
        var due = targets
            .Where(target =>
                target.IsPrimary
                && (
                    target.YahooEnrichmentAttemptedAt == null
                    || target.YahooEnrichmentAttemptedAt <= cutoff
                )
            )
            .OrderBy(target => target.YahooEnrichmentAttemptedAt ?? DateTime.MinValue)
            .ThenBy(target => target.Ticker, StringComparer.Ordinal)
            .ThenBy(target => target.EquityIssuerId)
            .ToList();
        var batch = due.Take(Math.Max(1, batchSize)).ToList();
        return (batch, due.Count - batch.Count);
    }

    private async Task EnrichTarget(PriceSeriesTarget target, CancellationToken cancellationToken)
    {
        var ticker = target.ProviderSymbol ?? target.Ticker;

        try
        {
            await SyncKeyStatistics(target, cancellationToken);
            await SyncCompanyProfile(target, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch enrichment for {Ticker}, skipping", ticker);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error enriching {Ticker}", ticker);
            await _errorReporter.Report(ErrorSource.YahooPriceScraper, $"Enrich({ticker})", ex);
        }

        // A venue target stamps under the directory-identity lock, which a long reference pass can
        // hold past the command timeout; that failure costs this target its stamp, not the batch.
        try
        {
            await StampEnrichmentAttempt(target, DateTime.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stamping the enrichment attempt for {Ticker}", ticker);
            await _errorReporter.Report(
                ErrorSource.YahooPriceScraper,
                $"StampEnrichmentAttempt({ticker})",
                ex
            );
        }
    }

    private async Task StampEnrichmentAttempt(
        PriceSeriesTarget target,
        DateTime attemptedAt,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        await using var transaction = await stockRepo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var lockedSeries = await LockPriceSeries(stockRepo, target, cancellationToken);
        if (lockedSeries is not { IsPrimary: true })
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        lockedSeries.Value.Stock.Presentation.Listing.YahooEnrichmentAttemptedAt = attemptedAt;
        if (
            !await SaveStockChanges(
                stockRepo,
                target.EquityIssuerId,
                target.Ticker,
                cancellationToken
            )
        )
            return;
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task StampPriceSyncAttempt(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            await listings.StampPriceSyncAttempt(
                target.EquityListingId,
                target.MarketIdentifierCode,
                target.Ticker,
                DateTime.UtcNow,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Error stamping the price sync attempt for {Ticker}",
                target.ProviderSymbol
            );
        }
    }

    // A failed fetch is still an attempt: an unserved venue symbol would otherwise refetch from the floor every cycle.
    private async Task StampFailedAttempt(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        if (target.IsHistorical)
            await StampHistoricalBackfillAttempt(target, cancellationToken);
        if (!target.IsUs)
            await StampPriceSyncAttempt(target, cancellationToken);
    }

    // The provider does not know this US symbol, or serves no bar for it. The stamp lets the crawl
    // ask it weekly instead of every cycle; it is ignored once the series has a recent stored bar.
    private async Task StampUsSymbolNotFound(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        if (!target.IsUs || target.IsHistorical)
            return;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
            var now = DateTime.UtcNow;
            await listings.StampUsPriceSyncAttempt(
                target.EquityListingId,
                target.Ticker,
                now,
                DateOnly.FromDateTime(now).AddDays(-NewSymbolGraceDays),
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Error stamping the not-found price attempt for {Ticker}",
                target.Ticker
            );
        }
    }

    private async Task StampHistoricalBackfillAttempt(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        await using var transaction = await stockRepo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var lockedSeries = await LockPriceSeries(
            stockRepo,
            target,
            cancellationToken,
            admitForeignSymbolClaim: true
        );
        if (lockedSeries?.HistoricalListing == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        lockedSeries.Value.HistoricalListing.HistoricalPriceBackfillAttemptedAt = DateTime.UtcNow;
        await stockRepo.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    // A stock whose newest stored bar is within this many calendar days is treated as actively
    // trading and belongs to the daily working set. Comfortably clears a long weekend plus a
    // holiday, so a healthy stock can never fall out of the set just because the market was shut.
    private const int ActivelyTradedWindowDays = 10;

    // Orders the crawl: current listings before historical recovery targets; inside each
    // partition, actively-traded stocks lead stalest-first and long-dormant or never-synced stocks
    // follow stalest-first.
    //
    // Plain stalest-first is the obvious order and it was actively harmful. Sorting the whole
    // universe by last stored date puts the stocks that will never return data — delisted tickers,
    // bankruptcy-suffixed symbols, expired warrants, foreign OTC lines Yahoo does not serve — at
    // the front of EVERY cycle, because "no data for months" sorts as "stalest". They cost a call
    // each, yield nothing, and are re-paid on the next cycle: in production 617 such stocks sat
    // ahead of the 5,484 that were merely missing the previous session's bar, so the lane spent its
    // first ~23 minutes on hopeless work while the whole site showed a stale close.
    //
    // Splitting on recency fixes that without reintroducing starvation, which is what stalest-first
    // was guarding against. The dormant tail still runs every cycle, just second — and once the
    // working set is current it costs nearly nothing to walk (the settled-trading-day gate skips an
    // up-to-date stock without any Yahoo call), so the tail gets almost the entire cycle anyway.
    private async Task<List<PriceSeriesTarget>> OrderByCrawlPriority(
        List<PriceSeriesTarget> targets,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var rows = await prices
            .GetLastBars([.. targets.Select(target => target.EquityListingId).Distinct()])
            .ToListAsync(cancellationToken);
        var lastDates = rows.Where(row => row.Date != null)
            .ToDictionary(row => row.EquityListingId, row => row.Date.GetValueOrDefault());

        var now = DateTime.UtcNow;
        var due = targets
            .Where(target =>
                !IsNotFoundBackedOff(
                    target,
                    lastDates.TryGetValue(target.EquityListingId, out var lastDate)
                        ? lastDate
                        : null,
                    now
                )
            )
            .ToList();
        return BuildCrawlOrder(due, lastDates, DateOnly.FromDateTime(now));
    }

    // A symbol the directory listed this recently keeps the normal cadence: the provider adds a
    // new listing or a changed ticker within days, and its first history must not wait a week.
    internal const int NewSymbolGraceDays = 14;

    // How long a US symbol the provider answered "not found" for waits before the next ask.
    internal static readonly TimeSpan NotFoundRetryInterval = TimeSpan.FromDays(7);

    // Several hundred live US symbols are unknown to the provider (unsponsored receipts, lines
    // that stopped trading, a ticker it has not picked up yet). Asked every cycle they cost
    // thousands of requests a day from the budget the venue closes share. A series with a recent
    // stored bar is never held back: its bars come from elsewhere and the provider may serve it.
    internal static bool IsNotFoundBackedOff(
        PriceSeriesTarget target,
        DateOnly? lastStoredBar,
        DateTime now
    ) =>
        target.IsUs
        && !target.IsHistorical
        && target.YahooPriceSyncAttemptedAt is { } notFoundAt
        && notFoundAt > now - NotFoundRetryInterval
        && (
            lastStoredBar == null
            || lastStoredBar < DateOnly.FromDateTime(now).AddDays(-ActivelyTradedWindowDays)
        );

    // Pure so the priority rule is pinnable in tests without a database.
    internal static List<PriceSeriesTarget> BuildCrawlOrder(
        IReadOnlyCollection<PriceSeriesTarget> targets,
        IReadOnlyDictionary<Guid, DateOnly> lastDates,
        DateOnly today
    )
    {
        var activeSince = today.AddDays(-ActivelyTradedWindowDays);

        return targets
            .Select(target => new
            {
                Target = target,
                LastDate = lastDates.TryGetValue(target.EquityListingId, out var lastDate)
                    ? lastDate
                    : DateOnly.MinValue,
            })
            // Current listings lead every historical recovery target. Within each partition,
            // false (0) sorts before true (1), so the actively-traded group leads.
            .OrderBy(x => x.Target.IsHistorical)
            .ThenBy(x => x.LastDate < activeSince)
            .ThenBy(x => x.LastDate)
            .ThenBy(x => x.Target.Ticker, StringComparer.Ordinal)
            .ThenBy(x => x.Target.EquityListingId)
            .Select(x => x.Target)
            .ToList();
    }

    // Re-syncs the full price history of every exact listed series with an effective, unreconciled
    // split or dividend, capped per cycle. Future actions remain pending until the first settled
    // day after their action date. Copy the provider response instead of deriving adjustment ratios.
    private async Task ReconcilePendingCorporateActions(
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        await RequeueStampedSplitBasisMismatches(today, cancellationToken);

        var floor = PriceHistoryFloor();
        PendingPriceReconciliationSelection selection;
        using (var scope = _scopeFactory.CreateScope())
        {
            var manager =
                scope.ServiceProvider.GetRequiredService<CorporateActionPriceReconciliationManager>();
            selection = await manager.SelectPendingSeries(
                _workerOptions.MaxCorporateActionPriceReconciliationsPerCycle,
                today,
                floor,
                cancellationToken
            );
        }

        if (selection.Series.Count == 0)
            return;

        _logger.LogInformation(
            "Re-syncing full price history for {Count} listed series with pending corporate actions",
            selection.Series.Count
        );
        if (selection.Skipped > 0)
            _logger.LogInformation(
                "{Remaining} more listed series with pending corporate actions exceed the per-cycle cap "
                    + "and will be reconciled on a later cycle",
                selection.Skipped
            );

        foreach (var series in selection.Series)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await ReconcileStock(series, floor, today, cancellationToken, DateTime.UtcNow);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch full history for {Ticker}; leaving its corporate actions pending",
                    series.ListedTicker
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Shutdown, not a per-stock fault — rethrow so the worker's cancellation
                // handling sees it instead of recording a phantom error row per deploy.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error reconciling full price history for {Ticker}",
                    series.ListedTicker
                );
                await _errorReporter.Report(
                    ErrorSource.YahooPriceScraper,
                    $"ReconcilePendingCorporateActions({series.ListedTicker})",
                    ex
                );
            }
        }
    }

    internal async Task ReconcileStock(
        PendingPriceReconciliationSeries selectedSeries,
        DateOnly floor,
        DateOnly today,
        CancellationToken cancellationToken,
        DateTime? asOfUtc = null
    )
    {
        PriceSeriesTarget target;
        using (var identityScope = _scopeFactory.CreateScope())
        {
            EquityIssuerRepository stockRepository =
                identityScope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            EquityIssuer stock = await stockRepository
                .GetAll()
                .FirstOrDefaultAsync(
                    candidate => candidate.Id == selectedSeries.EquityIssuerId,
                    cancellationToken
                );
            var listing = stock
                ?.Securities.SelectMany(security => security.Listings)
                .SingleOrDefault(candidate => candidate.Id == selectedSeries.EquityListingId);
            if (listing == null || listing.Ticker != selectedSeries.ListedTicker)
                return;
            var evidence =
                listing.MarketCountryCode == "US"
                    ? await stockRepository
                        .GetDelistedListings()
                        .FirstOrDefaultAsync(
                            row =>
                                row.EquityIssuerId == stock.Id
                                && row.ListedTicker == selectedSeries.ListedTicker,
                            cancellationToken
                        )
                    : null;
            target = new PriceSeriesTarget(
                listing.Ticker,
                stock.Id,
                listing.Id,
                IsPrimary: listing.MarketCountryCode == "US"
                    && stock.Presentation?.EquityListingId == listing.Id,
                IsHistorical: evidence != null,
                HistoryEndDate: evidence?.DelistedOn,
                HistoricalEvidenceId: evidence?.Id,
                MarketCountryCode: listing.MarketCountryCode,
                MarketIdentifierCode: listing.MarketIdentifierCode,
                Isin: listing.Security.Isin,
                TradingCurrency: listing.TradingCurrency,
                QuoteUnitMultiplier: listing.QuoteUnitMultiplier,
                EquitySecurityId: listing.EquitySecurityId,
                IsExchangeTradedFund: listing.Security.SecurityType
                    == EquitySecurityKind.ExchangeTradedFund
            );
            if (
                !IsCatalogMarket(target)
                || !YahooListingSource.MatchesListing(target, listing)
                || !await HasCurrentIdentity(stockRepository, target, cancellationToken)
            )
                return;
        }

        // A replacement must admit the same settled venue session as the forward writer,
        // or reconciliation after close would erase the newly stored current-day bar.
        if (asOfUtc is { } now && !target.IsUs && !target.IsHistorical)
            today = YahooListingSource.SettledBefore(target, now);
        var historyEndDate = target.HistoryEndDate ?? today;
        if (target.IsHistorical)
        {
            await PurgePricesAfterHistoricalCutoff(target, cancellationToken);
            if (historyEndDate < floor || await RefuseForeignSymbolClaim(target, cancellationToken))
                return;
        }

        var settledBefore = target.IsHistorical ? historyEndDate.AddDays(1) : today;
        var chartData = await _yahooClient.GetChart(target.ProviderSymbol, floor, historyEndDate);
        if (!await CaptureQuotationBasis(target, chartData.SourceIdentity, cancellationToken))
            return;
        await CaptureSplits(target, chartData.Splits, cancellationToken);

        // A delisted/unresolved ticker returns no prices. Do NOT wipe the existing series in that
        // case — leave the split pending so a later run or another source can handle it.
        if (chartData.Prices.Count == 0)
        {
            _logger.LogWarning(
                "Yahoo returned no prices for {Ticker}; keeping existing rows and leaving its corporate actions pending",
                target.Ticker
            );
            return;
        }

        var responseBoundaries = selectedSeries
            .Splits.Select(split => new SplitBasisDefinition(
                split.EffectiveDate,
                split.Numerator,
                split.Denominator
            ))
            .Concat(
                chartData.Splits.Select(split => new SplitBasisDefinition(
                    split.Date,
                    split.Numerator,
                    split.Denominator
                ))
            );

        var replaced = await ReplaceStoredPrices(
            target,
            floor,
            historyEndDate,
            settledBefore,
            chartData.Prices,
            responseBoundaries,
            cancellationToken
        );
        if (!replaced)
            return;

        // Dividends that still exactly match this response can be marked from the same fetch; a
        // concurrent restatement remains pending because the manager revalidates the locked row.
        var capturedDividends = await CaptureDividends(target, chartData, cancellationToken);

        // A serve ending before a split, or still jumping by its ratio near the effective date, cannot
        // certify its basis; the fair queue retries it. The replacement restated chartData.Prices in place.
        var certifiableSeries = selectedSeries with
        {
            Splits = CertifiableSplits(selectedSeries.Splits, chartData.Prices),
        };
        var heldSplits = selectedSeries.Splits.Except(certifiableSeries.Splits).ToList();
        if (heldSplits.Count > 0)
        {
            _logger.LogWarning(
                "Provider history for {Ticker} cannot yet certify split(s) effective {EffectiveDates}: it ends before them or still crosses price bases near them; keeping them pending",
                target.Ticker,
                string.Join(", ", heldSplits.Select(split => split.EffectiveDate))
            );
        }
        var lastServedDate = chartData.Prices.Max(price => price.Date);
        DateOnly? servedThrough = ReadsDividendEvents(target, chartData) ? lastServedDate : null;

        // A split changes the share base, so refresh the authoritative current share count +
        // market cap by refetch, not arithmetic (#2879). A dividend-only price reconciliation is
        // complete after the atomic history replacement and must not depend on unrelated
        // quote-summary or EDGAR enrichment succeeding. A provider that has not served a split's
        // first post-effective bar is serving pre-split key statistics too.
        if (
            !target.IsHistorical
            && selectedSeries.Splits.Any(split => split.EffectiveDate <= lastServedDate)
        )
            await SyncKeyStatistics(target, cancellationToken);

        using var scope = _scopeFactory.CreateScope();
        var manager =
            scope.ServiceProvider.GetRequiredService<CorporateActionPriceReconciliationManager>();
        var stamped = target.IsHistorical
            ? await manager.StampAppliedHistorical(
                certifiableSeries,
                capturedDividends,
                settledBefore,
                DateTime.UtcNow,
                target.HistoricalEvidenceId!.Value,
                target.HistoryEndDate!.Value,
                cancellationToken,
                servedThrough: servedThrough
            )
            : await manager.StampApplied(
                certifiableSeries,
                capturedDividends,
                settledBefore,
                DateTime.UtcNow,
                expectedActive: true,
                expectedDelistedOn: null,
                cancellationToken: cancellationToken,
                servedThrough: servedThrough
            );
        _logger.LogInformation(
            "Reconciled {Ticker}: replaced stored price history and stamped {Count} corporate action(s) applied",
            target.Ticker,
            stamped
        );
    }

    // The full history just stored is this response, so the dividends it served are reconciled by
    // construction; stamping them here keeps a first history out of the reconcile queue. Splits stay
    // with the reconcile, which certifies their basis.
    private async Task StampServedDividends(
        PriceSeriesTarget target,
        IReadOnlyCollection<CapturedDividend> servedDividends,
        DateOnly settledBefore,
        CancellationToken cancellationToken
    )
    {
        if (
            servedDividends.Count == 0
            || (target.IsHistorical && target.HistoricalEvidenceId == null)
        )
            return;
        var series = new PendingPriceReconciliationSeries(
            target.EquityIssuerId,
            target.Ticker,
            [],
            [],
            target.EquityListingId
        );
        using var scope = _scopeFactory.CreateScope();
        var manager =
            scope.ServiceProvider.GetRequiredService<CorporateActionPriceReconciliationManager>();
        if (target.IsHistorical)
            await manager.StampAppliedHistorical(
                series,
                servedDividends,
                settledBefore,
                DateTime.UtcNow,
                target.HistoricalEvidenceId.Value,
                target.HistoryEndDate!.Value,
                cancellationToken
            );
        else
            await manager.StampApplied(
                series,
                servedDividends,
                settledBefore,
                DateTime.UtcNow,
                expectedActive: true,
                expectedDelistedOn: null,
                cancellationToken: cancellationToken
            );
    }

    private async Task RequeueStampedSplitBasisMismatches(
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var splitRepository = scope.ServiceProvider.GetRequiredService<StockSplitRepository>();
        EquityDailyStockPriceRepository priceRepository =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var appliedSince = DateTime.UtcNow.AddDays(-AppliedSplitBasisAuditLookbackDays);
        var catalogMics = EquityMarketCatalog
            .All.Where(market => market.YahooSuffix != null && market.YahooExchangeCode != null)
            .SelectMany(market => market.MarketIdentifierCodes)
            .ToList();

        var identityRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var identifiedListings = identityRepository
            .GetSecurities()
            .SelectMany(security => security.Listings)
            .WithDirectoryInstrumentIdentity();
        var auditedSplits = splitRepository
            .GetAll()
            .Where(split =>
                split.PriceAdjustmentAppliedTime >= appliedSince
                && split.EquityListingId != null
                && (
                    split.Listing.MarketCountryCode == "US"
                    || catalogMics.Contains(split.Listing.MarketIdentifierCode)
                        && identifiedListings.Any(listing => listing.Id == split.EquityListingId)
                )
                && split.EffectiveDate < today
                && split.Numerator > 0m
                && split.Denominator > 0m
                && (
                    split.Numerator / split.Denominator <= MaterialSplitRatioFloor
                    || split.Numerator / split.Denominator >= MaterialSplitRatioCeiling
                )
            );
        var boundaries = await auditedSplits
            .Select(split => new AppliedSplitBoundary(
                split.Id,
                split.PriceAdjustmentAppliedTime!.Value,
                split.EffectiveDate,
                split.Numerator,
                split.Denominator,
                priceRepository
                    .GetAllSeries()
                    .Where(price =>
                        price.EquityListingId == split.EquityListingId
                        && price.Date < split.EffectiveDate
                    )
                    .OrderByDescending(price => price.Date)
                    .Select(price => (decimal?)price.Close)
                    .FirstOrDefault(),
                priceRepository
                    .GetAllSeries()
                    .Where(price =>
                        price.EquityListingId == split.EquityListingId
                        && price.Date >= split.EffectiveDate
                    )
                    .OrderBy(price => price.Date)
                    .Select(price => (decimal?)price.Close)
                    .FirstOrDefault()
            ))
            .ToListAsync(cancellationToken);
        if (boundaries.Count == 0)
            return;
        var auditedIds = boundaries.Select(boundary => boundary.SplitId).ToList();

        var leadDays = SplitEvents.SameEventWindowDays + SplitAuditPredecessorSlackDays;
        var trailDays = SplitEvents.SameEventWindowDays;
        var tradedBars = (
            await splitRepository
                .GetAll()
                .Where(split => auditedIds.Contains(split.Id))
                .SelectMany(split =>
                    priceRepository
                        .GetAllSeries()
                        .Where(price =>
                            price.EquityListingId == split.EquityListingId
                            && price.Volume > 0
                            && price.Date >= split.EffectiveDate.AddDays(-leadDays)
                            && price.Date <= split.EffectiveDate.AddDays(trailDays)
                        )
                        .Select(price => new
                        {
                            SplitId = split.Id,
                            price.Date,
                            price.Close,
                            price.Volume,
                        })
                )
                .ToListAsync(cancellationToken)
        ).ToLookup(bar => bar.SplitId, bar => (bar.Date, bar.Close, bar.Volume));

        // The straddling pair is still checked over every stored bar; the window adds traded pairs only.
        var invalidMarkers = boundaries
            .Where(boundary =>
                IsSplitBoundaryDiscontinuous(
                    boundary.CloseBefore,
                    boundary.CloseAfter,
                    boundary.Numerator,
                    boundary.Denominator
                )
                || HasSplitBasisJumpNearEffectiveDate(
                    tradedBars[boundary.SplitId],
                    boundary.EffectiveDate,
                    boundary.Numerator,
                    boundary.Denominator
                )
            )
            .Select(boundary => new AppliedSplitMarkerSnapshot(
                boundary.SplitId,
                boundary.AppliedTime
            ))
            .ToList();
        if (invalidMarkers.Count == 0)
            return;

        var manager =
            scope.ServiceProvider.GetRequiredService<CorporateActionPriceReconciliationManager>();
        var requeued = await manager.RequeueAppliedSplits(invalidMarkers, cancellationToken);
        _logger.LogWarning(
            "Requeued {Count} split reconciliation marker(s) whose stored history still crossed price bases",
            requeued
        );
    }

    // Accepts a fetched history only when it sits on one split basis, restating it first when the
    // authoritative captured ratio explains the jump. Yahoo can serve an unrestated history for
    // days after a split becomes effective; waiting for it froze the whole series (no new bars,
    // no rebase) for exactly the names customers are watching. The restatement is deterministic
    // arithmetic off the captured ratio — never an inference — because it only fires when the
    // observed boundary jump already matches that ratio.
    private bool TryPutHistoryOnSingleSplitBasis(
        string ticker,
        List<HistoricalPrice> prices,
        IReadOnlyCollection<SplitBasisDefinition> splits,
        IReadOnlyCollection<SplitBasisDefinition> superseded,
        DateOnly today
    )
    {
        var invalid = splits
            .Where(split =>
                split.EffectiveDate <= today && (split.Numerator <= 0m || split.Denominator <= 0m)
            )
            .Select(split => (SplitBasisDefinition?)split)
            .FirstOrDefault();
        if (invalid.HasValue)
        {
            var boundary = invalid.Value;
            _logger.LogWarning(
                "Refusing full history for {Ticker}: captured split {EffectiveDate} has invalid ratio {Numerator}:{Denominator}",
                ticker,
                boundary.EffectiveDate,
                boundary.Numerator,
                boundary.Denominator
            );
            return false;
        }

        var reversed = ReverseSupersededSplits(prices, superseded, today);
        if (reversed > 0)
        {
            _logger.LogWarning(
                "Reversed {Count} split(s) in {Ticker}'s fetched history that a higher-precedence source defines differently",
                reversed,
                ticker
            );
        }

        var restated = RestateHistoryAcrossKnownSplits(prices, splits, today);
        if (restated > 0)
        {
            _logger.LogWarning(
                "Restated {Ticker}'s fetched history across {Count} captured split boundary(ies) the provider had not adjusted yet",
                ticker,
                restated
            );
        }

        return !ShouldRejectSplitBearingHistory(ticker, prices, splits);
    }

    // Puts the segment before each straddled effective split onto the post-split basis: prices
    // scale by denominator/numerator and volumes by numerator/denominator, exactly cancelling the
    // boundary jump. A boundary is restated ONLY when its observed jump matches the captured
    // ratio — restating on the ratio alone would double-apply a split the provider had already
    // adjusted, and a future (announced) split must never restate anything.
    internal static int RestateHistoryAcrossKnownSplits(
        List<HistoricalPrice> prices,
        IEnumerable<SplitBasisDefinition> splits,
        DateOnly today
    )
    {
        var restated = 0;
        foreach (var split in splits.OrderByDescending(split => split.EffectiveDate))
        {
            if (split.EffectiveDate > today || split.Numerator <= 0m || split.Denominator <= 0m)
                continue;
            if (
                !HasSplitBasisDiscontinuity(
                    prices,
                    split.EffectiveDate,
                    split.Numerator,
                    split.Denominator
                )
            )
                continue;

            var priceFactor = split.Denominator / split.Numerator;
            var volumeFactor = split.Numerator / split.Denominator;
            foreach (var price in prices)
            {
                if (price.Date >= split.EffectiveDate)
                    continue;

                price.Open = Math.Round(price.Open * priceFactor, 4);
                price.High = Math.Round(price.High * priceFactor, 4);
                price.Low = Math.Round(price.Low * priceFactor, 4);
                price.Close = Math.Round(price.Close * priceFactor, 4);
                price.AdjustedClose = Math.Round(price.AdjustedClose * priceFactor, 4);
                price.Volume = (long)Math.Round(price.Volume * volumeFactor);
            }

            restated++;
        }

        return restated;
    }

    // Yahoo serves its history adjusted for every event it lists, including a definition the
    // higher source revised (MGN's withdrawn 1:40 nine days before the executed 1:30). Where it
    // applied one that never traded, the bars before its date sit the ratio's reciprocal away from
    // the bars after, the inverse of an unadjusted split's jump; the segment before is put back by
    // the ratio. Only that observed jump reverses anything, as a restatement never fires on the
    // ratio alone: a stale event the serve did not apply is left as served.
    internal static int ReverseSupersededSplits(
        List<HistoricalPrice> prices,
        IEnumerable<SplitBasisDefinition> superseded,
        DateOnly today
    )
    {
        var reversed = 0;
        foreach (var split in superseded.OrderByDescending(split => split.EffectiveDate))
        {
            if (split.EffectiveDate > today || split.Numerator <= 0m || split.Denominator <= 0m)
                continue;
            var (closeBefore, closeAfter) = StraddlingCloses(prices, split.EffectiveDate);
            if (
                !IsSplitBoundaryDiscontinuous(
                    closeAfter,
                    closeBefore,
                    split.Numerator,
                    split.Denominator
                )
            )
                continue;

            var priceFactor = split.Numerator / split.Denominator;
            var volumeFactor = split.Denominator / split.Numerator;
            foreach (var price in prices)
            {
                if (price.Date >= split.EffectiveDate)
                    continue;

                price.Open = Math.Round(price.Open * priceFactor, 4);
                price.High = Math.Round(price.High * priceFactor, 4);
                price.Low = Math.Round(price.Low * priceFactor, 4);
                price.Close = Math.Round(price.Close * priceFactor, 4);
                price.AdjustedClose = Math.Round(price.AdjustedClose * priceFactor, 4);
                price.Volume = (long)Math.Round(price.Volume * volumeFactor);
            }

            reversed++;
        }

        return reversed;
    }

    // The splits a replacement history can actually certify: the serve must reach the effective
    // date (an earlier-ending serve passes the boundary check vacuously), and no stored traded pair
    // near it may still jump by the ratio (a mixed-basis serve passes the straddling pair alone).
    internal static IReadOnlyList<PendingSplitSnapshot> CertifiableSplits(
        IReadOnlyList<PendingSplitSnapshot> splits,
        IReadOnlyCollection<HistoricalPrice> servedPrices
    )
    {
        var lastServedDate = servedPrices.Max(price => price.Date);
        var servedBars = servedPrices
            .Where(price => !HasOverflowPrice(price) && !IsInvalidOhlc(price))
            .Select(price => (price.Date, price.Close, price.Volume))
            .ToList();
        return splits
            .Where(split =>
                split.EffectiveDate <= lastServedDate
                && !HasSplitBasisJumpNearEffectiveDate(
                    servedBars,
                    split.EffectiveDate,
                    split.Numerator,
                    split.Denominator
                )
            )
            .ToList();
    }

    // Providers date a split a session off and serve mixed bases for days around it, so any traded
    // pair within the same-event window that jumps by the ratio, in either direction, is a basis break.
    // Zero-volume bars carry stale quotes and are skipped.
    internal static bool HasSplitBasisJumpNearEffectiveDate(
        IEnumerable<(DateOnly Date, decimal Close, long Volume)> bars,
        DateOnly effectiveDate,
        decimal numerator,
        decimal denominator
    )
    {
        var windowStart = effectiveDate.AddDays(-SplitEvents.SameEventWindowDays);
        var windowEnd = effectiveDate.AddDays(SplitEvents.SameEventWindowDays);
        decimal? previousClose = null;
        foreach (
            var bar in bars.Where(bar => bar.Volume > 0 && bar.Close > 0m && bar.Date <= windowEnd)
                .OrderBy(bar => bar.Date)
        )
        {
            if (
                bar.Date >= windowStart
                && (
                    IsSplitBoundaryDiscontinuous(previousClose, bar.Close, numerator, denominator)
                    || IsSplitBoundaryDiscontinuous(
                        bar.Close,
                        previousClose,
                        numerator,
                        denominator
                    )
                )
            )
                return true;
            previousClose = bar.Close;
        }

        return false;
    }

    private bool ShouldRejectSplitBearingHistory(
        string ticker,
        IReadOnlyCollection<HistoricalPrice> prices,
        IEnumerable<SplitBasisDefinition> splits
    )
    {
        foreach (var split in splits)
        {
            if (
                !HasSplitBasisDiscontinuity(
                    prices,
                    split.EffectiveDate,
                    split.Numerator,
                    split.Denominator
                )
            )
                continue;

            _logger.LogWarning(
                "Yahoo full history for {Ticker} still straddles split {EffectiveDate} ({Numerator}:{Denominator}); keeping the existing series and the action pending",
                ticker,
                split.EffectiveDate,
                split.Numerator,
                split.Denominator
            );
            return true;
        }

        return false;
    }

    internal static bool HasSplitBasisDiscontinuity(
        IReadOnlyCollection<HistoricalPrice> prices,
        DateOnly effectiveDate,
        decimal numerator,
        decimal denominator
    )
    {
        var (closeBefore, closeAfter) = StraddlingCloses(prices, effectiveDate);
        return IsSplitBoundaryDiscontinuous(closeBefore, closeAfter, numerator, denominator);
    }

    private static (decimal? Before, decimal? After) StraddlingCloses(
        IReadOnlyCollection<HistoricalPrice> prices,
        DateOnly effectiveDate
    ) =>
        (
            prices
                .Where(price => price.Date < effectiveDate)
                .OrderByDescending(price => price.Date)
                .Select(price => (decimal?)price.Close)
                .FirstOrDefault(),
            prices
                .Where(price => price.Date >= effectiveDate)
                .OrderBy(price => price.Date)
                .Select(price => (decimal?)price.Close)
                .FirstOrDefault()
        );

    internal static bool IsSplitBoundaryDiscontinuous(
        decimal? closeBefore,
        decimal? closeAfter,
        decimal numerator,
        decimal denominator
    )
    {
        if (
            closeBefore is not > 0m
            || closeAfter is not > 0m
            || numerator <= 0m
            || denominator <= 0m
        )
            return false;

        var splitRatio = numerator / denominator;
        if (splitRatio > MaterialSplitRatioFloor && splitRatio < MaterialSplitRatioCeiling)
            return false;

        var observedRatio = closeBefore.Value / closeAfter.Value;
        return Math.Abs(observedRatio - splitRatio) / splitRatio <= SplitRatioMatchTolerance;
    }

    // Transactionally swaps a stock's stored rows in the authoritative replacement window for the
    // fresh provider-served series. Returns false without touching the stored rows when there is
    // nothing usable to store
    // (all rows overflowed the numeric ceiling, or the parent CommonStock was removed) so a stock
    // is never left with an empty series.
    private async Task<bool> ReplaceStoredPrices(
        PriceSeriesTarget target,
        DateOnly floor,
        DateOnly replaceThrough,
        DateOnly settledBefore,
        List<HistoricalPrice> prices,
        IEnumerable<SplitBasisDefinition> responseBoundaries,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var splitRepo = scope.ServiceProvider.GetRequiredService<StockSplitRepository>();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        return await ReplaceValidatedPriceRows(
            repo,
            stockRepo,
            splitRepo,
            target,
            floor,
            replaceThrough,
            settledBefore,
            prices,
            responseBoundaries,
            cancellationToken
        );
    }

    // Full-history basis validation and replacement share the same parent-row lock and transaction.
    // Split capture takes that lock too, so no effective boundary or primary designation can change
    // between the applicable-split read and the final row swap.
    private async Task<bool> ReplaceValidatedPriceRows(
        EquityDailyStockPriceRepository repo,
        EquityIssuerRepository stockRepo,
        StockSplitRepository splitRepo,
        PriceSeriesTarget target,
        DateOnly floor,
        DateOnly replaceThrough,
        DateOnly settledBefore,
        List<HistoricalPrice> prices,
        IEnumerable<SplitBasisDefinition> responseBoundaries,
        CancellationToken cancellationToken
    )
    {
        if (prices.Count == 0)
            return false;

        await using var transaction = await repo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        try
        {
            var lockedSeries = await LockPriceSeries(stockRepo, target, cancellationToken);
            if (lockedSeries is not LockedPriceSeries currentSeries)
            {
                await transaction.RollbackAsync(cancellationToken);
                _logger.LogWarning(
                    "Skipping full-history replacement for {Ticker}: it no longer belongs to EquityIssuer {Id}",
                    target.Ticker,
                    target.EquityIssuerId
                );
                return false;
            }

            var recordedSymbolListingId = target.IsUs
                ? await stockRepo.GetEquityListingId(target.EquityIssuerId, target.Ticker)
                : target.EquityListingId;
            var priceListingId = target.EquityListingId;
            if (recordedSymbolListingId != priceListingId)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
            // Another price worker can cross the local settlement boundary while this fetch is
            // in flight. Keep the complete newer series and retry with a current response rather
            // than mixing its new session with a replacement fetched on the previous basis.
            if (
                !target.IsUs
                && !target.IsHistorical
                && await repo.GetByListing(priceListingId)
                    .AnyAsync(row => row.Date >= settledBefore, cancellationToken)
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
            var firstPriceDate = prices.Min(price => price.Date);
            var unresolvedSplits = await splitRepo
                .GetEffectiveByStock(target.EquityIssuerId, settledBefore)
                .Where(split =>
                    split.PriceSeriesTicker == null && split.EffectiveDate > firstPriceDate
                )
                .Select(split => new
                {
                    split.Id,
                    split.EquityListingId,
                    Boundary = new SplitBasisDefinition(
                        split.EffectiveDate,
                        split.Numerator,
                        split.Denominator,
                        split.Source
                    ),
                })
                .ToListAsync(cancellationToken);
            var capturedBoundaries = await splitRepo
                .GetEffectiveByStock(target.EquityIssuerId, settledBefore)
                .Where(split =>
                    split.EquityListingId == priceListingId
                    || target.IsUs
                        && split.EquityListingId == null
                        && recordedSymbolListingId == priceListingId
                        && split.PriceSeriesTicker == target.Ticker
                )
                .Select(split => new SplitBasisDefinition(
                    split.EffectiveDate,
                    split.Numerator,
                    split.Denominator,
                    split.Source
                ))
                .ToListAsync(cancellationToken);
            var seriesBoundaries = responseBoundaries.ToList();
            if (target.IsUs && unresolvedSplits.Any(split => split.EquityListingId == null))
            {
                var settled = await SettleUnattributedSplits(
                    repo,
                    stockRepo,
                    splitRepo,
                    target,
                    settledBefore,
                    prices,
                    [.. capturedBoundaries, .. seriesBoundaries],
                    cancellationToken
                );
                unresolvedSplits.RemoveAll(split => settled.Contains(split.Id));
            }
            if (
                unresolvedSplits.Any(split =>
                    target.IsUs
                    || split.EquityListingId != null
                    || !IsStatedBySeries(
                        split.Boundary,
                        capturedBoundaries.Concat(seriesBoundaries)
                    )
                )
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                _logger.LogWarning(
                    "Cannot replace {Ticker} history while captured split source identity is unresolved",
                    target.Ticker
                );
                return false;
            }
            if (
                !TryResolveSplitBoundaries(
                    target.Ticker,
                    capturedBoundaries,
                    seriesBoundaries,
                    out var boundaries,
                    out var superseded
                )
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
            if (
                !TryPutHistoryOnSingleSplitBasis(
                    target.Ticker,
                    prices,
                    boundaries,
                    superseded,
                    settledBefore
                )
            )
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            var freshRows = MapFreshRows(
                target.EquityListingId,
                prices,
                target.Ticker,
                settledBefore
            );
            if (freshRows.Count == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                _logger.LogWarning(
                    "No storable prices for {Ticker} after the numeric range guard; keeping existing rows",
                    target.Ticker
                );
                return false;
            }

            await ReplaceLockedPriceRows(
                repo,
                stockRepo,
                target,
                floor,
                replaceThrough,
                freshRows,
                currentSeries,
                _logger,
                cancellationToken
            );
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    // A split captured before splits recorded their listing bounds every series of its issuer and
    // refuses every replacement, for ever. This US series' own evidence can settle one: its
    // attached row states the same event, or the provider that captured it reports no split near
    // that date any more and the fetched bars do not jump by its ratio there (an event the
    // provider withdrew). The row is removed only when every other listing of the issuer whose
    // stored bars straddle the date states the event itself; anything else keeps the refusal.
    private async Task<HashSet<Guid>> SettleUnattributedSplits(
        EquityDailyStockPriceRepository repo,
        EquityIssuerRepository stockRepo,
        StockSplitRepository splitRepo,
        PriceSeriesTarget target,
        DateOnly settledBefore,
        List<HistoricalPrice> prices,
        IReadOnlyCollection<SplitBasisDefinition> reported,
        CancellationToken cancellationToken
    )
    {
        var firstPriceDate = prices.Min(price => price.Date);
        var lastPriceDate = prices.Max(price => price.Date);
        var issuerSplits = await splitRepo
            .GetEffectiveByStock(target.EquityIssuerId, settledBefore)
            .ToListAsync(cancellationToken);
        var unattributed = issuerSplits
            .Where(split =>
                split.EquityListingId == null
                && split.PriceSeriesTicker == null
                && split.EffectiveDate > firstPriceDate
                && split.Numerator > 0m
                && split.Denominator > 0m
            )
            .ToList();
        var settled = new HashSet<Guid>();
        if (unattributed.Count == 0)
            return settled;

        var servedBars = prices
            .Where(price => !HasOverflowPrice(price) && !IsInvalidOhlc(price))
            .Select(price => (price.Date, price.Close, price.Volume))
            .ToList();
        var otherListingIds = await stockRepo
            .GetSecurities()
            .Where(security => security.EquityIssuerId == target.EquityIssuerId)
            .SelectMany(security => security.Listings)
            .Where(listing => listing.Id != target.EquityListingId)
            .Select(listing => listing.Id)
            .ToListAsync(cancellationToken);
        foreach (var split in unattributed)
        {
            var statedByOwnRow = issuerSplits.Any(row =>
                row.EquityListingId == target.EquityListingId && IsSameSplitEvent(row, split)
            );
            // The bars prove absence only where the detector can see a jump: a ratio it treats as
            // material, and traded bars on both sides of the date inside the window.
            var ratio = split.Numerator / split.Denominator;
            var windowStart = split.EffectiveDate.AddDays(-SplitEvents.SameEventWindowDays);
            var windowEnd = split.EffectiveDate.AddDays(SplitEvents.SameEventWindowDays);
            var tradedAcrossDate =
                servedBars.Any(bar =>
                    bar.Volume > 0
                    && bar.Close > 0m
                    && bar.Date >= windowStart
                    && bar.Date < split.EffectiveDate
                )
                && servedBars.Any(bar =>
                    bar.Volume > 0
                    && bar.Close > 0m
                    && bar.Date >= split.EffectiveDate
                    && bar.Date <= windowEnd
                );
            var withdrawn =
                split.Source == StockSplitSource.Yahoo
                && (ratio <= MaterialSplitRatioFloor || ratio >= MaterialSplitRatioCeiling)
                && lastPriceDate >= windowEnd
                && tradedAcrossDate
                && !reported.Any(boundary =>
                    Math.Abs(boundary.EffectiveDate.DayNumber - split.EffectiveDate.DayNumber)
                    <= SplitEvents.SameEventWindowDays
                )
                && !HasSplitBasisJumpNearEffectiveDate(
                    servedBars,
                    split.EffectiveDate,
                    split.Numerator,
                    split.Denominator
                );
            if (!statedByOwnRow && !withdrawn)
                continue;

            var boundsAnotherSeries = false;
            foreach (var listingId in otherListingIds)
            {
                if (
                    issuerSplits.Any(row =>
                        row.EquityListingId == listingId && IsSameSplitEvent(row, split)
                    )
                )
                    continue;
                var series = repo.GetByListing(listingId);
                if (
                    await series.AnyAsync(row => row.Date < split.EffectiveDate, cancellationToken)
                    && await series.AnyAsync(
                        row => row.Date >= split.EffectiveDate,
                        cancellationToken
                    )
                )
                {
                    boundsAnotherSeries = true;
                    break;
                }
            }
            if (boundsAnotherSeries)
                continue;

            splitRepo.Delete(split);
            settled.Add(split.Id);
            _logger.LogInformation(
                "Removed the unattributed {Numerator}:{Denominator} split of {EffectiveDate} for {Ticker}: {Reason}",
                split.Numerator,
                split.Denominator,
                split.EffectiveDate,
                target.Ticker,
                statedByOwnRow
                    ? "the listing's own row states the event"
                    : "the provider no longer reports it and the fetched bars do not jump by its ratio"
            );
        }
        if (settled.Count > 0)
            await splitRepo.SaveChanges();
        return settled;
    }

    private static bool IsSameSplitEvent(StockSplit row, StockSplit other) =>
        row.Numerator * other.Denominator == other.Numerator * row.Denominator
        && Math.Abs(row.EffectiveDate.DayNumber - other.EffectiveDate.DayNumber)
            <= SplitEvents.SameEventWindowDays;

    // An issuer split no listing or series claims (a legacy capture from a sibling line) is moot
    // for a venue series that states the same event itself; one it does not state may be an
    // adjustment the fetched bars lack, so it still refuses the replacement.
    private static bool IsStatedBySeries(
        SplitBasisDefinition unresolved,
        IEnumerable<SplitBasisDefinition> seriesBoundaries
    ) =>
        unresolved.Numerator > 0m
        && unresolved.Denominator > 0m
        && seriesBoundaries.Any(boundary =>
            Math.Abs(boundary.EffectiveDate.DayNumber - unresolved.EffectiveDate.DayNumber)
                <= SplitEvents.SameEventWindowDays
            && boundary.Numerator * unresolved.Denominator
                == unresolved.Numerator * boundary.Denominator
        );

    // The locked database row is the current authoritative definition, while selection and chart
    // definitions can predate a concurrent correction. Two ratios for one effective date make the
    // fetched basis ambiguous, so fail closed instead of restating with whichever ratio happens to
    // be enumerated first.
    private bool TryResolveSplitBoundaries(
        string ticker,
        IReadOnlyCollection<SplitBasisDefinition> capturedBoundaries,
        IReadOnlyCollection<SplitBasisDefinition> responseBoundaries,
        out IReadOnlyList<SplitBasisDefinition> resolved,
        out IReadOnlyList<SplitBasisDefinition> superseded
    )
    {
        // A higher-priority captured source can correct Yahoo's event metadata. Its locked
        // ratio still has to pass the fetched-price boundary check before anything is stored.
        var correctedDates = capturedBoundaries
            .Where(boundary => boundary.Source > StockSplitSource.Yahoo)
            .Select(boundary => boundary.EffectiveDate)
            .ToHashSet();
        // Yahoo can also keep a definition that source revised on another date; the reversal
        // takes it back out of the serve, so it never restates or conflicts.
        superseded = responseBoundaries
            .Where(boundary =>
                !correctedDates.Contains(boundary.EffectiveDate)
                && IsRevisedByCapturedSource(boundary, capturedBoundaries)
            )
            .Distinct()
            .ToList();
        var stale = superseded;
        var candidates = capturedBoundaries
            .Concat(
                responseBoundaries.Where(boundary =>
                    !correctedDates.Contains(boundary.EffectiveDate) && !stale.Contains(boundary)
                )
            )
            .ToList();
        var conflict = candidates
            .GroupBy(boundary => boundary.EffectiveDate)
            .Select(group => new
            {
                EffectiveDate = group.Key,
                Ratios = group
                    .Select(boundary => (boundary.Numerator, boundary.Denominator))
                    .Distinct()
                    .ToList(),
            })
            .FirstOrDefault(group => group.Ratios.Count > 1);
        if (conflict != null)
        {
            _logger.LogWarning(
                "Refusing full history for {Ticker}: split {EffectiveDate} has conflicting ratio definitions",
                ticker,
                conflict.EffectiveDate
            );
            resolved = [];
            return false;
        }

        resolved = candidates.Distinct().OrderBy(boundary => boundary.EffectiveDate).ToList();
        return true;
    }

    // A response event inside a higher-precedence captured definition's same-event window, whose
    // different ratio moves the share count the same way and no captured row states, is that
    // event's stale definition (capture refuses it for the same reason).
    private static bool IsRevisedByCapturedSource(
        SplitBasisDefinition response,
        IReadOnlyCollection<SplitBasisDefinition> capturedBoundaries
    )
    {
        var sameEvent = capturedBoundaries
            .Where(captured =>
                Math.Abs(captured.EffectiveDate.DayNumber - response.EffectiveDate.DayNumber)
                <= SplitEvents.SameEventWindowDays
            )
            .ToList();
        return sameEvent.Any(captured =>
                captured.Source > response.Source
                && SplitEvents.IsRevisedRatio(
                    response.Numerator,
                    response.Denominator,
                    captured.Numerator,
                    captured.Denominator
                )
            )
            && !sameEvent.Any(captured =>
                captured.Numerator * response.Denominator
                == response.Numerator * captured.Denominator
            );
    }

    private async Task PurgePricesAfterHistoricalCutoff(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await repo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var lockedSeries = await LockPriceSeries(
            stockRepo,
            target,
            cancellationToken,
            admitForeignSymbolClaim: true
        );
        if (lockedSeries == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return;
        }

        // A bar dated after the delisting is never this listing's own. Inside its window, bars
        // written after it retired go only when, as a whole, they copy one holder listing's
        // series (CopiedBarEvidence); a few sessions that happen to agree prove nothing, so
        // everything else is kept.
        var cutoff = target.HistoryEndDate!.Value;
        var retiredBy = cutoff
            .AddDays(LiveWriteGraceDays)
            .ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var candidates = await repo.GetByListing(target.EquityListingId)
            .YahooOwned()
            .Where(price => price.Date > cutoff || price.CreationTime > retiredBy)
            .ToListAsync(cancellationToken);
        var recycledRows = candidates.Where(price => price.Date > cutoff).ToList();
        var inWindow = candidates.Where(price => price.Date <= cutoff).ToList();
        if (inWindow.Count > 0)
        {
            var claims = await ForeignSymbolClaims(stockRepo, target)
                .Select(claim => new { claim.Id, claim.Security.EquityIssuerId })
                .ToListAsync(cancellationToken);
            var claimIds = claims.Select(claim => claim.Id).ToList();
            var claimIssuerIds = claims.Select(claim => claim.EquityIssuerId).Distinct().ToList();
            var firstDate = inWindow.Min(price => price.Date);
            var holderSeries = (
                await repo.GetAllSeries()
                    .Where(price =>
                        claimIds.Contains(price.EquityListingId)
                        && price.Date >= firstDate
                        && price.Date <= cutoff
                    )
                    .Select(price => new
                    {
                        price.EquityListingId,
                        price.Date,
                        price.Open,
                        price.High,
                        price.Low,
                        price.Close,
                    })
                    .ToListAsync(cancellationToken)
            ).GroupBy(
                price => price.EquityListingId,
                price => new CopiedBarEvidence.Bar(
                    price.Date,
                    price.Open,
                    price.High,
                    price.Low,
                    price.Close
                )
            );
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var factors = CopiedBarEvidence.BasisFactors(
                (
                    await scope
                        .ServiceProvider.GetRequiredService<StockSplitRepository>()
                        .GetAll()
                        .Where(split =>
                            claimIssuerIds.Contains(split.EquityIssuerId)
                            && split.EffectiveDate <= today
                        )
                        .Select(split => new
                        {
                            split.EffectiveDate,
                            split.Numerator,
                            split.Denominator,
                        })
                        .ToListAsync(cancellationToken)
                ).Select(split => (split.EffectiveDate, split.Numerator, split.Denominator))
            );
            var ownBars = inWindow
                .Select(price => new CopiedBarEvidence.Bar(
                    price.Date,
                    price.Open,
                    price.High,
                    price.Low,
                    price.Close
                ))
                .ToList();
            var copiedDates = holderSeries
                .SelectMany(series =>
                    CopiedBarEvidence.CopiedDates(ownBars, series.ToList(), factors)
                )
                .ToHashSet();
            recycledRows.AddRange(inWindow.Where(price => copiedDates.Contains(price.Date)));
        }
        if (recycledRows.Count > 0)
        {
            repo.Delete(recycledRows);
            await repo.SaveChanges();
        }

        // The bars came from the holder's series, so the history this listing kept is not complete.
        var copiedRows = recycledRows.Count(price => price.Date <= cutoff);
        if (copiedRows > 0)
        {
            lockedSeries
                .Value.Stock.Securities.SelectMany(security => security.Listings)
                .Single(listing => listing.Id == target.EquityListingId)
                .PriceHistoryBackfilled = false;
            await stockRepo.SaveChanges();
            _logger.LogWarning(
                "Purged {Count} bars from retired {Ticker}: they copy another issuer's series under the same symbol",
                copiedRows,
                target.Ticker
            );
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // The transactional core of the replacement: delete the stock's rows in the authoritative
    // window, then
    // bulk-insert the fresh rows in batches, all in one transaction so the stock is never left with
    // a partial series on failure. Takes the repo so it is unit-testable without a live worker.
    private static async Task<bool> ReplacePriceRows(
        EquityDailyStockPriceRepository repo,
        EquityIssuerRepository stockRepo,
        PriceSeriesTarget target,
        DateOnly floor,
        DateOnly replaceThrough,
        List<EquityDailyStockPrice> freshRows,
        CancellationToken cancellationToken
    )
    {
        // Never delete the stored series when there is nothing to replace it with. The caller
        // already guards empty fetches upstream; keeping the invariant local too means the
        // transaction (and its delete) is never opened for an empty replacement.
        if (freshRows.Count == 0)
            return false;

        await using var transaction = await repo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        try
        {
            var lockedSeries = await LockPriceSeries(stockRepo, target, cancellationToken);
            if (lockedSeries == null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
            await ReplaceLockedPriceRows(
                repo,
                stockRepo,
                target,
                floor,
                replaceThrough,
                freshRows,
                lockedSeries.Value,
                logger: null,
                cancellationToken
            );

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    // Swaps the Yahoo-owned rows in the window for the fresh series while keeping venue-derived
    // bars: a same-basis venue row takes the fresh AdjustedClose and its date is not reinserted,
    // and a venue row whose close no longer matches the restated series is deleted, because the
    // venue cannot re-derive an old session on the new basis.
    private static async Task<VenueRowReconciliation> ReplaceLockedPriceRows(
        EquityDailyStockPriceRepository repo,
        EquityIssuerRepository stockRepo,
        PriceSeriesTarget target,
        DateOnly floor,
        DateOnly replaceThrough,
        List<EquityDailyStockPrice> freshRows,
        LockedPriceSeries lockedSeries,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var listingId = target.EquityListingId;
        if (
            freshRows.Any(price =>
                price.EquityListingId != listingId || price.SourceTicker != target.Ticker
            )
        )
            throw new InvalidOperationException(
                "Replacement prices must belong to the locked listing."
            );
        var existing = await repo.GetByListing(listingId)
            .Where(p =>
                (
                    target.IsHistorical
                        ? p.Date >= floor || p.Date > target.HistoryEndDate!.Value
                        : p.Date >= floor && p.Date <= replaceThrough
                )
            )
            .ToListAsync(cancellationToken);

        var freshByDate = new Dictionary<DateOnly, EquityDailyStockPrice>();
        foreach (EquityDailyStockPrice row in freshRows)
            freshByDate[row.Date] = row;

        var toDelete = new List<EquityDailyStockPrice>();
        var retainedDates = new HashSet<DateOnly>();
        var rebased = 0;
        var unrefreshed = 0;
        foreach (EquityDailyStockPrice row in existing)
        {
            if (!VenuePriceSource.IsVenueOwned(row))
            {
                toDelete.Add(row);
                continue;
            }
            if (!freshByDate.TryGetValue(row.Date, out EquityDailyStockPrice fresh))
            {
                unrefreshed++;
                continue;
            }
            if (DailyBarGuards.IsSameSplitBasis(row.Close, fresh.Close))
            {
                row.AdjustedClose = fresh.AdjustedClose;
                retainedDates.Add(row.Date);
                continue;
            }
            toDelete.Add(row);
            rebased++;
        }

        if (toDelete.Count > 0)
            repo.Delete(toDelete);
        if (toDelete.Count > 0 || retainedDates.Count > 0)
            await repo.SaveChanges();

        foreach (
            var batch in freshRows
                .Where(row => !retainedDates.Contains(row.Date))
                .Chunk(InsertBatchSize)
        )
        {
            repo.AddRange(batch);
            await repo.SaveChanges();
        }

        if (target.RequiresFullHistory)
        {
            var completedListing = lockedSeries
                .Stock.Securities.SelectMany(security => security.Listings)
                .Single(listing => listing.Id == target.EquityListingId);
            completedListing.PriceHistoryBackfilled = true;
            await stockRepo.SaveChanges();
        }

        if (rebased > 0)
            logger?.LogWarning(
                "Deleted {Count} venue bars for {Ticker}: their close no longer matches the restated series",
                rebased,
                target.Ticker
            );
        if (unrefreshed > 0)
            logger?.LogInformation(
                "Kept {Count} venue bars for {Ticker} on dates the restated series did not serve",
                unrefreshed,
                target.Ticker
            );
        return new VenueRowReconciliation(retainedDates.Count, rebased, unrefreshed);
    }

    private async Task<bool> CaptureQuotationBasis(
        PriceSeriesTarget target,
        YahooChartSourceIdentity identity,
        CancellationToken cancellationToken
    )
    {
        if (!IsCatalogMarket(target))
            return false;
        if (!target.IsUs)
        {
            if (!YahooListingSource.MatchesChart(target, identity))
                return false;
            using var evidenceScope = _scopeFactory.CreateScope();
            var issuerRepository =
                evidenceScope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            if (!await HasCurrentIdentity(issuerRepository, target, cancellationToken))
                return false;
            return await evidenceScope
                .ServiceProvider.GetRequiredService<EquityListingRepository>()
                .RecordVerifiedQuotation(
                    YahooListingSource.QuotationEvidence(target, identity),
                    cancellationToken
                );
        }
        // A current quote cannot establish the denomination of a retired symbol's history, and a
        // symbol another issuer holds serves that issuer's series, so its splits are not this listing's.
        if (target.IsHistorical)
            return !await HasForeignSymbolClaim(target, cancellationToken);
        if (!YahooQuotationIdentity.HasUsDollarEvidence(target.Ticker, identity))
            return true;
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        if (
            !await YahooQuotationIdentity.Capture(
                repository,
                target.EquityIssuerId,
                target.Ticker,
                identity,
                cancellationToken,
                expectedListingId: target.EquityListingId
            )
        )
            _logger.LogWarning(
                "Quotation identity conflicts with the current U.S. listing for {Ticker}",
                target.Ticker
            );
        return true;
    }

    private List<EquityDailyStockPrice> MapFreshRows(
        Guid equityListingId,
        List<HistoricalPrice> prices,
        string ticker,
        DateOnly today
    )
    {
        var overflowDates = WarnAndCollectOverflowDates(prices, ticker);
        var invalidOhlcDates = WarnAndCollectInvalidOhlcDates(prices, ticker);
        return prices
            .Where(p => !overflowDates.Contains(p.Date))
            .Where(p => !invalidOhlcDates.Contains(p.Date))
            .Where(p => IsSettledDailyBar(p.Date, today))
            .Select(p => new EquityDailyStockPrice
            {
                EquityListingId = equityListingId,
                SourceTicker = ticker,
                Date = p.Date,
                Open = p.Open,
                High = p.High,
                Low = p.Low,
                Close = p.Close,
                AdjustedClose = p.AdjustedClose,
                Volume = p.Volume,
            })
            .ToList();
    }

    // Forwarder kept by name for the reflection tests; the rule lives in DailyBarGuards. Only
    // settled bars are stored because the importer is insert-only, so a partial bar would freeze.
    private static bool IsSettledDailyBar(DateOnly barDate, DateOnly today) =>
        DailyBarGuards.IsSettledDailyBar(barDate, today);

    // A chart fetch can only yield new rows when at least one NYSE trading day lies in
    // [startDate, today) — the dates that are both unsynced and already settled. Gating the fetch
    // on that keeps frequent price cycles cheap: a stock that is already current costs zero Yahoo
    // calls until the next settled session exists, and weekend/holiday cycles are no-ops for the
    // whole universe instead of ~8k fruitless chart calls each. An empty window (startDate >=
    // today) is covered by the same rule. Full-day non-NYSE closures aren't modeled, so at worst a
    // stock is fetched and yields nothing — never skipped when a settled bar could exist.
    private static bool HasFetchWindow(
        PriceSeriesTarget target,
        DateOnly startDate,
        DateOnly today
    ) => target.IsUs ? HasSettledTradingDay(startDate, today) : startDate < today;

    private static bool HasSettledTradingDay(DateOnly startDate, DateOnly today)
    {
        for (var date = startDate; date < today; date = date.AddDays(1))
        {
            if (UsMarketCalendar.IsTradingDay(date))
                return true;
        }
        return false;
    }

    // How far back a hole in the stored series is still worth re-requesting. The sync start date is
    // forward-only (last stored + 1), which is what keeps cycles cheap but also means any session
    // the upstream feed failed to serve is lost the moment a LATER bar lands and moves the start
    // date past it. On 2026-07-24 Yahoo served that whole session's daily bars with null OHLC, so
    // ~5,484 stocks were about to keep a permanent one-session hole once Monday's bar settled.
    //
    // Re-asking for a missing recent session costs nothing extra: it widens the SAME single chart
    // request the stock was already going to make, and PersistPrices is insert-only so re-served
    // bars that are already stored are discarded. The window is deliberately short — a session the
    // feed genuinely has no bar for (a halt, or a stock that simply did not trade) would otherwise
    // be re-requested forever, exactly the "hopeless work every cycle" pathology that the crawl
    // ordering had to be fixed for. After GapHealWindowDays the hole ages out and is left alone.
    private const int GapHealWindowDays = 10;

    // Outcome of one stock's price import. The Fetched flag is what distinguishes "already current,
    // no call made" from "called Yahoo and it gave us nothing usable" — indistinguishable from an
    // insert count alone, and the difference between a healthy cycle and a silent upstream outage.
    private readonly record struct TickerImportResult(bool Fetched, int Inserted);

    private static readonly TickerImportResult NoFetchNeeded = new(Fetched: false, Inserted: 0);

    private async Task<TickerImportResult> ImportTicker(
        PriceSeriesTarget target,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        if (!IsCatalogMarket(target))
            return NoFetchNeeded;
        using (var identityScope = _scopeFactory.CreateScope())
        {
            var repository =
                identityScope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            if (!await HasCurrentIdentity(repository, target, cancellationToken))
                return NoFetchNeeded;
        }
        var chartEnd = target.HistoryEndDate is { } delisted && delisted < today ? delisted : today;
        var settledAsOf = target.IsHistorical ? chartEnd.AddDays(1) : today;
        if (target.IsHistorical)
        {
            await PurgePricesAfterHistoricalCutoff(target, cancellationToken);
            if (await RefuseForeignSymbolClaim(target, cancellationToken))
                return NoFetchNeeded;
        }
        var startDate = await ResolveStartDate(target, settledAsOf, cancellationToken);
        if (!HasFetchWindow(target, startDate, settledAsOf))
            return NoFetchNeeded;

        // One chart fetch yields the price bars plus any split and dividend
        // events for the window — capture both off the same response, no extra
        // HTTP.
        var chartData = await _yahooClient.GetChart(target.ProviderSymbol, startDate, chartEnd);
        // Stamped on the attempt, whatever it returned (the failure paths stamp too), or a symbol the feed never serves refetches every cycle.
        if (!target.IsUs)
            await StampPriceSyncAttempt(target, cancellationToken);
        if (!await CaptureQuotationBasis(target, chartData.SourceIdentity, cancellationToken))
            return new TickerImportResult(Fetched: true, Inserted: 0);
        if (target.IsHistorical)
            await StampHistoricalBackfillAttempt(target, cancellationToken);

        if (target.RequiresFullHistory)
        {
            await CaptureSplits(target, chartData.Splits, cancellationToken);
            if (!IsCompleteReferenceHistory(chartData, PriceHistoryFloor(), settledAsOf))
            {
                _logger.LogWarning(
                    "Yahoo returned incomplete full history for reference listing {Ticker}; keeping its grouped bootstrap rows pending",
                    target.Ticker
                );
                return new TickerImportResult(Fetched: true, Inserted: 0);
            }

            var replaced = await ReplaceStoredPrices(
                target,
                PriceHistoryFloor(),
                chartEnd,
                settledAsOf,
                chartData.Prices,
                chartData.Splits.Select(split => new SplitBasisDefinition(
                    split.Date,
                    split.Numerator,
                    split.Denominator
                )),
                cancellationToken
            );
            if (replaced)
            {
                _logger.LogInformation(
                    "Replaced grouped bootstrap rows with full Yahoo history for reference listing {Ticker}",
                    target.Ticker
                );
                await StampServedDividends(
                    target,
                    await CaptureDividends(target, chartData, cancellationToken),
                    settledAsOf,
                    cancellationToken
                );
            }
            return new TickerImportResult(
                Fetched: true,
                Inserted: replaced ? chartData.Prices.Count : 0
            );
        }

        // Every exact listing needs a full-history rebase when its chart reports a split: Yahoo
        // retroactively adjusts old bars while the ordinary importer only appends. Doing this for
        // both the snapshotted primary and secondaries makes a concurrent designation change
        // harmless. Each action capture independently locks and revalidates its exact listing.
        var floor = PriceHistoryFloor();
        if (startDate == floor)
        {
            // The provider lists the symbol but serves no bar for it (a line that stopped trading
            // while its ticker stays in the directory): the same weekly ask as an unknown symbol.
            if (chartData.Prices.Count == 0)
                await StampUsSymbolNotFound(target, cancellationToken);
            await CaptureSplits(target, chartData.Splits, cancellationToken);
            // A catalog listing's first history is installed whole, so its leading edge is checked here.
            if (!target.IsUs && !HasCompleteLeadingEdge(chartData, floor, today))
            {
                _logger.LogWarning(
                    "Yahoo returned a full history for {Ticker} that starts after its first trade date; keeping the series pending",
                    target.ProviderSymbol
                );
                return new TickerImportResult(Fetched: true, Inserted: 0);
            }
            var replaced = await ReplaceStoredPrices(
                target,
                floor,
                chartEnd,
                today,
                chartData.Prices,
                chartData.Splits.Select(split => new SplitBasisDefinition(
                    split.Date,
                    split.Numerator,
                    split.Denominator
                )),
                cancellationToken
            );
            if (replaced)
            {
                _logger.LogInformation(
                    "Reconciled {Ticker}: replaced its full listed price history",
                    target.Ticker
                );
                await StampServedDividends(
                    target,
                    await CaptureDividends(target, chartData, cancellationToken),
                    settledAsOf,
                    cancellationToken
                );
            }
            return new TickerImportResult(
                Fetched: true,
                Inserted: replaced ? chartData.Prices.Count : 0
            );
        }

        if (chartData.Splits.Count > 0 && startDate > floor)
        {
            await CaptureSplits(target, chartData.Splits, cancellationToken);
            var fullChart = await _yahooClient.GetChart(target.ProviderSymbol, floor, today);
            if (!await CaptureQuotationBasis(target, fullChart.SourceIdentity, cancellationToken))
                return new TickerImportResult(Fetched: true, Inserted: 0);
            await CaptureSplits(target, fullChart.Splits, cancellationToken);
            if (fullChart.Prices.Count == 0)
            {
                _logger.LogWarning(
                    "Yahoo returned no full history for split on {Ticker}; keeping its stored series",
                    target.Ticker
                );
                return new TickerImportResult(Fetched: true, Inserted: 0);
            }

            var replaced = await ReplaceStoredPrices(
                target,
                floor,
                today,
                today,
                fullChart.Prices,
                chartData
                    .Splits.Concat(fullChart.Splits)
                    .Select(split => new SplitBasisDefinition(
                        split.Date,
                        split.Numerator,
                        split.Denominator
                    )),
                cancellationToken
            );
            if (replaced)
            {
                _logger.LogInformation(
                    "Reconciled {Ticker}: replaced its full listed price history",
                    target.Ticker
                );
                await StampServedDividends(
                    target,
                    await CaptureDividends(target, fullChart, cancellationToken),
                    settledAsOf,
                    cancellationToken
                );
            }
            return new TickerImportResult(Fetched: true, Inserted: 0);
        }

        var inserted = await PersistPrices(
            target,
            chartData.Prices,
            today,
            chartData.Splits.Select(split => new SplitBasisDefinition(
                split.Date,
                split.Numerator,
                split.Denominator
            )),
            cancellationToken
        );

        // Action capture independently locks and revalidates the exact source listing.
        await CaptureSplits(target, chartData.Splits, cancellationToken);
        await CaptureDividends(target, chartData, cancellationToken);

        return new TickerImportResult(Fetched: true, Inserted: inserted);
    }

    private DateOnly PriceHistoryFloor() =>
        _workerOptions.MinSyncDate.HasValue
            ? DateOnly.FromDateTime(_workerOptions.MinSyncDate.Value)
            : new DateOnly(2020, 1, 1);

    private static bool IsCompleteReferenceHistory(
        YahooChartData chartData,
        DateOnly floor,
        DateOnly today
    )
    {
        var storableDates = chartData
            .Prices.Where(price => !HasOverflowPrice(price))
            .Where(price => !IsInvalidOhlc(price))
            .Where(price => IsSettledDailyBar(price.Date, today))
            .Select(price => price.Date)
            .ToList();
        if (storableDates.Count == 0)
            return false;

        var firstTradeDate = chartData.FirstTradeDate ?? floor;
        var expectedFirst = firstTradeDate > floor ? firstTradeDate : floor;
        while (!UsMarketCalendar.IsTradingDay(expectedFirst))
            expectedFirst = expectedFirst.AddDays(1);
        if (expectedFirst >= today)
            return false;

        var expectedLast = UsMarketCalendar.PreviousTradingDay(today);
        if (storableDates.Min() > expectedFirst || storableDates.Max() < expectedLast)
            return false;

        var expectedSessions = 0;
        for (var date = expectedFirst; date <= expectedLast; date = date.AddDays(1))
        {
            if (UsMarketCalendar.IsTradingDay(date))
                expectedSessions++;
        }
        var coveredSessions = storableDates
            .Where(date => date >= expectedFirst && date <= expectedLast)
            .Distinct()
            .Count();
        return coveredSessions
            >= (int)Math.Ceiling(expectedSessions * MinimumReferenceHistoryCoverageShare);
    }

    // Calendar days of slack between the chart's first trade date and its first storable bar.
    private const int LeadingEdgeToleranceDays = 7;

    // The feed's known failure on a full history is a missing leading edge, so that is all a catalog
    // listing is gated on: there is no venue calendar to count sessions against. An unknown first
    // trade date installs as before, because refusing it would leave every recent venue IPO unpriced.
    internal static bool HasCompleteLeadingEdge(
        YahooChartData chartData,
        DateOnly floor,
        DateOnly today
    )
    {
        var storableDates = chartData
            .Prices.Where(price => !HasOverflowPrice(price))
            .Where(price => !IsInvalidOhlc(price))
            .Where(price => IsSettledDailyBar(price.Date, today))
            .Select(price => price.Date)
            .ToList();
        if (storableDates.Count == 0)
            return false;
        if (chartData.FirstTradeDate is not { } firstTradeDate)
            return true;
        var expectedFirst = firstTradeDate > floor ? firstTradeDate : floor;
        return storableDates.Min() <= expectedFirst.AddDays(LeadingEdgeToleranceDays);
    }

    private async Task<int> PersistPrices(
        PriceSeriesTarget target,
        List<HistoricalPrice> prices,
        DateOnly today,
        IEnumerable<SplitBasisDefinition> responseBoundaries,
        CancellationToken cancellationToken
    )
    {
        if (prices.Count == 0)
            return 0;

        var freshRows = MapFreshRows(target.EquityListingId, prices, target.Ticker, today);
        if (freshRows.Count == 0)
            return 0;

        // The new exact-listing table starts empty after the additive migration. Publish a
        // listing's first full response in one transaction so readers see either no exact series
        // or the complete backfill, never the first 500-row batch of a multi-batch insert.
        if (!await HasStoredSeries(target, cancellationToken))
        {
            var stored = await ReplaceStoredPrices(
                target,
                PriceHistoryFloor(),
                today,
                today,
                prices,
                responseBoundaries,
                cancellationToken
            );
            return stored ? freshRows.Count : 0;
        }

        // Load existing dates covering the actual response range to avoid duplicates.
        var minDate = prices.Min(p => p.Date);
        var maxDate = prices.Max(p => p.Date);
        var existingDates = await GetExistingDates(target, minDate, maxDate, cancellationToken);

        // Runs before the insert path's early return: a stock whose only revised bar is one it
        // ALREADY stored has nothing new to insert, and that is exactly the stock whose settled
        // OHLC/volume still needs correcting.
        await ResettleStoredBars(target, freshRows, today, cancellationToken);

        var newPrices = freshRows.Where(p => !existingDates.Contains(p.Date)).ToList();

        if (newPrices.Count == 0)
            return 0;

        var inserted = await BatchPersister.Persist(
            newPrices,
            InsertBatchSize,
            batch => FlushPriceBatch(target, batch)
        );

        _logger.LogDebug("Inserted {Count} prices for {Ticker}", inserted, target.Ticker);
        return inserted;
    }

    private async Task<bool> HasStoredSeries(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        // Only Yahoo-owned rows count: a venue bar written first must not stop the deep backfill.
        return await repo.GetByListing(target.EquityListingId)
            .YahooOwned()
            .AnyAsync(cancellationToken);
    }

    // Corrects stored bars that were captured before the feed settled them.
    //
    // A bar becomes storable the moment its date rolls over in UTC, which is only four hours after
    // the 20:00 UTC close. The feed serves a daily bar that early with an unsettled volume — the
    // closing cross and late-reported off-exchange prints are still landing — and can revise both
    // OHLC and volume overnight. PersistPrices is insert-only, so that first partial figure used to
    // be permanent.
    //
    // Re-reading the window off the SAME chart response the stock was already fetching costs no
    // extra upstream call — ResolveStartDate only widens a request that was going to happen anyway.
    // Steady state therefore corrects each session when the next session syncs.
    private async Task<int> ResettleStoredBars(
        PriceSeriesTarget target,
        List<EquityDailyStockPrice> freshRows,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        var windowStart = ResettleWindowStart(today, _scraperOptions.VolumeResettleWindowDays);

        // Last-wins rather than ToDictionary: a feed that repeats a date must not throw here, and
        // the insert path already assumes the response holds one bar per date.
        var fetched = new Dictionary<DateOnly, EquityDailyStockPrice>();
        foreach (EquityDailyStockPrice row in freshRows)
        {
            if (row.Date >= windowStart)
                fetched[row.Date] = row;
        }

        if (fetched.Count == 0)
            return 0;

        using var scope = _scopeFactory.CreateScope();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        await using var transaction = await repo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        if (await LockPriceSeries(stockRepo, target, cancellationToken) == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(
                "Skipping settled-bar repair for {Ticker}: it no longer belongs to EquityIssuer {Id}",
                target.Ticker,
                target.EquityIssuerId
            );
            return 0;
        }
        // Venue-derived bars are the venue's own settled figures; the feed never resettles them.
        var stored = await repo.GetByListing(target.EquityListingId)
            .YahooOwned()
            .Where(p => p.Date >= windowStart && p.Date < today)
            .ToListAsync(cancellationToken);

        var corrected = 0;
        var skippedOnBasis = 0;
        foreach (EquityDailyStockPrice row in stored)
        {
            if (!fetched.TryGetValue(row.Date, out EquityDailyStockPrice bar))
                continue;

            // Both records must describe the session on the SAME split basis before any price or
            // volume field can be reconciled — see IsSameSplitBasis.
            if (!IsSameSplitBasis(row.Close, bar.Close))
            {
                skippedOnBasis++;
                continue;
            }

            var changed = false;
            if (
                row.Open != bar.Open
                || row.High != bar.High
                || row.Low != bar.Low
                || row.Close != bar.Close
            )
            {
                row.Open = bar.Open;
                row.High = bar.High;
                row.Low = bar.Low;
                row.Close = bar.Close;
                changed = true;
            }

            if (IsVolumeUpgrade(row.Volume, bar.Volume))
            {
                row.Volume = bar.Volume;
                changed = true;
            }

            if (changed)
                corrected++;
        }

        // A basis mismatch is the only place the store's divergence from the feed's served basis
        // is ever visible — the reconcile has already stamped the split as applied and will not
        // revisit the stock — so surface it rather than dropping the signal silently.
        if (skippedOnBasis > 0)
        {
            _logger.LogInformation(
                "Skipped {Count} stored bars for {Ticker}: stored close disagrees with the feed's split basis",
                skippedOnBasis,
                target.Ticker
            );
        }

        if (corrected == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return 0;
        }

        // The rows are tracked, so saving the mutations is enough — no repo.Update, which
        // would mark every column dirty and clobber a concurrent split reconcile's price basis.
        await repo.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        _logger.LogDebug("Corrected {Count} stored bars for {Ticker}", corrected, target.Ticker);
        return corrected;
    }

    /// <summary>
    /// Re-reads the full history of up to <paramref name="batchSize"/> issuers not yet attempted
    /// that hold a split captured before splits recorded their listing and are presented by an
    /// active US line, so the replacement can settle the row. Returns the issuers attempted; an
    /// empty result means the pass is done. A row the evidence cannot settle stays as it is.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ResettleUnattributedSplits(
        IReadOnlyCollection<Guid> attempted,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var attemptedIds = attempted.ToList();
        List<PendingPriceReconciliationSeries> batch;
        using (var scope = _scopeFactory.CreateScope())
        {
            var splitRepo = scope.ServiceProvider.GetRequiredService<StockSplitRepository>();
            var rows = await splitRepo
                .GetAll()
                .Where(split =>
                    split.EquityListingId == null
                    && split.PriceSeriesTicker == null
                    && split.Issuer.Presentation.Listing.Active
                    && split.Issuer.Presentation.Listing.MarketCountryCode == "US"
                    && !attemptedIds.Contains(split.EquityIssuerId)
                )
                .Select(split => new
                {
                    split.EquityIssuerId,
                    split.Issuer.Presentation.EquityListingId,
                    split.Issuer.Presentation.Listing.Ticker,
                })
                .Distinct()
                .OrderBy(row => row.EquityIssuerId)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            batch = rows.Select(row => new PendingPriceReconciliationSeries(
                    row.EquityIssuerId,
                    row.Ticker,
                    [],
                    [],
                    row.EquityListingId
                ))
                .ToList();
        }

        var floor = PriceHistoryFloor();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var series in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReconcileStock(series, floor, today, cancellationToken, DateTime.UtcNow);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A client timeout is an OperationCanceledException too; it is one issuer's failure.
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Full-history re-read for {Ticker} failed; leaving its unattributed split",
                    series.ListedTicker
                );
            }
        }
        return batch.Select(series => series.EquityIssuerId).ToList();
    }

    /// <summary>
    /// Re-reads the full history of up to <paramref name="batchSize"/> minor-unit venue listings not
    /// yet attempted whose stored bars carry a dividend adjustment but which hold no dividend, so
    /// the reconciliation captures the payments refused before <see cref="YahooDividendCapture"/>
    /// scaled them. Returns the listings attempted; an empty result means the pass is done.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> RecaptureMinorUnitDividends(
        IReadOnlyCollection<Guid> attempted,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var attemptedIds = attempted.ToList();
        List<PendingPriceReconciliationSeries> batch;
        using (var scope = _scopeFactory.CreateScope())
        {
            var dividends = scope
                .ServiceProvider.GetRequiredService<CashDividendRepository>()
                .GetAll();
            var prices = scope
                .ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>()
                .GetAll();
            var rows = await scope
                .ServiceProvider.GetRequiredService<EquityListingRepository>()
                .GetAll()
                .Where(listing =>
                    listing.Active
                    && listing.MarketCountryCode != "US"
                    && listing.QuoteUnitMultiplier != null
                    && listing.QuoteUnitMultiplier != 1m
                    && !attemptedIds.Contains(listing.Id)
                    && !dividends.Any(dividend => dividend.EquityListingId == listing.Id)
                    && prices.Any(price =>
                        price.EquityListingId == listing.Id && price.AdjustedClose < price.Close
                    )
                )
                .OrderBy(listing => listing.Id)
                .Select(listing => new
                {
                    listing.Id,
                    listing.Ticker,
                    listing.Security.EquityIssuerId,
                })
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            batch = rows.Select(row => new PendingPriceReconciliationSeries(
                    row.EquityIssuerId,
                    row.Ticker,
                    [],
                    [],
                    row.Id
                ))
                .ToList();
        }

        var floor = PriceHistoryFloor();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var series in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReconcileStock(series, floor, today, cancellationToken, DateTime.UtcNow);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A client timeout is an OperationCanceledException too; it is one listing's failure.
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Dividend re-read for minor-unit listing {Ticker} failed; leaving it for the next pass",
                    series.ListedTicker
                );
            }
        }
        if (batch.Count > 0)
            _logger.LogInformation(
                "Minor-unit dividend re-read: {Listings} listings re-read",
                batch.Count
            );
        return batch.Select(series => series.EquityListingId).ToList();
    }

    /// <summary>
    /// Repairs a bounded batch of impossible historical OHLC rows from a fresh authoritative
    /// response. A row with no valid same-basis replacement is removed rather than continuing to
    /// publish data that is known to be impossible. Returns true once the corpus is clean.
    /// </summary>
    public async Task<bool> RepairInvalidOhlc(CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(_scraperOptions.OhlcRepairBatchSize, 0);
        if (batchSize == 0)
            return true;

        List<InvalidOhlcTarget> targets;
        using (var scope = _scopeFactory.CreateScope())
        {
            EquityDailyStockPriceRepository repo =
                scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
            targets = await repo.GetUsSeries()
                .YahooOwned()
                .AsNoTracking()
                .Where(p =>
                    (
                        p.Listing.Active
                        && (p.Listing.IsDirectoryListed || p.Listing.IsReferenceListed)
                    )
                    && (
                        p.Open <= 0
                        || p.High <= 0
                        || p.Low <= 0
                        || p.Close <= 0
                        || p.High < p.Open
                        || p.High < p.Close
                        || p.Low > p.Open
                        || p.Low > p.Close
                        || p.High < p.Low
                    )
                )
                .OrderBy(p => p.CreationTime)
                .ThenBy(p => p.Id)
                .Take(batchSize)
                .Select(p => new InvalidOhlcTarget(
                    p.Id,
                    p.Listing.Security.EquityIssuerId,
                    p.EquityListingId,
                    p.Listing.Ticker,
                    p.Date
                ))
                .ToListAsync(cancellationToken);
        }

        if (targets.Count == 0)
            return true;

        var replacements = new Dictionary<Guid, EquityDailyStockPrice>();
        var deferredSeries = new HashSet<Guid>();

        foreach (
            var group in targets.GroupBy(t => new
            {
                t.EquityIssuerId,
                t.EquityListingId,
                t.Ticker,
            })
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(group.Key.Ticker))
                continue;

            try
            {
                var startDate = group.Min(t => t.Date);
                var endDate = group.Max(t => t.Date);
                var chartData = await _yahooClient.GetChart(group.Key.Ticker, startDate, endDate);
                var fetchedByDate = MapFreshRows(
                        group.Key.EquityListingId,
                        chartData.Prices,
                        group.Key.Ticker,
                        endDate.AddDays(1)
                    )
                    .GroupBy(p => p.Date)
                    .ToDictionary(g => g.Key, g => g.Last());

                foreach (var target in group)
                {
                    if (
                        fetchedByDate.TryGetValue(
                            target.Date,
                            out EquityDailyStockPrice replacement
                        )
                    )
                        replacements[target.PriceId] = replacement;
                }
            }
            catch (HttpRequestException ex)
            {
                deferredSeries.Add(group.Key.EquityListingId);
                _logger.LogWarning(
                    ex,
                    "Failed to fetch OHLC repair data for {Ticker}; deferring its invalid rows",
                    group.Key.Ticker
                );
            }
        }

        var repaired = 0;
        var removed = 0;
        using (var scope = _scopeFactory.CreateScope())
        {
            EquityDailyStockPriceRepository repo =
                scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
            EquityIssuerRepository stockRepo =
                scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            await using var transaction = await repo.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            var targetIds = targets.Select(t => t.PriceId).ToList();
            var targetsByPriceId = targets.ToDictionary(target => target.PriceId);
            var validSeries = new HashSet<Guid>();
            foreach (
                var series in targets
                    .DistinctBy(target => target.EquityListingId)
                    .OrderBy(target => target.EquityIssuerId)
                    .ThenBy(target => target.EquityListingId)
            )
            {
                var target = new PriceSeriesTarget(
                    series.Ticker,
                    series.EquityIssuerId,
                    series.EquityListingId,
                    IsPrimary: false
                );
                if (await LockPriceSeries(stockRepo, target, cancellationToken) != null)
                    validSeries.Add(series.EquityListingId);
            }
            var storedRows = await repo.GetUsSeries()
                .YahooOwned()
                .Where(p => targetIds.Contains(p.Id))
                .ToListAsync(cancellationToken);

            foreach (EquityDailyStockPrice row in storedRows)
            {
                var selected = targetsByPriceId[row.Id];
                if (
                    row.EquityListingId != selected.EquityListingId
                    || row.Date != selected.Date
                    || deferredSeries.Contains(selected.EquityListingId)
                    || !validSeries.Contains(selected.EquityListingId)
                )
                    continue;

                if (
                    replacements.TryGetValue(row.Id, out EquityDailyStockPrice replacement)
                    && IsSameSplitBasis(row.Close, replacement.Close)
                )
                {
                    row.Open = replacement.Open;
                    row.High = replacement.High;
                    row.Low = replacement.Low;
                    row.Close = replacement.Close;
                    if (IsVolumeUpgrade(row.Volume, replacement.Volume))
                        row.Volume = replacement.Volume;
                    repaired++;
                }
                else
                {
                    repo.Delete(row);
                    removed++;
                }
            }

            if (repaired > 0 || removed > 0)
                await repo.SaveChanges();
            await transaction.CommitAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Historical OHLC repair processed {Count} rows: {Repaired} repaired, {Removed} removed, {Deferred} deferred",
            targets.Count,
            repaired,
            removed,
            deferredSeries.Count
        );

        return targets.Count < batchSize && deferredSeries.Count == 0;
    }

    private sealed record InvalidOhlcTarget(
        Guid PriceId,
        Guid EquityIssuerId,
        Guid EquityListingId,
        string Ticker,
        DateOnly Date
    );

    // Forwarders kept by name for the reflection tests; both rules live in DailyBarGuards.
    private static bool IsVolumeUpgrade(long stored, long fetched) =>
        DailyBarGuards.IsVolumeUpgrade(stored, fetched);

    private static bool IsSameSplitBasis(decimal storedClose, decimal fetchedClose) =>
        DailyBarGuards.IsSameSplitBasis(storedClose, fetchedClose);

    // The oldest date whose stored volume is still re-read. Pure so the boundary is pinnable, and
    // clamped so a zero or negative setting degrades to "today only" — which the settled-bar guard
    // then empties — rather than reaching back over the whole series.
    private static DateOnly ResettleWindowStart(DateOnly today, int windowDays) =>
        today.AddDays(-Math.Max(windowDays, 0));

    // Upserts the split events Yahoo returned for this ticker into StockSplit via
    // the CorporateActions capture manager. Resolved in its own scope (mirrors
    // the other per-write scopes); skipped when there are no splits so the common
    // no-split path costs nothing.
    private async Task CaptureSplits(
        PriceSeriesTarget target,
        IReadOnlyCollection<StockSplitEvent> splits,
        CancellationToken cancellationToken
    )
    {
        if (splits.Count == 0 || !IsCatalogMarket(target))
            return;

        // Map Yahoo's split shape onto the source-neutral capture DTO at the
        // worker boundary, stamping Yahoo as the source, so the domain manager
        // stays decoupled from this integration.
        var captured = splits
            .Select(s => new CapturedSplit
            {
                EffectiveDate = s.Date,
                Numerator = s.Numerator,
                Denominator = s.Denominator,
                Source = StockSplitSource.Yahoo,
            })
            .ToList();

        using var scope = _scopeFactory.CreateScope();
        var captureManager = scope.ServiceProvider.GetRequiredService<StockSplitCaptureManager>();
        var nativeListingId = target.EquityListingId;
        var count =
            target.IsHistorical && target.HistoryEndDate.HasValue
                ? await captureManager.CaptureForHistoricalListing(
                    target.EquityIssuerId,
                    nativeListingId,
                    target.Ticker,
                    target.HistoryEndDate.Value,
                    captured,
                    cancellationToken
                )
                : await captureManager.CaptureForListing(
                    target.EquityIssuerId,
                    nativeListingId,
                    target.Ticker,
                    captured,
                    cancellationToken,
                    expectedSourceBinding: target.IsUs
                        ? null
                        : YahooListingSource.SourceBinding(target)
                );
        if (count > 0)
            _logger.LogInformation(
                "Captured {Count} stock split(s) for {Ticker} on {StockId}",
                count,
                target.Ticker,
                target.EquityIssuerId
            );
    }

    // Upserts the dividend events Yahoo returned for this ticker into
    // CashDividend via the CorporateActions capture manager. Mirrors
    // CaptureSplits: its own scope, and skipped when there are no dividends so
    // the common no-dividend path costs nothing.
    private async Task<IReadOnlyCollection<CapturedDividend>> CaptureDividends(
        PriceSeriesTarget target,
        YahooChartData chartData,
        CancellationToken cancellationToken
    )
    {
        if (chartData.Dividends.Count == 0 || !ReadsDividendEvents(target, chartData))
            return [];

        var captured = YahooDividendCapture.Map(chartData);

        using var scope = _scopeFactory.CreateScope();
        var captureManager = scope.ServiceProvider.GetRequiredService<CashDividendCaptureManager>();
        var listingId = target.EquityListingId;
        var count =
            target.IsHistorical && target.HistoryEndDate.HasValue
                ? await captureManager.CaptureForHistoricalListing(
                    target.EquityIssuerId,
                    listingId,
                    target.Ticker,
                    target.HistoryEndDate.Value,
                    captured,
                    cancellationToken
                )
                : await captureManager.CaptureForListing(
                    target.EquityIssuerId,
                    listingId,
                    target.Ticker,
                    captured,
                    cancellationToken,
                    expectedSourceBinding: target.IsUs
                        ? null
                        : YahooListingSource.SourceBinding(target)
                );
        if (count > 0)
            _logger.LogInformation(
                "Captured {Count} cash dividend(s) for {Ticker} on {StockId}",
                count,
                target.Ticker,
                target.EquityIssuerId
            );

        return captured;
    }

    // Cash amounts require explicit source currency independently of stored price history. A response
    // whose events are not read says nothing about which dividends the provider serves.
    private static bool ReadsDividendEvents(PriceSeriesTarget target, YahooChartData chartData) =>
        IsCatalogMarket(target)
        && (
            target.IsUs
                ? YahooQuotationIdentity.HasUsDollarEvidence(
                    target.Ticker,
                    chartData.SourceIdentity
                )
                : YahooListingSource.MatchesChart(target, chartData.SourceIdentity)
        );

    private async Task FlushPriceBatch(PriceSeriesTarget target, List<EquityDailyStockPrice> batch)
    {
        if (batch.Count == 0)
            return;
        var first = batch[0];
        if (
            batch.Any(price =>
                price.EquityListingId != target.EquityListingId
                || price.SourceTicker != target.Ticker
            )
        )
            throw new InvalidOperationException(
                "A price batch must contain exactly one listing and source ticker."
            );

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        await using var transaction = await repo.CreateTransaction(IsolationLevel.ReadCommitted);

        if (await LockPriceSeries(stockRepo, target, CancellationToken.None) == null)
        {
            await transaction.RollbackAsync();
            _logger.LogWarning(
                "Skipping {Count} prices for {Ticker}: it no longer belongs to EquityIssuer {Id}",
                batch.Count,
                first.SourceTicker,
                target.EquityIssuerId
            );
            return;
        }

        // Another price writer can add a date after PersistPrices' optimistic read and before
        // this series lock. Rechecking while locked turns that collision into an idempotent skip
        // instead of rolling back every later row in this batch.
        var batchDates = batch.Select(price => price.Date).ToList();
        var existingDates = await repo.GetByListing(target.EquityListingId)
            .Where(p => p.EquityListingId == first.EquityListingId && batchDates.Contains(p.Date))
            .Select(p => p.Date)
            .ToListAsync();
        batch.RemoveAll(price => existingDates.Contains(price.Date));
        if (batch.Count == 0)
        {
            await transaction.CommitAsync();
            return;
        }

        repo.AddRange(batch);
        await repo.SaveChanges();
        await transaction.CommitAsync();
    }

    private async Task SyncKeyStatistics(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        // Yahoo is asked by the venue-qualified symbol: the bare ticker of a Paris listing names
        // another market's company. A listing outside the catalog has no symbol and is skipped.
        var ticker = target.ProviderSymbol;
        if (ticker == null)
            return;
        // Yahoo has NOTHING for some listings (closed-end funds like PSUS, fresh IPOs): no stats
        // modules at all, or every field zero. That used to end the sync, leaving the stored pair
        // at 0/0 forever — even when EDGAR carries an authoritative cover-page count and this same
        // cycle just stored a close to price it. Substitute an empty stats object and fall
        // through: the EDGAR share count still lands, the market cap falls back to shares × the
        // latest stored close (the #5238 branch), and a ticker with no EDGAR anchor either writes
        // nothing, exactly as before (every write below is conditional).
        var stats = await _yahooClient.GetKeyStatistics(ticker) ?? new KeyStatistics();

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        await using var transaction = await stockRepo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var lockedSeries = await LockPriceSeries(stockRepo, target, cancellationToken);
        if (lockedSeries is not { IsPrimary: true })
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(
                "Skipping key statistics for {Ticker}: it is no longer the primary listing on EquityIssuer {Id}",
                ticker,
                target.EquityIssuerId
            );
            return;
        }
        EquityIssuer stock = lockedSeries.Value.Stock;

        // A listed note has no equity share count or market cap, and Yahoo's figures for it are the
        // parent's, so a debt-presented issuer stores none and loses any written before.
        var presented = stock.Presentation.Listing.Security;
        if (await IsCapitalizationVenueOwned(scope, presented, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (presented.RegistrationType == ListedSecurityType.DebtSecurities)
        {
            var cleared = presented.SharesOutstanding != 0 || presented.MarketCapitalization > 0;
            if (cleared)
            {
                presented.SharesOutstanding = 0;
                presented.MarketCapitalization = 0;
                if (
                    !await SaveStockChanges(
                        stockRepo,
                        target.EquityIssuerId,
                        ticker,
                        cancellationToken
                    )
                )
                    return;
            }
            await transaction.CommitAsync(cancellationToken);
            if (cleared)
                _logger.LogInformation(
                    "Cleared share count and market cap for {Ticker}: its presentation is filed as debt",
                    ticker
                );
            return;
        }

        // The SEC cover-page count (dei:EntityCommonStockSharesOutstanding) is authoritative and
        // current; Yahoo's figure is per-share-class and lags corporate actions. Defer to EDGAR
        // for the share count when the issuer has an SEC fact, so Yahoo can't overwrite it with a
        // stale or single-class value (#3575/#2503). Uses the more-recently-filed of the
        // consolidated and per-class facts so a dual-class issuer frozen on a stale consolidated
        // value falls through to its current per-class total (#5158).
        var sharesProvider = scope.ServiceProvider.GetRequiredService<ISharesOutstandingProvider>();
        var edgarShares = await sharesProvider.GetCurrentSharesOutstanding(
            stock,
            cancellationToken
        );

        // A foreign private issuer (20-F/40-F filer) reports its cover-page count in ordinary
        // shares, a different unit from the US-listed ADR Yahoo prices. Yahoo returns the correct
        // market cap and the share base it was built on for the ticker, so reconciling it onto
        // the EDGAR ordinary base would inflate market cap by the ADR ratio (e.g. Latam Airlines
        // $16.7B -> $33T at ~2000x). Drop the EDGAR count for these issuers so Yahoo's figures
        // stand verbatim; the reconciliation stays in force for domestic 10-K/10-Q filers.
        if (
            edgarShares != null
            && await sharesProvider.IsForeignPrivateIssuer(stock, cancellationToken)
        )
            edgarShares = null;

        // The form-based guard above can't see a DOMESTIC filer whose US listing is still an ADS:
        // a company that lost foreign-private-issuer status files 10-K/10-Q while its cover page
        // keeps counting ordinary shares. So ask what it LISTED rather than what it files. The
        // 12(b) registration title for the stock's own ticker is already materialized on the
        // stock from that same cover page ("American Depositary Shares, each representing 13
        // Ordinary Shares"), and a depositary receipt is a different unit from the ordinary
        // shares counted beside it — so drop the EDGAR count exactly like the FPI path.
        //
        // This has to run BEFORE the ratio guard below and cannot be left to it: real deposit
        // ratios are small (ONC 13x, SNY and AZN 2x) and sit far inside the band where two counts
        // are still credible statements of the same unit, so the figures alone can never expose
        // them. ONC stored a $557B market cap against a true ~$42.9B for exactly this reason, and
        // the damage is invisible downstream because the stored pair stays self-consistent
        // (cap ÷ shares == the close). The ratio itself is never read out of the title — only the
        // fact that the listing is a receipt — so the repair is to stop rescaling, not to divide.
        if (
            edgarShares != null
            && ListedSecurityClassifier.IsAmericanDepositary(
                stock.Presentation.Listing.Security.RegistrationTitle
            )
        )
            edgarShares = null;

        // The cover-page count is the common's, so a listed preferred, warrant or right keeps the
        // feed's own per-ticker figures.
        if (edgarShares != null && presented.RegistrationType.IsNonEquity())
            edgarShares = null;

        // A last guard for issuers the two authoritative statements above miss: detect the unit
        // mismatch from the figures themselves, when the EDGAR count and Yahoo's own share base
        // are too far apart to be statements of the same unit. This catches an ADS issuer with no
        // registered title on record (AKTX, 80,000 ordinary per ADS) and stops a garbage EDGAR
        // count (ABTC 458x, CNDA 768x off any real basis) from poisoning the rescale. The
        // threshold is deliberately far above any corporate-action lag (see
        // MaxPlausibleSameUnitRatio), so a lagging reverse split — where EDGAR is right and the
        // rescale must proceed (#3575) — cannot trip it.
        var yahooShareBase = YahooShareBase(stats);
        if (
            edgarShares is > 0
            && ShareBasisPlausibility.IsUnitMismatch(edgarShares.Value, yahooShareBase)
        )
            edgarShares = null;

        // The feed's own pair can be on the wrong unit, and nothing above sees it because the
        // cover-page count is withheld for every depositary listing: for a receipt that stands
        // for hundreds of shares or more, a feed that counts the shares behind the receipts while
        // pricing one receipt states a cap inflated by that ratio, and its pair still agrees with
        // the close. The issuer's own count and registered ratio show the scale, so the pair is
        // withheld and any stored one cleared. Nothing is computed from the ratio: a title is
        // registered once and the ratio changes without it. The count is read as filed, because
        // a split recorded for such a listing is a ratio change that moved no underlying share,
        // and only when the filing's balance sheet agrees with it, because a cover-page count
        // typed in thousands beside a correct receipt count reads the same as this defect.
        if (
            yahooShareBase > 0
            && ListedSecurityClassifier.TryReadSharesPerReceipt(
                presented.RegistrationTitle,
                out var sharesPerReceipt
            )
            && sharesPerReceipt > 1
            && await sharesProvider.GetCorroboratedSharesOutstanding(stock, cancellationToken)
                is { } underlyingShares
            && ShareBasisPlausibility.CountsUnderlyingShares(
                underlyingShares,
                sharesPerReceipt,
                yahooShareBase
            )
        )
        {
            var withdrawn = presented.SharesOutstanding != 0 || presented.MarketCapitalization > 0;
            if (withdrawn)
            {
                presented.SharesOutstanding = 0;
                presented.MarketCapitalization = 0;
                if (
                    !await SaveStockChanges(
                        stockRepo,
                        target.EquityIssuerId,
                        ticker,
                        cancellationToken
                    )
                )
                    return;
            }
            await transaction.CommitAsync(cancellationToken);
            if (withdrawn)
                _logger.LogInformation(
                    "Cleared share count and market cap for {Ticker}: the feed counts the shares behind its depositary receipts",
                    ticker
                );
            return;
        }

        // Per-field conservative writes: only update on actual change, and never
        // overwrite a known value with 0 (treated as Yahoo "unknown" by the rest of
        // the codebase).
        //
        // Without an EDGAR base the stored pair comes entirely from Yahoo, and the share count
        // must be the base Yahoo built its market cap on (impliedSharesOutstanding when provided
        // — see YahooShareBase), NOT the quoted-listing sharesOutstanding. For a foreign ADR or
        // OTC ordinary Yahoo's market cap is the full-company figure while sharesOutstanding
        // counts only the US listing, so storing that count leaves the derived price
        // (cap ÷ shares) off by the ADR ratio / listing mix (CYATY 21x, SNHIY 12.8x, JHPCY 26x).
        var changed = false;
        if (
            edgarShares == null
            && yahooShareBase != 0
            && stock.Presentation.Listing.Security.SharesOutstanding != yahooShareBase
        )
        {
            stock.Presentation.Listing.Security.SharesOutstanding = yahooShareBase;
            changed = true;
        }
        // When the EDGAR count is the authoritative base (not dropped above), store it here too —
        // not only in the financial-facts importer — so the share count and the market cap
        // rescaled onto it below always land together and the stored pair is never split across
        // two bases between worker cycles. This is also the arbiter behind the facts importer's
        // own unit-mismatch guard: that guard refuses to overwrite a stored count that is credibly
        // on the listed-security basis, and when such a refusal goes stale (a large legitimate
        // issuance moved the true count), it is corrected here, where Yahoo's agreeing share base
        // proves the EDGAR count plausible.
        if (
            edgarShares is > 0
            && stock.Presentation.Listing.Security.SharesOutstanding != edgarShares.Value
        )
        {
            stock.Presentation.Listing.Security.SharesOutstanding = edgarShares.Value;
            changed = true;
        }
        // Reconcile Yahoo's market cap onto the authoritative EDGAR share base so it never
        // disagrees with SharesOutStanding by the share-count ratio (#3575/#2503). When Yahoo's own
        // market cap is unusable, fall back to EDGAR shares × the latest stored close (#5238) —
        // otherwise a corrected SharesOutStanding never gets a matching MarketCapitalization.
        decimal? currentPrice = null;
        if (stats.MarketCapitalization == 0 && edgarShares is > 0)
        {
            EquityDailyStockPriceRepository priceRepo =
                scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
            currentPrice = await priceRepo
                .GetTradedByStock(stock)
                .OrderByDescending(p => p.Date)
                .Select(p => (decimal?)p.Close)
                .FirstOrDefaultAsync(cancellationToken);
        }
        var marketCap = ReconcileMarketCap(
            edgarShares,
            stats.SharesOutstanding,
            stats.ImpliedSharesOutstanding,
            stats.MarketCapitalization,
            currentPrice
        );
        // The feed states its cap at its own live price; end on the stored close like the
        // restatement pass, or every enrichment would move the cap off the close shown beside it.
        if (marketCap > 0)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var from = today.AddDays(-MarketCapitalizationBasis.SnapshotLookbackDays);
            var bars = await scope
                .ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>()
                .GetTradedByListing(stock.Presentation.EquityListingId)
                .Where(price => price.Date >= from)
                .Select(price => new TradedBar(price.Date, price.Low, price.High, price.Close))
                .ToListAsync(cancellationToken);
            marketCap =
                MarketCapitalizationBasis.OnNewestClose(
                    stock.Presentation.Listing.Security.SharesOutstanding,
                    marketCap,
                    stock.Presentation.Listing.QuoteUnitMultiplier,
                    today,
                    bars
                ) ?? marketCap;
        }
        if (marketCap != 0 && stock.Presentation.Listing.Security.MarketCapitalization != marketCap)
        {
            stock.Presentation.Listing.Security.MarketCapitalization = marketCap;
            changed = true;
        }

        if (!changed)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (!await SaveStockChanges(stockRepo, target.EquityIssuerId, ticker, cancellationToken))
            return;
        await transaction.CommitAsync(cancellationToken);

        _logger.LogDebug(
            "Updated key stats for {Ticker}: shares={Shares} marketCap={MarketCap}",
            ticker,
            stats.SharesOutstanding,
            stats.MarketCapitalization
        );
    }

    private static async Task<bool> IsCapitalizationVenueOwned(
        IServiceScope scope,
        EquitySecurity security,
        CancellationToken cancellationToken
    )
    {
        foreach (
            var owner in scope.ServiceProvider.GetService<IEnumerable<IVenueCapitalizationOwner>>()
                ?? []
        )
            if (await owner.Owns(security, cancellationToken))
                return true;
        return false;
    }

    // When EDGAR is the authoritative share source the importer keeps EDGAR's SharesOutStanding,
    // so storing Yahoo's market cap verbatim leaves the two figures on different share bases —
    // they disagree by the share-count ratio (a reverse-split lag inflates market cap ~20x, COPR
    // #3575; a multi-class issuer understates Yahoo's shares ~2x, #2503). Rescale Yahoo's market
    // cap onto the EDGAR base (== EDGAR shares × the same implied price) so market cap stays
    // consistent with SharesOutStanding and the screener's derived price (market cap ÷ shares)
    // holds. Falls back to Yahoo's figure when there is no EDGAR count or no usable Yahoo share
    // base to rescale from. The caller passes edgarShares == null whenever the EDGAR count is in a
    // different unit from the listing Yahoo prices — a foreign private issuer (20-F/40-F) or a
    // domestic filer whose registered 12(b) title says it listed American Depositary Shares, both
    // of which count ordinary shares on the cover page, and any issuer whose EDGAR count and
    // Yahoo share base are too far apart to be statements of the same unit at all (see
    // ShareBasisPlausibility). Those keep Yahoo's self-consistent listed-security market cap
    // rather than being rescaled onto the ordinary base.
    //
    // The rescale must divide by the share base Yahoo actually built its market cap on. That is
    // impliedSharesOutstanding (the entity-wide count, all classes) when Yahoo provides it — NOT
    // sharesOutstanding, which covers only the quoted class. Dividing a full-company market cap
    // by a single-class count inflates every multi-class issuer by the class ratio (GOOGL stored
    // 9.23T against a true ~4.4T, DELL ~2x, UHAL ~10x). Only when Yahoo omits the implied count
    // is sharesOutstanding assumed to be the base, which keeps the #3575 reverse-split correction:
    // there the whole Yahoo quote lags the split, so cap ÷ (either stale base) × EDGAR shares
    // still lands on EDGAR shares × price.
    //
    // Yahoo sometimes returns no market cap at all (summaryDetail.marketCap missing — common for
    // multi-class issuers it hasn't reconciled, #5238): with no Yahoo market cap there is nothing
    // to rescale, and the figure would otherwise stay stale forever even after EDGAR's share count
    // is corrected. When a current price is available (the latest stored close), compute EDGAR
    // shares × price directly instead of leaving the stored value untouched.
    private static double ReconcileMarketCap(
        long? edgarShares,
        long yahooShares,
        long yahooImpliedShares,
        double yahooMarketCap,
        decimal? currentPrice = null
    )
    {
        var yahooShareBase = YahooShareBase(yahooImpliedShares, yahooShares);
        if (edgarShares is > 0 && yahooShareBase > 0 && yahooMarketCap > 0)
            return yahooMarketCap * ((double)edgarShares.Value / yahooShareBase);
        if (edgarShares is > 0 && currentPrice is > 0)
            return (double)edgarShares.Value * (double)currentPrice.Value;
        return yahooMarketCap;
    }

    private static long YahooShareBase(KeyStatistics stats) =>
        YahooShareBase(stats.ImpliedSharesOutstanding, stats.SharesOutstanding);

    // The share base Yahoo built its published market cap on: the entity-wide implied count when
    // provided, else the quoted-class count. The single definition shared by the unit-mismatch
    // guard and ReconcileMarketCap — the base the guard vets must always be the base the rescale
    // divides by, or a mismatch could be vetted against one figure and rescaled from another.
    private static long YahooShareBase(long yahooImpliedShares, long yahooShares) =>
        yahooImpliedShares > 0 ? yahooImpliedShares : yahooShares;

    private async Task SyncCompanyProfile(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        var ticker = target.ProviderSymbol;
        if (ticker == null)
            return;
        var profile = await _yahooClient.GetCompanyProfile(ticker);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Industry))
            return;

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var industryRepo = scope.ServiceProvider.GetRequiredService<IndustryRepository>();
        var sectorRepo = scope.ServiceProvider.GetRequiredService<SectorRepository>();
        await using var transaction = await stockRepo.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var lockedSeries = await LockPriceSeries(stockRepo, target, cancellationToken);
        if (lockedSeries is not { IsPrimary: true })
        {
            await transaction.RollbackAsync(cancellationToken);
            _logger.LogWarning(
                "Skipping company profile for {Ticker}: it is no longer the primary listing on EquityIssuer {Id}",
                ticker,
                target.EquityIssuerId
            );
            return;
        }
        EquityIssuer stock = lockedSeries.Value.Stock;

        // Upsert by case-insensitive name. Yahoo uses a small stable vocabulary, so
        // collisions are rare and a flat scan over Sector/Industry is fine — both tables
        // hold tens of rows at steady state. Materialize the lookup once per call.
        var sectorId = await UpsertSectorIfPresent(sectorRepo, profile.Sector, cancellationToken);
        var industry = await UpsertIndustry(
            industryRepo,
            profile.Industry,
            sectorId,
            cancellationToken
        );

        if (stock.IndustryId == industry.Id)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        stock.IndustryId = industry.Id;
        if (!await SaveStockChanges(stockRepo, target.EquityIssuerId, ticker, cancellationToken))
            return;
        await transaction.CommitAsync(cancellationToken);

        _logger.LogDebug(
            "Updated industry for {Ticker}: {Industry} (sector {Sector})",
            ticker,
            profile.Industry,
            profile.Sector ?? "?"
        );
    }

    private async Task<bool> SaveStockChanges(
        EquityIssuerRepository stockRepo,
        Guid commonStockId,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await stockRepo.SaveChanges();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            var stillExists = await stockRepo
                .GetCurrentDirectory()
                .AsNoTracking()
                .AnyAsync(s => s.Id == commonStockId, cancellationToken);
            if (stillExists)
                throw;

            _logger.LogWarning(
                "Skipping enrichment save for {Ticker}: EquityIssuer {Id} was removed during the write",
                ticker,
                commonStockId
            );
            return false;
        }
    }

    private static async Task<Guid?> UpsertSectorIfPresent(
        SectorRepository sectorRepo,
        string sectorName,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(sectorName))
            return null;

        var existing = await sectorRepo
            .GetAll()
            .FirstOrDefaultAsync(s => s.Name.ToLower() == sectorName.ToLower(), cancellationToken);
        if (existing != null)
            return existing.Id;

        var sector = new Equibles.CommonStocks.Data.Models.Taxonomies.Sector { Name = sectorName };
        sectorRepo.Add(sector);
        await sectorRepo.SaveChanges();
        return sector.Id;
    }

    private static async Task<Equibles.CommonStocks.Data.Models.Taxonomies.Industry> UpsertIndustry(
        IndustryRepository industryRepo,
        string industryName,
        Guid? sectorId,
        CancellationToken cancellationToken
    )
    {
        var existing = await industryRepo
            .GetAll()
            .FirstOrDefaultAsync(
                i => i.Name.ToLower() == industryName.ToLower(),
                cancellationToken
            );
        if (existing != null)
        {
            // Backfill the sector link if it was missing — newly-imported industries that
            // pre-dated the Sector taxonomy would otherwise stay unlinked. An already-linked
            // industry keeps its existing sector even when Yahoo classifies it differently.
            if (sectorId.HasValue && !existing.SectorId.HasValue)
            {
                existing.SectorId = sectorId;
                await industryRepo.SaveChanges();
            }
            return existing;
        }

        var industry = new Equibles.CommonStocks.Data.Models.Taxonomies.Industry
        {
            Name = industryName,
            SectorId = sectorId,
        };
        industryRepo.Add(industry);
        await industryRepo.SaveChanges();
        return industry;
    }

    // The forward-only start date, pulled back to cover a recent settled session that is missing
    // from the stored series (see GapHealWindowDays). Only a stock that actually has a hole widens
    // its window, so an up-to-date stock still costs zero Yahoo calls — the property the whole
    // cheap-cycle design rests on.
    private async Task<DateOnly> ResolveStartDate(
        PriceSeriesTarget target,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        if (target.RequiresFullHistory)
            return PriceHistoryFloor();

        if (!target.IsUs)
            return await ResolveCatalogStartDate(target, today, cancellationToken);

        var forwardOnly = await GetSyncStartDate(target, cancellationToken);

        // The heal only ever RIDES a fetch the forward-only date already demands — it must never
        // trigger one of its own. A stock that is fully current returns here untouched, so the
        // "current stocks cost zero Yahoo calls" property the whole cheap-cycle design rests on
        // survives, and so does its DB twin (no extra window query on quiet cycles). Without this
        // gate a holed-but-otherwise-current stock re-fetched on EVERY cycle for the life of the
        // window: for the 2026-07-24 upstream outage that is ~5,500 stocks × ~11 quiet cycles a
        // day against the shared request budget — a ten-day self-inflicted fetch storm. The same
        // gate bounds two structural cases to one attempt per settled session, riding a fetch that
        // was happening anyway: a thin stock that simply does not trade every session (whose
        // rolling window always contains "holes"), and an unmodeled market-wide closure (a
        // mourning day / weather closure UsMarketCalendar does not list), which holes the entire
        // universe at once.
        if (!HasFetchWindow(target, forwardOnly, today))
            return forwardOnly;

        // Past the same gate, pull the start back over the resettle window so the response carries
        // the recently-stored bars whose OHLC/volume may not have settled yet (see
        // ResettleStoredBars). Same ride-along rule as the heal below: it widens a request that was
        // already being made, never triggers one, so an up-to-date stock still costs zero calls.
        var startDate = Min(
            forwardOnly,
            ResettleWindowStart(today, _scraperOptions.VolumeResettleWindowDays)
        );

        var windowStart = today.AddDays(-GapHealWindowDays);
        // Already reaching back past the window (a never-synced stock, one mid-backfill, or a
        // resettle window widened past the heal window) — it is going to re-request those sessions
        // anyway, so there is nothing to widen.
        if (startDate <= windowStart)
            return startDate;

        List<DateOnly> storedDates;
        DateOnly? earliestStored;
        using (var scope = _scopeFactory.CreateScope())
        {
            EquityDailyStockPriceRepository repo =
                scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
            storedDates = await repo.GetByListing(target.EquityListingId)
                .Where(p => p.Date >= windowStart && p.Date < today)
                .Select(p => p.Date)
                .ToListAsync(cancellationToken);
            // The stock's first bar EVER, not first-in-window: the discriminator between "listed
            // mid-window" and "the feed failed to serve the window's leading edge" (see
            // FindEarliestGap). An aggregate on the (EquityListingId, Date) index.
            earliestStored = await repo.GetByListing(target.EquityListingId)
                .MinAsync(p => (DateOnly?)p.Date, cancellationToken);
        }

        var earliestGap = FindEarliestGap(
            storedDates,
            windowStart,
            today,
            hasHistoryBeforeWindow: earliestStored < windowStart
        );
        return earliestGap is { } gap && gap < startDate ? gap : startDate;
    }

    private static DateOnly Min(DateOnly left, DateOnly right) => left < right ? left : right;

    // The catalog-market twin of the US rule above, with one more case. Once a venue keeps a listing's
    // series current the Yahoo-owned latest date freezes, so the forward-only start would open a window
    // on every cycle over a range growing by one session a day; a covered listing instead fetches the
    // bounded resettle-and-heal window once per CoveredListingFetchIntervalHours, and still fetches
    // from the floor while it has no Yahoo-owned rows at all. There is no venue calendar, so the
    // window is re-requested as a whole and only returned bars prove the venue's trading dates.
    private async Task<DateOnly> ResolveCatalogStartDate(
        PriceSeriesTarget target,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        DateOnly? latestYahoo;
        DateOnly? latestVenue;
        using (var scope = _scopeFactory.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
            latestYahoo = await repo.GetByListing(target.EquityListingId)
                .YahooOwned()
                .MaxAsync(p => (DateOnly?)p.Date, cancellationToken);
            latestVenue = await repo.GetByListing(target.EquityListingId)
                .VenueOwned()
                .MaxAsync(p => (DateOnly?)p.Date, cancellationToken);
        }
        return ResolveCatalogStartDate(
            latestYahoo,
            latestVenue,
            target.YahooPriceSyncAttemptedAt,
            today,
            DateTime.UtcNow,
            PriceHistoryFloor(),
            _scraperOptions
        );
    }

    // Pure so the cadence rule is pinnable without a database. Returns today when no fetch is due:
    // HasFetchWindow treats a start on or after today as "already current" for a catalog market.
    internal static DateOnly ResolveCatalogStartDate(
        DateOnly? latestYahooOwned,
        DateOnly? latestVenueOwned,
        DateTime? syncAttemptedAt,
        DateOnly today,
        DateTime utcNow,
        DateOnly floor,
        YahooPriceScraperOptions options
    )
    {
        var covered =
            latestVenueOwned != null
            && (latestYahooOwned == null || latestVenueOwned > latestYahooOwned);
        // Covered through the latest weekday session; a weekend after Friday's bar is not a gap.
        if (
            covered
            && !YahooListingSource.HasWeekdaySession(latestVenueOwned.Value.AddDays(1), today)
        )
        {
            var interval = TimeSpan.FromHours(
                Math.Max(1, options.CoveredListingFetchIntervalHours)
            );
            if (syncAttemptedAt != null && syncAttemptedAt > utcNow - interval)
                return today;
        }
        if (latestYahooOwned == null)
            return floor;
        var bounded = Min(
            ResettleWindowStart(today, options.VolumeResettleWindowDays),
            today.AddDays(-GapHealWindowDays)
        );
        // Start from the newer venue observation, but a stale venue cannot suppress a
        // missing settled session or shorten the uncovered gap to the resettle window.
        if (covered)
            return Min(latestVenueOwned.Value.AddDays(1), bounded);
        var forwardOnly = latestYahooOwned.Value.AddDays(1);
        // A weekend-only gap has nothing to serve; without this every listing refetched all weekend.
        if (forwardOnly < today && !YahooListingSource.HasWeekdaySession(forwardOnly, today))
            return today;
        return forwardOnly < today ? Min(forwardOnly, bounded) : forwardOnly;
    }

    // The earliest settled trading day in [windowStart, today) with no stored bar, or null when the
    // window is complete. Pure so the rule is pinnable without a database.
    //
    // The scan's starting point decides two opposite cases. A stock with bars OLDER than the window
    // has provably existed for all of it, so a missing session at the window's leading edge is a
    // real hole — scanning from the earliest IN-WINDOW bar instead would silently shorten the heal
    // window as an outage day slides toward its edge. A stock whose entire history STARTS inside
    // the window (a new listing) scans from its first bar, because the days before a listing
    // existed are not holes. A stock with nothing stored in the window at all has no gap to speak
    // of — that is plain staleness, which the forward-only start date already covers.
    private static DateOnly? FindEarliestGap(
        List<DateOnly> storedDates,
        DateOnly windowStart,
        DateOnly today,
        bool hasHistoryBeforeWindow
    )
    {
        if (storedDates.Count == 0)
            return null;

        var stored = storedDates.ToHashSet();
        var scanFrom = hasHistoryBeforeWindow ? windowStart : storedDates.Min();

        for (var date = scanFrom; date < today; date = date.AddDays(1))
        {
            if (UsMarketCalendar.IsTradingDay(date) && !stored.Contains(date))
                return date;
        }

        return null;
    }

    private async Task<DateOnly> GetSyncStartDate(
        PriceSeriesTarget target,
        CancellationToken cancellationToken
    )
    {
        return await SyncStartDate.Resolve<EquityDailyStockPriceRepository>(
            _scopeFactory,
            _workerOptions,
            // A venue bar lands on the session's own UTC date, one day ahead of what the feed
            // admits, so an unscoped latest date would close the fetch window for ever.
            repo =>
                repo.GetByListing(target.EquityListingId)
                    .YahooOwned()
                    .Select(p => p.Date)
                    .OrderByDescending(d => d),
            cancellationToken
        );
    }

    private HashSet<DateOnly> WarnAndCollectOverflowDates(
        List<HistoricalPrice> prices,
        string ticker
    )
    {
        var outOfRange = prices.Where(HasOverflowPrice).ToList();
        if (outOfRange.Count > 0)
        {
            var sample = outOfRange[0];
            _logger.LogWarning(
                "Skipping {Count} prices for {Ticker} exceeding numeric(18,4) limit. "
                    + "Sample: {Date} O={Open} H={High} L={Low} C={Close} AC={AdjClose}",
                outOfRange.Count,
                ticker,
                sample.Date,
                sample.Open,
                sample.High,
                sample.Low,
                sample.Close,
                sample.AdjustedClose
            );
        }

        return outOfRange.Select(p => p.Date).ToHashSet();
    }

    private HashSet<DateOnly> WarnAndCollectInvalidOhlcDates(
        List<HistoricalPrice> prices,
        string ticker
    )
    {
        var invalid = prices.Where(p => IsInvalidOhlc(p)).ToList();
        if (invalid.Count > 0)
        {
            var sample = invalid[0];
            _logger.LogWarning(
                "Skipping {Count} prices for {Ticker} with impossible OHLC. "
                    + "Sample: {Date} O={Open} H={High} L={Low} C={Close}",
                invalid.Count,
                ticker,
                sample.Date,
                sample.Open,
                sample.High,
                sample.Low,
                sample.Close
            );
        }

        return invalid.Select(p => p.Date).ToHashSet();
    }

    private static bool IsInvalidOhlc(HistoricalPrice price) =>
        !DailyBarGuards.IsValidOhlc(price.Open, price.High, price.Low, price.Close);

    private static bool HasOverflowPrice(HistoricalPrice p) =>
        DailyBarGuards.ExceedsPriceRange(p.Open)
        || DailyBarGuards.ExceedsPriceRange(p.High)
        || DailyBarGuards.ExceedsPriceRange(p.Low)
        || DailyBarGuards.ExceedsPriceRange(p.Close)
        || DailyBarGuards.ExceedsPriceRange(p.AdjustedClose);

    private async Task<HashSet<DateOnly>> GetExistingDates(
        PriceSeriesTarget target,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityDailyStockPriceRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();

        var dates = await repo.GetByListing(target.EquityListingId)
            .Where(p => p.Date >= startDate && p.Date <= endDate)
            .Select(p => p.Date)
            .ToListAsync(cancellationToken);

        return dates.ToHashSet();
    }
}
