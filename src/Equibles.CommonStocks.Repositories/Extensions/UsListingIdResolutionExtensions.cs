using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

/// <summary>
/// Reads the US listing a <see cref="UsListingId"/> names, whatever became of it and whoever has its ticker now, never the
/// line its company trades today.
/// </summary>
public static class UsListingIdResolutionExtensions
{
    /// <summary>
    /// The US listing with this ID and its company, or nulls. A listing abroad is read as MIC:TICKER. A company no line
    /// presents, such as a co-registrant, comes back presented by the named line: that one instance is untracked and
    /// never stored, and readers print the company by its presented line.
    /// </summary>
    public static async Task<(EquityIssuer Stock, EquityListing Listing)> ResolveUsListingById(
        this EquityIssuerRepository repository,
        Guid listingId,
        CancellationToken cancellationToken = default
    )
    {
        var owner = await repository
            .GetListings()
            .Where(listing => listing.Id == listingId && listing.MarketCountryCode == "US")
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                Presented = listing.Security.Issuer.Presentation != null,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner == null)
            return (null, null);
        var companies = owner.Presented
            ? repository.GetAll()
            : repository.GetAll().AsNoTrackingWithIdentityResolution();
        var stock = await companies.SingleAsync(
            issuer => issuer.Id == owner.EquityIssuerId,
            cancellationToken
        );
        var line = stock
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Id == listingId);
        if (!owner.Presented)
            stock.Presentation = new EquityIssuerPresentation
            {
                Issuer = stock,
                EquityIssuerId = stock.Id,
                Listing = line,
                EquityListingId = line.Id,
            };
        return (stock, line);
    }

    /// <summary>
    /// The days of a US listing's stored history that can be its own. Its recorded start and end come first. A missing one
    /// is taken from another listing that held the ticker, since two never hold one at once: a line that trades began after
    /// an earlier holder's end, and one that ended without a date ended before the holder that trades began. A line that had
    /// another ticker before keeps its open start, because its history is older than its hold on this one. Nothing else is
    /// inferred, so a line no date places stays open.
    /// </summary>
    public static async Task<UsListingDays> GetOwnDays(
        this EquityIssuerRepository repository,
        EquityListing listing,
        CancellationToken cancellationToken = default
    )
    {
        var holders = await repository
            .GetUsTickerHolders(listing.Ticker)
            .ToListAsync(cancellationToken);
        var line = holders.Single(holder => holder.ListingId == listing.Id);
        return DaysOf(line, holders) with
        {
            Siblings =
            [
                .. holders
                    .Where(holder => holder != line && holder.EquityIssuerId == line.EquityIssuerId)
                    .Select(holder => DaysOf(holder, holders)),
            ],
        };
    }

    private static UsListingDays DaysOf(UsTickerHolder line, List<UsTickerHolder> holders)
    {
        var others = holders.Where(holder => holder != line).ToList();
        var end = line.Active ? null : line.DelistedOn;
        var earlierEnd = others
            .Where(other => !other.Active && (line.Active || end != null && other.DelistedOn < end))
            .Max(other => other.DelistedOn);
        var began = line.Renamed
            ? null
            : new[] { line.SymbolStartsOn, earlierEnd?.AddDays(1) }.Max();
        var successorStart = others
            .Where(other => other.Active)
            .Min(other => other.SymbolStartsOn ?? (other.Renamed ? null : other.ListedOn));
        return new UsListingDays(
            line.ListedOn ?? began,
            line.Active ? null : end ?? successorStart?.AddDays(-1)
        );
    }

    /// <summary>
    /// <paramref name="reply"/>, about a ticker several departed companies had, followed by the lines to choose from. One
    /// whose company trades under another US ticker now is named by that ticker, except a fund whose main line is another
    /// security: that is a sibling fund, not its successor.
    /// </summary>
    public static async Task<string> NameFormerLines(
        this EquityIssuerRepository repository,
        string reply,
        string ticker
    )
    {
        var owners = repository.GetRetiredUsTickerOwnerIds(ticker);
        var lines = await repository
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.Ticker == ticker
                && owners.Contains(listing.Security.EquityIssuerId)
            )
            .OrderBy(listing => listing.DelistedOn)
            .ThenBy(listing => listing.Id)
            .Take(CommonStockRepositoryExtensions.MaxNamedCandidates + 1)
            .Select(listing => new
            {
                Company = listing.Security.Issuer.Name,
                Listing = listing,
                CurrentUsTicker = UsEquityDirectory
                    .MainLine(listing.Security.Issuer)
                    .MarketCountryCode == "US"
                && UsEquityDirectory.MainLine(listing.Security.Issuer).Active
                && (
                    UsEquityDirectory.MainLine(listing.Security.Issuer).EquitySecurityId
                        == listing.EquitySecurityId
                    || !UsEquityDirectory.IsFundRegistrant(listing.Security.Issuer)
                )
                    ? UsEquityDirectory.MainLine(listing.Security.Issuer).Ticker
                    : null,
            })
            .AsNoTracking()
            .ToListAsync();
        return NameLines(
            reply,
            lines.Select(line =>
                UsListingId.Describe(line.Company, line.Listing, line.CurrentUsTicker)
            )
        );
    }

    /// <summary>
    /// <paramref name="reply"/>, about a ticker several companies trade under now, followed by the lines to choose from:
    /// the ones that make each company an owner of the ticker (<see cref="CommonStockRepositoryExtensions.GetUsTickerOwnerIds"/>).
    /// </summary>
    public static async Task<string> NameCurrentLines(
        this EquityIssuerRepository repository,
        string reply,
        string ticker
    )
    {
        var owners = repository.GetUsTickerOwnerIds(ticker);
        // A reference line claims its ticker in any state, so an ended one is part of the conflict and is named as ended.
        var lines = await repository
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.Ticker == ticker
                && (listing.IsReferenceListed || UsEquityDirectory.IsMainUsLine(listing))
                && owners.Contains(listing.Security.EquityIssuerId)
            )
            .OrderByDescending(listing => listing.Active)
            .ThenBy(listing => listing.Id)
            .Take(CommonStockRepositoryExtensions.MaxNamedCandidates + 1)
            .Select(listing => new { Company = listing.Security.Issuer.Name, Listing = listing })
            .AsNoTracking()
            .ToListAsync();
        return NameLines(
            reply,
            lines.Select(line => UsListingId.Describe(line.Company, line.Listing))
        );
    }

    private static string NameLines(string reply, IEnumerable<string> lines) =>
        CommonStockRepositoryExtensions.NameCandidates(
            reply,
            "Name the listing by its ID",
            [.. lines]
        );
}
