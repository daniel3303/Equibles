using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Finra.Repositories;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Finra.HostedService.Services.ListingSymbolStartRule;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Records, for each active US listing, the symbols that named it before its current one and the
/// span each did (<see cref="ListingFormerSymbolRule"/>). The FINRA imports map today's symbols
/// onto every historical file, so without the spans a renamed listing carries no daily
/// short-volume, short-interest or weekly off-exchange rows from before its rename. A new or widened span reopens
/// its newly covered dates for the imports to read again. Rows already filed under a former symbol
/// are never deleted here: a span whose proof goes only stops further filing.
/// </summary>
[Service]
public class ListingFormerSymbolService
{
    public const string EvidenceSource = "sec-cover-page-same-title";

    private readonly EquityListingRepository _listings;
    private readonly EquityIssuerTickerEvidenceRepository _evidence;
    private readonly IssuerSecurityRegistrationRepository _registrations;
    private readonly EquityListingFormerSymbolRepository _formerSymbols;
    private readonly DailyShortVolumeRepository _shortVolumes;
    private readonly FinraImportPartitionRepository _partitions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ListingFormerSymbolService> _logger;

    public ListingFormerSymbolService(
        EquityListingRepository listings,
        EquityIssuerTickerEvidenceRepository evidence,
        IssuerSecurityRegistrationRepository registrations,
        EquityListingFormerSymbolRepository formerSymbols,
        DailyShortVolumeRepository shortVolumes,
        FinraImportPartitionRepository partitions,
        TimeProvider timeProvider,
        ILogger<ListingFormerSymbolService> logger
    )
    {
        _listings = listings;
        _evidence = evidence;
        _registrations = registrations;
        _formerSymbols = formerSymbols;
        _shortVolumes = shortVolumes;
        _partitions = partitions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Re-derives every span from today's cover-page statements and stored rows, stores the
    /// difference, and reopens the import markers of the dates a span newly covers.
    /// </summary>
    /// <returns>The number of recorded spans after the refresh.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        var recorded = (
            await _formerSymbols.GetBySource(EvidenceSource).ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityListingId, row.Ticker));
        var claims = (
            await _evidence
                .GetAll()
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
            row => new SymbolClaim(row.EquityIssuerId, row.FirstFiled, row.LastFiled),
            StringComparer.Ordinal
        );
        var registered = await _registrations
            .GetAll()
            .Select(row => new
            {
                row.EquityIssuerId,
                row.TradingSymbol,
                row.Title,
            })
            .ToListAsync(cancellationToken);
        var registrations = registered
            .Where(row => !string.IsNullOrWhiteSpace(row.Title))
            .ToLookup(
                row => row.EquityIssuerId,
                row => (row.TradingSymbol, Title: row.Title.Trim())
            );
        var listings = await _listings
            .GetAll()
            .Where(listing => listing.MarketCountryCode == "US" && listing.Active)
            .Select(listing => new
            {
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);

        // Only a symbol the issuer registered under the same title as its current one can be the
        // same security's earlier symbol; its warrants, units or notes carry titles of their own.
        var candidates = listings
            .Select(listing =>
            {
                var symbol = TickerNormalizer.NormalizeIdentity(listing.Ticker);
                var lines = registrations[listing.EquityIssuerId].ToList();
                var title = lines
                    .Where(row => row.TradingSymbol == symbol)
                    .Select(row => row.Title)
                    .FirstOrDefault();
                return (
                    Listing: listing,
                    Symbol: symbol,
                    SameTitle: lines
                        .Where(row =>
                            title != null
                            && row.TradingSymbol != symbol
                            && string.Equals(row.Title, title, StringComparison.OrdinalIgnoreCase)
                        )
                        .Select(row => row.TradingSymbol)
                        .ToList()
                );
            })
            .Where(candidate => candidate.Symbol != null && candidate.SameTitle.Count > 0);

        var derived = new Dictionary<(Guid, string), ListingFormerSymbolRule.Span>();
        foreach (var (listing, symbol, sameTitle) in candidates)
        {
            // Only the rows filed under the current symbol: rows filed under a former one are the
            // span's own and would hold it in place.
            var firstRow = await _shortVolumes
                .GetHistoryByListingId(listing.Id)
                .Where(row => row.ListedTicker == listing.Ticker)
                .Select(row => (DateOnly?)row.Date)
                .MinAsync(cancellationToken);
            foreach (
                var span in ListingFormerSymbolRule.Derive(
                    symbol,
                    sameTitle,
                    listing.EquityIssuerId,
                    claims,
                    firstRow
                )
            )
            {
                derived[(listing.Id, span.Symbol)] = span;
            }
        }

        await Store(derived, recorded, cancellationToken);
        return derived.Count;
    }

    private async Task Store(
        IReadOnlyDictionary<(Guid, string), ListingFormerSymbolRule.Span> derived,
        IReadOnlyDictionary<(Guid, string), EquityListingFormerSymbol> recorded,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var transaction = await _formerSymbols.BeginTransaction(cancellationToken);

        var lapsed = recorded
            .Where(entry => !derived.ContainsKey(entry.Key))
            .Select(entry => entry.Value)
            .ToList();
        _formerSymbols.Delete(lapsed);
        foreach (var row in lapsed)
        {
            _logger.LogInformation(
                "Former symbol {Ticker} of listing {ListingId} is no longer proven; filed rows stay",
                row.Ticker,
                row.EquityListingId
            );
        }

        var newlyCovered =
            new List<(EquityListingFormerSymbol Row, DateOnly From, DateOnly Through)>();
        foreach (var ((listingId, ticker), span) in derived)
        {
            if (recorded.TryGetValue((listingId, ticker), out var row))
            {
                newlyCovered.AddRange(Move(row, span, now));
            }
            else
            {
                row = _formerSymbols.Add(
                    new EquityListingFormerSymbol
                    {
                        EquityListingId = listingId,
                        Ticker = ticker,
                        HeldFrom = span.HeldFrom,
                        HeldThrough = span.HeldThrough,
                        EvidenceSource = EvidenceSource,
                        RecordedAt = now,
                    }
                );
                newlyCovered.Add((row, span.HeldFrom, span.HeldThrough));
            }
        }

        await _formerSymbols.SaveChanges();
        foreach (var (row, from, through) in newlyCovered)
            await Reopen(row, from, through, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Moves a recorded span to the derived one and returns the dates it newly covers, at most one
    // range on either side; a span that narrows covers none.
    private static List<(EquityListingFormerSymbol Row, DateOnly From, DateOnly Through)> Move(
        EquityListingFormerSymbol row,
        ListingFormerSymbolRule.Span span,
        DateTime now
    )
    {
        var newlyCovered =
            new List<(EquityListingFormerSymbol Row, DateOnly From, DateOnly Through)>();
        if (span.HeldFrom < row.HeldFrom)
            newlyCovered.Add(
                (row, span.HeldFrom, Earlier(row.HeldFrom.AddDays(-1), span.HeldThrough))
            );
        if (span.HeldThrough > row.HeldThrough)
            newlyCovered.Add(
                (row, Later(row.HeldThrough.AddDays(1), span.HeldFrom), span.HeldThrough)
            );
        if (row.HeldFrom != span.HeldFrom || row.HeldThrough != span.HeldThrough)
        {
            row.HeldFrom = span.HeldFrom;
            row.HeldThrough = span.HeldThrough;
            row.RecordedAt = now;
        }
        return newlyCovered;
    }

    // Short interest needs none: its import re-fetches every stored date's missing listings. A
    // weekly partition is keyed by its week's first day, which may fall before the first covered
    // date; weeks FINRA no longer publishes keep their markers, since nothing reads them again.
    private async Task Reopen(
        EquityListingFormerSymbol row,
        DateOnly from,
        DateOnly through,
        CancellationToken cancellationToken
    )
    {
        var published = OffExchangeVolumeImportService.PublishedFrom(
            DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime)
        );
        var weeklyFrom = Later(from.AddDays(-6), published);
        var reopened = 0;
        foreach (
            var (dataset, start) in new[]
            {
                (Dataset: ShortVolumeImportService.Dataset, Start: from),
                (Dataset: OffExchangeVolumeImportService.Dataset, Start: weeklyFrom),
            }.Where(range => range.Start <= through)
        )
        {
            foreach (
                var prefix in new[]
                {
                    FinraImportScope.ListingUniversePrefix,
                    FinraImportScope.ListingFilterPrefix,
                }
            )
            {
                reopened += await _partitions
                    .GetRangeByScopePrefix(dataset, prefix, start, through)
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }
        _logger.LogInformation(
            "Former symbol {Ticker} names listing {ListingId} from {HeldFrom} through {HeldThrough}; reopened {Count} daily and weekly partitions in {From}..{Through}",
            row.Ticker,
            row.EquityListingId,
            row.HeldFrom,
            row.HeldThrough,
            reopened,
            from,
            through
        );
    }

    private static DateOnly Earlier(DateOnly first, DateOnly second) =>
        first < second ? first : second;

    private static DateOnly Later(DateOnly first, DateOnly second) =>
        first > second ? first : second;
}
