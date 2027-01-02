using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Reads the symbol starts today's rows and cover pages support (<see cref="ListingSymbolStartRule"/>),
/// for every US listing or for one.
/// </summary>
[Service]
public class ListingSymbolStartDeriver
{
    private readonly EquityListingRepository _listings;
    private readonly EquityIssuerTickerEvidenceRepository _evidence;
    private readonly DailyShortVolumeRepository _shortVolumes;

    public ListingSymbolStartDeriver(
        EquityListingRepository listings,
        EquityIssuerTickerEvidenceRepository evidence,
        DailyShortVolumeRepository shortVolumes
    )
    {
        _listings = listings;
        _evidence = evidence;
        _shortVolumes = shortVolumes;
    }

    /// <summary>
    /// One supported start, with the rows it would keep from the listing: a cover page names an earlier
    /// holder of the symbol, and only the stored rows show when that holder's trading ended.
    /// </summary>
    /// <param name="Derivation">The start and the earlier holder's run it rests on.</param>
    /// <param name="EarlierRows">
    /// The stored daily rows under the symbol dated before it, or null when they were not read.
    /// </param>
    public sealed record DerivedStart(
        ListingSymbolStartRule.Derivation Derivation,
        int? EarlierRows
    );

    /// <summary>The start <see cref="Derive"/> keeps for a listing that is retired, or null.</summary>
    /// <param name="recorded">The stored starts of <see cref="ListingSymbolStartService.EvidenceSource"/>.</param>
    public static DerivedStart WhileRetired(
        IReadOnlyDictionary<(Guid, string), EquityListingSymbolStart> recorded,
        Guid listingId,
        string ticker
    ) =>
        recorded.GetValueOrDefault((listingId, ticker))
            is {
                WithdrawnFrom: not null,
                EarlierHolderFrom: { } from,
                EarlierHolderThrough: { } through,
            } start
            ? new DerivedStart(
                new ListingSymbolStartRule.Derivation(
                    start.StartsOn,
                    new ListingSymbolStartRule.RowRun(from, through)
                ),
                null
            )
            : null;

    /// <summary>
    /// The starts that cover pages and stored rows support together now. Neither is enough alone: a
    /// cover page shows who stated the symbol but not the last day it traded as theirs, and a gap in the
    /// rows does not say whose they were.
    /// </summary>
    /// <param name="recorded">The stored starts of <see cref="ListingSymbolStartService.EvidenceSource"/>.</param>
    /// <param name="onlyListingId">The listing to derive for, or null for all.</param>
    public async Task<Dictionary<(Guid ListingId, string Ticker), DerivedStart>> Derive(
        IReadOnlyDictionary<(Guid, string), EquityListingSymbolStart> recorded,
        Guid? onlyListingId,
        CancellationToken cancellationToken
    )
    {
        var evidence = _evidence.GetAll();
        var listings = _listings.GetAll().Where(listing => listing.MarketCountryCode == "US");
        if (onlyListingId is { } listingId)
        {
            var listed = await listings
                .Where(listing => listing.Id == listingId)
                .Select(listing => listing.Ticker)
                .SingleOrDefaultAsync(cancellationToken);
            var onlySymbol = TickerNormalizer.NormalizeIdentity(listed) ?? "";
            evidence = evidence.Where(row => row.Ticker == onlySymbol);
            // The claimants' own lines too, since their spelling says which line they stated.
            var claimants = evidence.Select(row => row.EquityIssuerId);
            listings = listings.Where(listing =>
                listing.Id == listingId || claimants.Contains(listing.Security.EquityIssuerId)
            );
        }
        var claims = (
            await evidence
                .GroupBy(row => new { row.Ticker, row.EquityIssuerId })
                .Select(group => new
                {
                    group.Key.Ticker,
                    group.Key.EquityIssuerId,
                    FirstFiled = group.Min(row => row.FiledDate),
                    LastFiled = group.Max(row => row.FiledDate),
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Ticker, StringComparer.Ordinal);
        var usListings = await listings
            .Select(listing => new
            {
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker,
                listing.Active,
            })
            .ToListAsync(cancellationToken);
        // Evidence keeps only the separator-free symbol, so ABC.U and ABCU read alike. An issuer whose
        // own lines spell the symbol differently from the candidate, and never like it, stated its
        // own line, not the candidate's.
        var spellings = usListings
            .Where(listing => TickerNormalizer.NormalizeIdentity(listing.Ticker) != null)
            .ToLookup(
                listing =>
                    (listing.EquityIssuerId, TickerNormalizer.NormalizeIdentity(listing.Ticker)),
                listing => TickerNormalizer.NormalizeDashListed(listing.Ticker)
            );
        var derivable = usListings
            .Where(listing => onlyListingId == null || listing.Id == onlyListingId)
            .ToList();

        var derived = new Dictionary<(Guid, string), DerivedStart>();
        // A withdrawn start on a retired listing waits unchanged until the listing trades again:
        // the imports map active listings only, so lifting it could never file its rows again.
        var retiredWithdrawn = derivable
            .Where(listing => !listing.Active)
            .Select(listing =>
                (Listing: listing, Start: WhileRetired(recorded, listing.Id, listing.Ticker))
            )
            .Where(entry => entry.Start != null);
        foreach (var (listing, start) in retiredWithdrawn)
            derived[(listing.Id, listing.Ticker)] = start;

        var candidates = derivable
            .Where(listing => listing.Active)
            .Select(listing =>
            {
                var symbol = TickerNormalizer.NormalizeIdentity(listing.Ticker) ?? "";
                var spelled = TickerNormalizer.NormalizeDashListed(listing.Ticker);
                return (
                    Listing: listing,
                    Claims: claims[symbol]
                        .Where(claim =>
                            !spellings.Contains((claim.EquityIssuerId, symbol))
                            || spellings[(claim.EquityIssuerId, symbol)].Contains(spelled)
                        )
                        .Select(claim => new ListingSymbolStartRule.SymbolClaim(
                            claim.EquityIssuerId,
                            claim.FirstFiled,
                            claim.LastFiled
                        ))
                        .ToList()
                );
            })
            .Where(candidate =>
                candidate.Claims.Any(claim =>
                    claim.EquityIssuerId != candidate.Listing.EquityIssuerId
                )
            );
        foreach (var (listing, symbolClaims) in candidates)
        {
            // Only the rows filed under the listing's current symbol: a renamed line keeps its
            // earlier symbol's rows, which say nothing about who held this one.
            var dates = await _shortVolumes
                .GetHistoryByListingId(listing.Id)
                .Where(row => row.ListedTicker == listing.Ticker)
                .OrderBy(row => row.Date)
                .Select(row => row.Date)
                .ToListAsync(cancellationToken);
            var derivation = recorded.GetValueOrDefault((listing.Id, listing.Ticker))
                is {
                    WithdrawnFrom: not null,
                    EarlierHolderFrom: { } from,
                    EarlierHolderThrough: { } through,
                } withdrawn
                ? ListingSymbolStartRule.Holds(
                    withdrawn.StartsOn,
                    new ListingSymbolStartRule.RowRun(from, through),
                    dates,
                    listing.EquityIssuerId,
                    symbolClaims
                )
                    ? new ListingSymbolStartRule.Derivation(
                        withdrawn.StartsOn,
                        new ListingSymbolStartRule.RowRun(from, through)
                    )
                    : null
                : ListingSymbolStartRule.Derive(dates, listing.EquityIssuerId, symbolClaims);
            if (derivation is { } start)
                derived[(listing.Id, listing.Ticker)] = new DerivedStart(
                    start,
                    dates.Count(date => date < start.StartsOn)
                );
        }
        return derived;
    }
}
