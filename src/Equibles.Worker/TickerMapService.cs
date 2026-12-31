using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.Worker;

[Service]
public class TickerMapService
{
    private const int LoggedTickers = 20;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TickerMapService> _logger;
    private readonly bool _reconcilesFundSymbols;
    private readonly bool _reconcilesCompanySymbols;

    public TickerMapService(
        IServiceScopeFactory scopeFactory,
        ILogger<TickerMapService> logger = null,
        IOptions<WorkerOptions> workerOptions = null
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger ?? NullLogger<TickerMapService>.Instance;
        _reconcilesFundSymbols = workerOptions?.Value.ReconcileReusedFundSymbols ?? false;
        _reconcilesCompanySymbols = workerOptions?.Value.ReconcileReusedCompanySymbols ?? false;
    }

    /// <summary>
    /// Maps stored primary tickers to stock ids. The default comparer is case-insensitive for
    /// sources that vary letter case of the SAME security's symbol. Sources whose casing is
    /// itself identity — FINRA writes preferred/when-issued suffixes in lowercase (TpC is a
    /// DIFFERENT security from TPC) — must pass <see cref="StringComparer.Ordinal"/>, or the
    /// case-fold silently merges two securities onto one stock.
    /// </summary>
    public async Task<Dictionary<string, Guid>> Build(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var query =
            tickersToSync?.Count > 0
                ? stockRepo.GetUsByTickers(tickersToSync)
                : stockRepo.GetCurrentUsListedCompanies();
        var delistedListings = stockRepo.GetDelistedListings();
        query = query.Where(stock =>
            !delistedListings.Any(listing =>
                listing.EquityIssuerId == stock.Id
                && listing.ListedTicker == UsEquityDirectory.MainLine(stock).Ticker
            )
        );

        var rows = await query
            .Select(s => new { Ticker = UsEquityDirectory.MainLine(s).Ticker, s.Id })
            .ToListAsync(cancellationToken);
        // Two active issuers claiming one ticker fail closed, as in BuildListed: materialising
        // straight into a dictionary threw on the duplicate key and halted every lane that maps.
        return rows.GroupBy(row => row.Ticker, comparer ?? StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(row => row.Id).Distinct().Count() == 1)
            .ToDictionary(
                group => group.Key,
                group => group.First().Id,
                comparer ?? StringComparer.OrdinalIgnoreCase
            );
    }

    /// <summary>
    /// Maps every current primary or authoritative exchange-traded reference ticker to its exact
    /// listing identity. Duplicate ticker claims fail closed instead of selecting an arbitrary filer.
    /// </summary>
    public async Task<Dictionary<string, ListedSecurityKey>> BuildListed(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var stocks = await stockRepo
            .GetCurrentUsListedCompanies()
            .Select(stock => new
            {
                stock.Id,
                Ticker = UsEquityDirectory.MainLine(stock).Ticker,
                ReferenceTickers = stock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var rawDelisted = await stockRepo
            .GetDelistedListings()
            .Select(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker))
            .ToListAsync(cancellationToken);
        var primaryByStock = stocks.ToDictionary(stock => stock.Id, stock => stock.Ticker);
        var delistedSet = rawDelisted
            .Select(listing =>
            {
                var primary = primaryByStock.GetValueOrDefault(listing.CommonStockId);
                var canonical =
                    primary != null
                    && string.Equals(
                        TickerNormalizer.NormalizeDashListed(listing.ListedTicker),
                        TickerNormalizer.NormalizeDashListed(primary),
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? primary
                        : listing.ListedTicker;
                return new ListedSecurityKey(listing.CommonStockId, canonical);
            })
            .ToHashSet();
        var requested =
            tickersToSync?.Count > 0
                ? tickersToSync.ToHashSet(comparer ?? StringComparer.OrdinalIgnoreCase)
                : null;
        var claims = stocks
            .SelectMany(stock =>
                new[] { stock.Ticker }
                    .Concat(stock.ReferenceTickers ?? [])
                    .Where(ticker => !string.IsNullOrWhiteSpace(ticker))
                    .Distinct(comparer ?? StringComparer.OrdinalIgnoreCase)
                    .Select(ticker => new KeyValuePair<string, ListedSecurityKey>(
                        ticker,
                        new ListedSecurityKey(
                            stock.Id,
                            string.Equals(
                                TickerNormalizer.NormalizeDashListed(ticker),
                                TickerNormalizer.NormalizeDashListed(stock.Ticker),
                                StringComparison.OrdinalIgnoreCase
                            )
                                ? stock.Ticker
                                : ticker
                        )
                    ))
            )
            .Where(claim => requested == null || requested.Contains(claim.Key))
            .Where(claim => !delistedSet.Contains(claim.Value))
            .GroupBy(claim => claim.Key, comparer ?? StringComparer.OrdinalIgnoreCase)
            .Where(group =>
                group.Select(claim => claim.Value.CommonStockId).Distinct().Count() == 1
            )
            .Select(group => group.First());

        return claims.ToDictionary(
            claim => claim.Key,
            claim => claim.Value,
            comparer ?? StringComparer.OrdinalIgnoreCase
        );
    }

    /// <summary>
    /// <see cref="BuildListed"/> with each ticker resolved to its exact US listing. A ticker whose
    /// issuer has no single US listing under it (the directory lists it twice, or not in the US)
    /// is left out like any other ambiguous claim: throwing on one issuer halted every import that
    /// maps.
    /// </summary>
    public async Task<Dictionary<string, EquityListingReference>> BuildNativeListed(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        var source = await BuildListed(tickersToSync, cancellationToken, comparer);
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var issuerIds = source.Values.Select(row => row.CommonStockId).Distinct().ToList();
        var candidates = await repository
            .GetAll()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new EquityListingReference(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker
            ))
            .ToListAsync(cancellationToken);
        var mappings = candidates
            .GroupBy(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        var leftOut = source
            .Where(row => !mappings.ContainsKey(row.Value))
            .Select(row => row.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (leftOut.Count > 0)
            _logger.LogWarning(
                "Left {Count} ticker(s) with no single US listing out of the import map: {Tickers}",
                leftOut.Count,
                string.Join(", ", leftOut.Take(LoggedTickers))
            );
        return source
            .Where(row => mappings.ContainsKey(row.Value))
            .ToDictionary(
                row => row.Key,
                row => mappings[row.Value],
                comparer ?? StringComparer.OrdinalIgnoreCase
            );
    }

    /// <summary>
    /// Every current US primary, reference and secondary line with no ticker filter, and the
    /// secondary lines among them: each symbol's holder today, whatever subset an import syncs.
    /// </summary>
    public async Task<(
        Dictionary<string, EquityListingReference> Lines,
        Dictionary<string, EquityListingReference> Secondary
    )> BuildUnfilteredNativeListed(
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        var lines = await BuildNativeListed([], cancellationToken, comparer);
        var secondary = await BuildSecondaryNativeListed(
            lines.Keys,
            [],
            cancellationToken,
            comparer
        );
        foreach (var (ticker, listing) in secondary)
            lines.TryAdd(ticker, listing);
        return (lines, secondary);
    }

    /// <summary>
    /// The recorded first dates each symbol names its listing; a map built from today's tickers
    /// admits a listing on an earlier date only through <see cref="ListingSymbolStarts.Admitted"/>.
    /// </summary>
    public async Task<ListingSymbolStarts> LoadSymbolStarts(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        return new ListingSymbolStarts(
            await repository.GetSymbolStarts().AsNoTracking().ToListAsync(cancellationToken),
            await LoadFundStarts(scope, cancellationToken),
            Boundaries(await LoadCompanyStarts(scope, cancellationToken))
        );
    }

    // The imports count a week from its last calendar day, so a start on a day without trading would
    // admit the closed company's last whole week.
    private static IEnumerable<(Guid EquityListingId, string Ticker, DateOnly StartsOn)> Boundaries(
        IEnumerable<EquityListingCompanySymbolStart> starts
    )
    {
        foreach (var start in starts)
            if (start.OwedBefore is { } owedBefore)
                yield return (
                    start.EquityListingId,
                    start.Ticker,
                    UsMarketCalendar.NextOrSameTradingDay(owedBefore)
                );
    }

    /// <summary>
    /// The listings whose fails the import files by each row's own number, since a closed company used
    /// their symbol before them. None while the setting is off.
    /// </summary>
    public async Task<IReadOnlySet<(Guid EquityListingId, string Ticker)>> LoadReusedCompanySymbols(
        CancellationToken cancellationToken
    )
    {
        if (!_reconcilesCompanySymbols)
            return new HashSet<(Guid, string)>();
        using var scope = _scopeFactory.CreateScope();
        return (await LoadCompanyStarts(scope, cancellationToken))
            .Select(start => (start.EquityListingId, start.Ticker))
            .ToHashSet();
    }

    // Those an enabled refresh has recorded as owing the dates they refuse.
    private async Task<List<EquityListingCompanySymbolStart>> LoadCompanyStarts(
        IServiceScope scope,
        CancellationToken cancellationToken
    ) =>
        _reconcilesCompanySymbols
            ? await scope
                .ServiceProvider.GetRequiredService<EquityListingRepository>()
                .GetCompanySymbolStarts()
                .AsNoTracking()
                .Where(start => start.OwedBefore != null)
                .ToListAsync(cancellationToken)
            : [];

    /// <summary>
    /// The fund starts of <see cref="LoadSymbolStarts"/> alone, for the fails-to-deliver import: a
    /// cover-page start that lifts does not have that import's dates read again.
    /// </summary>
    public async Task<ListingSymbolStarts> LoadFundSymbolStarts(CancellationToken cancellationToken)
    {
        if (!_reconcilesFundSymbols)
            return ListingSymbolStarts.None;
        using var scope = _scopeFactory.CreateScope();
        return new ListingSymbolStarts([], await LoadFundStarts(scope, cancellationToken));
    }

    private async Task<List<EquityListingFundSymbolStart>> LoadFundStarts(
        IServiceScope scope,
        CancellationToken cancellationToken
    ) =>
        _reconcilesFundSymbols
            ? await FundSymbolStarts.LoadActing(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                cancellationToken
            )
            : [];

    /// <summary>
    /// The recorded spans each former symbol named its listing; a map built from today's tickers
    /// files a former symbol's rows only through the <see cref="ListingFormerSymbols"/> overlay.
    /// </summary>
    public async Task<ListingFormerSymbols> LoadFormerSymbols(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        return new ListingFormerSymbols(
            await repository.GetFormerSymbols().AsNoTracking().ToListAsync(cancellationToken)
        );
    }

    /// <summary>
    /// The other directory-listed US lines of current filers, per
    /// <see cref="SecondaryListingClaims"/>; <paramref name="claimedTickers"/> are the keys the
    /// caller's map already holds.
    /// </summary>
    public async Task<Dictionary<string, EquityListingReference>> BuildSecondaryNativeListed(
        ICollection<string> claimedTickers,
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        return await SecondaryListingClaims.Build(
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>(),
            scope.ServiceProvider.GetRequiredService<EquityListingRepository>(),
            claimedTickers,
            tickersToSync,
            comparer ?? StringComparer.OrdinalIgnoreCase,
            cancellationToken
        );
    }
}
