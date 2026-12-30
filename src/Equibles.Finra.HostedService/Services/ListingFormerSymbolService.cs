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
/// short-volume, short-interest or weekly off-exchange rows from before its rename. Newly recorded
/// or expanded spans mark their newly covered dates owed on <see cref="Finra.Data.Models.FinraListingCoverage"/>
/// so delta backfill picks them up without invalidating whole-universe markers. Rows already filed
/// under a former symbol are never deleted here: a span whose proof goes only stops further filing.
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
    private readonly FinraListingCoverageRepository _coverage;
    private readonly FinraImportPartitionRepository _partitions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ListingFormerSymbolService> _logger;

    public ListingFormerSymbolService(
        EquityListingRepository listings,
        EquityIssuerTickerEvidenceRepository evidence,
        IssuerSecurityRegistrationRepository registrations,
        EquityListingFormerSymbolRepository formerSymbols,
        DailyShortVolumeRepository shortVolumes,
        FinraListingCoverageRepository coverage,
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
        _coverage = coverage;
        _partitions = partitions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Re-derives every span from today's cover-page statements and stored rows and stores the
    /// difference.
    /// </summary>
    /// <returns>The number of recorded spans after the refresh.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        // ListingFormerSymbolRule anchors on the first stored daily row under the listing's
        // current ticker; skip listings whose current ticker still has an unresolved owed daily
        // backfill so partial history cannot skew span bounds (without blocking on former-symbol
        // debt created by this service itself).
        var unresolvedClaims = (
            await _coverage
                .GetOwed(ShortVolumeImportService.Dataset)
                .Select(row => new { row.EquityListingId, row.SourceTicker })
                .ToListAsync(cancellationToken)
        )
            .Select(row => (row.EquityListingId, row.SourceTicker))
            .ToHashSet();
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
        var unresolvedListings = listings
            .Where(listing => unresolvedClaims.Contains((listing.Id, listing.Ticker)))
            .Select(listing => listing.Id)
            .ToHashSet();

        // Only a symbol the issuer registered under the same title as its current one can be the
        // same security's earlier symbol; its warrants, units or notes carry titles of their own.
        var candidates = listings
            .Where(listing => !unresolvedListings.Contains(listing.Id))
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

        await Store(derived, recorded, unresolvedListings, cancellationToken);
        return derived.Count
            + recorded.Values.Count(row => unresolvedListings.Contains(row.EquityListingId));
    }

    private async Task Store(
        IReadOnlyDictionary<(Guid, string), ListingFormerSymbolRule.Span> derived,
        IReadOnlyDictionary<(Guid, string), EquityListingFormerSymbol> recorded,
        IReadOnlySet<Guid> unresolvedListings,
        CancellationToken cancellationToken
    )
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        await using var transaction = await _formerSymbols.BeginTransaction(cancellationToken);

        var lapsed = recorded
            .Where(entry =>
                !unresolvedListings.Contains(entry.Key.Item1) && !derived.ContainsKey(entry.Key)
            )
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

        foreach (var ((listingId, ticker), span) in derived)
        {
            if (recorded.TryGetValue((listingId, ticker), out var row))
            {
                await Move(row, span, now, cancellationToken);
            }
            else
            {
                _formerSymbols.Add(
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
                await OweSpan(
                    listingId,
                    ticker,
                    span.HeldFrom,
                    span.HeldThrough,
                    now,
                    cancellationToken
                );
                _logger.LogInformation(
                    "Former symbol {Ticker} names listing {ListingId} from {HeldFrom} through {HeldThrough}",
                    ticker,
                    listingId,
                    span.HeldFrom,
                    span.HeldThrough
                );
            }
        }

        await _formerSymbols.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task Move(
        EquityListingFormerSymbol row,
        ListingFormerSymbolRule.Span span,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        if (row.HeldFrom == span.HeldFrom && row.HeldThrough == span.HeldThrough)
            return;

        var oldFrom = row.HeldFrom;
        var oldThrough = row.HeldThrough;
        row.HeldFrom = span.HeldFrom;
        row.HeldThrough = span.HeldThrough;
        row.RecordedAt = now;

        if (span.HeldThrough < oldFrom || span.HeldFrom > oldThrough)
        {
            await OweSpan(
                row.EquityListingId,
                row.Ticker,
                span.HeldFrom,
                span.HeldThrough,
                now,
                cancellationToken
            );
            return;
        }

        if (span.HeldFrom < oldFrom)
            await OweSpan(
                row.EquityListingId,
                row.Ticker,
                span.HeldFrom,
                oldFrom.AddDays(-1),
                now,
                cancellationToken
            );
        if (span.HeldThrough > oldThrough)
            await OweSpan(
                row.EquityListingId,
                row.Ticker,
                oldThrough.AddDays(1),
                span.HeldThrough,
                now,
                cancellationToken
            );
    }

    private async Task OweSpan(
        Guid listingId,
        string ticker,
        DateOnly from,
        DateOnly through,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        await SymbolStartPartitions.Owe(
            _coverage,
            listingId,
            ticker,
            from,
            through,
            now,
            cancellationToken,
            markAbsentIfNew: true
        );
        await SymbolStartPartitions.ReopenFiltered(_partitions, from, through, cancellationToken);
    }
}
