using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.HostedService.Models;
using static Equibles.Finra.HostedService.Services.ListingSymbolStartRule;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Decides which retired US listings a historical FINRA symbol can be filed under, and on which
/// dates. Exchanges reuse symbols, so a retired listing gets only the dates no other listing or issuer
/// has a claim on, and none when that cannot be told. Symbols compare by exact case: FINRA writes
/// preferred suffixes in lowercase, so <c>TpC</c> is another security than <c>TPC</c>.
/// </summary>
public static class RetiredShortVolumePlanner
{
    public static RetiredShortVolumePlan Plan(RetiredShortVolumePlanInputs inputs)
    {
        var requested =
            inputs.TickersToSync?.Count > 0
                ? inputs.TickersToSync.ToHashSet(StringComparer.Ordinal)
                : null;
        // The current map leaves out a symbol two active listings share, but either may hold it, so
        // every active listing counts as a holder of its own symbol too.
        var activeHolders = inputs
            .ActiveHolders.Select(entry => (Symbol: entry.Key, Listing: entry.Value))
            .Concat(
                inputs
                    .Listings.Where(listing => listing.Active)
                    .Select(listing => (Symbol: listing.Ticker, Listing: listing.Reference))
            )
            .Distinct()
            .ToLookup(entry => entry.Symbol, entry => entry.Listing, StringComparer.Ordinal);
        var spellings = inputs
            .Listings.Where(listing => TickerNormalizer.NormalizeIdentity(listing.Ticker) != null)
            .ToLookup(
                listing =>
                    (listing.EquityIssuerId, TickerNormalizer.NormalizeIdentity(listing.Ticker)),
                listing => DashSpelling(listing.Ticker)
            );

        var admitted = new List<RetiredShortVolumeAdmission>();
        var refused = new List<RetiredShortVolumeRefusal>();
        var retiredBySymbol = inputs
            .Listings.Where(listing => !listing.Active && !string.IsNullOrEmpty(listing.Ticker))
            .GroupBy(listing => listing.Ticker, StringComparer.Ordinal)
            .Where(group => requested == null || requested.Contains(group.Key))
            .OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in retiredBySymbol)
        {
            var siblings = group.ToList();
            var candidates = siblings
                .Where(listing => IsCandidate(listing, inputs.Floor, inputs.DelistedBefore))
                .OrderBy(listing => listing.DelistedOn)
                .ThenBy(listing => listing.Id);
            foreach (var candidate in candidates)
            {
                var from = DateOnly.MinValue;
                var reason =
                    CollisionOf(candidate, siblings)
                    ?? WindowRefusal(
                        candidate,
                        siblings,
                        ClaimsOn(candidate, inputs.Claims, spellings),
                        inputs,
                        out from
                    );
                if (
                    reason == null
                    && RetiredShortVolumePlan.IsHeldByAnother(
                        candidate.Reference,
                        from,
                        candidate.DelistedOn.Value,
                        activeHolders,
                        inputs.SymbolStarts,
                        inputs.FormerSymbols
                    )
                )
                    reason = RetiredShortVolumeRefusalReason.SymbolHeldByAnotherListing;

                if (reason is { } refusal)
                    refused.Add(new(candidate.Reference, candidate.DelistedOn.Value, refusal));
                else
                    admitted.Add(new(candidate.Reference, from, candidate.DelistedOn.Value));
            }
        }

        return new RetiredShortVolumePlan(
            admitted,
            refused,
            activeHolders,
            inputs.SymbolStarts,
            inputs.FormerSymbols
        );
    }

    /// <summary>Whether the listing retired on a known date the backfill covers.</summary>
    internal static bool IsCandidate(
        RetiredShortVolumeListing listing,
        DateOnly floor,
        DateOnly delistedBefore
    ) => !listing.Active && listing.DelistedOn >= floor && listing.DelistedOn < delistedBefore;

    // A sibling without a delisting date may have held the symbol on any date, and two delisted the
    // same day leave no order between them.
    private static RetiredShortVolumeRefusalReason? CollisionOf(
        RetiredShortVolumeListing candidate,
        IReadOnlyCollection<RetiredShortVolumeListing> siblings
    )
    {
        if (siblings.Any(sibling => sibling.DelistedOn == null))
            return RetiredShortVolumeRefusalReason.UndatedInactiveSibling;
        return siblings.Count(sibling => sibling.DelistedOn == candidate.DelistedOn) > 1
            ? RetiredShortVolumeRefusalReason.TiedDelistingDate
            : null;
    }

    private static RetiredShortVolumeRefusalReason? WindowRefusal(
        RetiredShortVolumeListing candidate,
        IEnumerable<RetiredShortVolumeListing> siblings,
        IReadOnlyCollection<SymbolClaim> claims,
        RetiredShortVolumePlanInputs inputs,
        out DateOnly from
    )
    {
        var through = candidate.DelistedOn.Value;
        from = new[]
        {
            inputs.Floor,
            candidate.ListedOn,
            inputs.SymbolStarts.StartOf(candidate.Reference),
            siblings
                .Where(sibling => sibling.DelistedOn < through)
                .Max(sibling => sibling.DelistedOn)
                ?.AddDays(1),
        }
            .Max()
            .Value;
        if (from > through)
            return RetiredShortVolumeRefusalReason.EmptyAdmittedWindow;

        if (AfterOtherIssuers(candidate, from, claims) is not { } proven)
            return RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence;
        from = proven;
        return null;
    }

    // The first date from the given one on that no other issuer's cover pages vouch for, or null when
    // they leave none. An issuer's filings vouch for the slack days either side of them. Its claim
    // ends in a clean date only when it stopped before the delisting and before the listing's own
    // issuer first stated the symbol; otherwise the two overlap and nothing tells their dates apart.
    private static DateOnly? AfterOtherIssuers(
        RetiredShortVolumeListing candidate,
        DateOnly from,
        IReadOnlyCollection<SymbolClaim> claims
    )
    {
        var through = candidate.DelistedOn.Value;
        var ownFirst = claims
            .Where(claim => claim.EquityIssuerId == candidate.EquityIssuerId)
            .Min(claim => (DateOnly?)claim.FirstFiled);
        var reaching = claims
            .Where(claim =>
                claim.EquityIssuerId != candidate.EquityIssuerId
                && claim.FirstFiled <= through.AddDays(StatementSlackDays)
                && claim.LastFiled.DayNumber + StatementSlackDays >= from.DayNumber
            )
            .ToList();
        if (reaching.Any(claim => claim.LastFiled >= through || ownFirst <= claim.LastFiled))
            return null;

        // A listing date after the other issuer's last statement already proves the later start.
        var clear = reaching
            .Where(claim => !(candidate.ListedOn > claim.LastFiled))
            .Select(claim => claim.LastFiled.AddDays(StatementSlackDays + 1))
            .Append(from)
            .Max();
        return clear <= through ? clear : null;
    }

    // Evidence keeps only the separator-free symbol, so ABC-PA and ABCPA read alike. An issuer whose
    // own lines spell the symbol differently from the candidate, and never like it, stated its own
    // line, not the candidate's (the rule of ListingSymbolStartDeriver, with letter case kept).
    private static List<SymbolClaim> ClaimsOn(
        RetiredShortVolumeListing candidate,
        ILookup<string, SymbolClaim> claims,
        ILookup<(Guid, string), string> spellings
    )
    {
        var symbol = TickerNormalizer.NormalizeIdentity(candidate.Ticker) ?? "";
        var spelled = DashSpelling(candidate.Ticker);
        return claims[symbol]
            .Where(claim =>
                !spellings.Contains((claim.EquityIssuerId, symbol))
                || spellings[(claim.EquityIssuerId, symbol)].Contains(spelled)
            )
            .ToList();
    }

    private static string DashSpelling(string ticker) => ticker.Replace('.', '-');
}
