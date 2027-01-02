using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic.Intelligence;

/// <summary>
/// The 13F securities that are funds rather than operating companies, from authoritative records
/// only, never a name or ticker: a US listing on the exchange-traded product reference feed
/// (<see cref="EquityListing.IsReferenceListed"/>), and every listing of an issuer whose
/// presentation listing is one or that files Form N-PORT as a registered fund
/// (<see cref="FundSeries"/>, by its issuer link or its registrant CIK). Holder-overlap peers and
/// shareholder targets cover operating companies only.
/// </summary>
public sealed class FundSecurities
{
    /// <summary>No security is a fund.</summary>
    public static readonly FundSecurities None = new([], []);

    private readonly HashSet<HolderSecurityKey> _exchangeTradedListings;
    private readonly HashSet<Guid> _fundIssuers;

    public FundSecurities(
        IEnumerable<HolderSecurityKey> exchangeTradedListings,
        IEnumerable<Guid> fundIssuers
    )
    {
        _exchangeTradedListings = exchangeTradedListings.ToHashSet();
        _fundIssuers = fundIssuers.ToHashSet();
    }

    /// <summary>Whether a security is a fund: its issuer is one, or the listing trades as one.</summary>
    public bool IsFund(HolderSecurityKey security) =>
        _fundIssuers.Contains(security.IssuerId) || _exchangeTradedListings.Contains(security);

    /// <summary>Whether the issuer itself is a fund, so none of its listings is an operating company.</summary>
    public bool IsFundIssuer(Guid issuerId) => _fundIssuers.Contains(issuerId);

    /// <summary>
    /// Classifies <paramref name="issuerIds"/>, or every issuer when null. A listing that is its
    /// issuer's presentation listing makes the issuer a fund; another one marks only itself, so an
    /// operating company's exchange-traded note never makes the company a fund. Without
    /// <paramref name="series"/> only the listings decide.
    /// </summary>
    public static Task<FundSecurities> Load(
        IQueryable<EquityIssuer> issuers,
        IQueryable<FundSeries> series,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    ) => Load(issuers, series, issuerIds, cancellationToken, includeFormerReferenceListings: false);

    internal static async Task<FundSecurities> Load(
        IQueryable<EquityIssuer> issuers,
        IQueryable<FundSeries> series,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken,
        bool includeFormerReferenceListings
    )
    {
        if (issuerIds != null && issuerIds.Count == 0)
            return None;

        var scoped =
            issuerIds == null ? issuers : issuers.Where(issuer => issuerIds.Contains(issuer.Id));
        var listings = await scoped
            .SelectMany(issuer =>
                issuer.Securities.SelectMany(security =>
                    security.Listings.Select(listing => new
                    {
                        issuer.Id,
                        listing.Ticker,
                        listing.MarketCountryCode,
                        listing.IsReferenceListed,
                        listing.WasReferenceListed,
                        IsPresentation = UsEquityDirectory.MainLine(issuer).Id == listing.Id,
                    })
                )
            )
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && (
                    listing.IsReferenceListed
                    || includeFormerReferenceListings && listing.WasReferenceListed
                )
            )
            .ToListAsync(cancellationToken);
        var exchangeTraded = new List<HolderSecurityKey>();
        var fundIssuers = new HashSet<Guid>();
        foreach (var listing in listings)
            if (listing.IsPresentation)
                fundIssuers.Add(listing.Id);
            else
                exchangeTraded.Add(new HolderSecurityKey(listing.Id, listing.Ticker));
        if (series == null)
            return new FundSecurities(exchangeTraded, fundIssuers);

        var linked = await series
            .Where(fund =>
                fund.EquityIssuerId != null
                && (issuerIds == null || issuerIds.Contains(fund.EquityIssuerId.Value))
            )
            .Select(fund => fund.EquityIssuerId.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        fundIssuers.UnionWith(linked);

        if (issuerIds != null)
        {
            // Scoped reads ask about a handful of issuers; seeking their CIK spellings in
            // IX_FundSeries_RegistrantCik_SeriesId avoids scanning all 13k rows of FundSeries.
            var ciks = await scoped
                .Where(issuer => issuer.Cik != null)
                .Select(issuer => new { issuer.Id, issuer.Cik })
                .ToListAsync(cancellationToken);
            if (ciks.Count > 0)
            {
                var candidateCiks = new HashSet<string>(StringComparer.Ordinal);
                foreach (var issuer in ciks)
                {
                    if (string.IsNullOrEmpty(issuer.Cik))
                        continue;
                    candidateCiks.Add(issuer.Cik);
                    if (CikNormalizer.Canonicalize(issuer.Cik) is { Length: > 0 } canonical)
                    {
                        candidateCiks.Add(canonical);
                        if (canonical.Length < 10)
                            candidateCiks.Add(canonical.PadLeft(10, '0'));
                    }
                }
                if (candidateCiks.Count > 0)
                {
                    var matchedRegistrants = (
                        await series
                            .Where(fund =>
                                fund.RegistrantCik != null
                                && candidateCiks.Contains(fund.RegistrantCik)
                            )
                            .Select(fund => fund.RegistrantCik)
                            .Distinct()
                            .ToListAsync(cancellationToken)
                    )
                        .Select(CikNormalizer.Canonicalize)
                        .Where(cik => !string.IsNullOrEmpty(cik))
                        .ToHashSet(StringComparer.Ordinal);
                    if (matchedRegistrants.Count > 0)
                    {
                        fundIssuers.UnionWith(
                            ciks.Where(issuer =>
                                    CikNormalizer.Canonicalize(issuer.Cik) is { } cik
                                    && matchedRegistrants.Contains(cik)
                                )
                                .Select(issuer => issuer.Id)
                        );
                    }
                }
            }
            return new FundSecurities(exchangeTraded, fundIssuers);
        }

        var registrants = (
            await series
                .Where(fund => fund.RegistrantCik != null)
                .Select(fund => fund.RegistrantCik)
                .Distinct()
                .ToListAsync(cancellationToken)
        )
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => !string.IsNullOrEmpty(cik))
            .ToHashSet(StringComparer.Ordinal);
        if (registrants.Count > 0)
        {
            var ciks = await scoped
                .Where(issuer => issuer.Cik != null)
                .Select(issuer => new { issuer.Id, issuer.Cik })
                .ToListAsync(cancellationToken);
            fundIssuers.UnionWith(
                ciks.Where(issuer =>
                        CikNormalizer.Canonicalize(issuer.Cik) is { } cik
                        && registrants.Contains(cik)
                    )
                    .Select(issuer => issuer.Id)
            );
        }
        return new FundSecurities(exchangeTraded, fundIssuers);
    }
}
