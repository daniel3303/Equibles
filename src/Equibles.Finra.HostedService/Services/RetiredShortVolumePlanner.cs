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
        var requested = FinraImportScope
            .NormalizeRetiredTickers(inputs.TickersToSync)
            .ToHashSet(StringComparer.Ordinal);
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
        var linesOfIssuers = inputs
            .Listings.Where(listing => TickerNormalizer.NormalizeIdentity(listing.Ticker) != null)
            .ToLookup(listing =>
                (listing.EquityIssuerId, TickerNormalizer.NormalizeIdentity(listing.Ticker))
            );

        var admitted = new List<RetiredShortVolumeAdmission>();
        var refused = new List<RetiredShortVolumeRefusal>();
        var retiredBySymbol = inputs
            .Listings.Where(listing => !listing.Active && !string.IsNullOrEmpty(listing.Ticker))
            .GroupBy(listing => listing.Ticker, StringComparer.Ordinal)
            .Where(group => requested.Count == 0 || requested.Contains(group.Key))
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
                        ClaimsOn(candidate, inputs.Claims, linesOfIssuers),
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
            inputs.Listings.ToLookup(listing => listing.Ticker, StringComparer.Ordinal),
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
        // Both say when the symbol began to name this listing.
        var ownStart = new[]
        {
            candidate.ListedOn,
            inputs.SymbolStarts.StartOf(candidate.Reference),
        }.Max();
        var afterSibling = siblings
            .Where(sibling => sibling.DelistedOn < through)
            .Max(sibling => sibling.DelistedOn)
            ?.AddDays(1);
        var afterFormerSymbol = inputs
            .FormerSymbols.LastUnderAnotherSymbol(candidate.Id, candidate.Ticker)
            ?.AddDays(1);
        from = new[] { inputs.Floor, ownStart, afterSibling, afterFormerSymbol }.Max().Value;
        if (from > through)
            return RetiredShortVolumeRefusalReason.EmptyAdmittedWindow;

        var proven = AfterOtherIssuers(candidate, from, ownStart, afterSibling, claims);
        var storedDates = inputs
            .StoredDates[candidate.Id]
            .Where(date => date <= through)
            .Order()
            .ToList();
        if (Derive(storedDates, candidate.EquityIssuerId, claims) is { } stored)
            // The stored rows show an earlier holder's run and a later one. The later run is the start
            // only when nothing else says it: this backfill files the newest dates first, so its own
            // unfinished rows form such a run, and starting there would drop every older date.
            proven = proven is { } start
                ? Later(start, stored.EarlierHolder.End.AddDays(1))
                : AfterOtherIssuers(
                    candidate,
                    Later(from, stored.StartsOn),
                    stored.StartsOn,
                    afterSibling,
                    claims
                );
        if (proven is not { } first)
            return RetiredShortVolumeRefusalReason.ConflictingIssuerEvidence;
        from = first;
        return from > through ? RetiredShortVolumeRefusalReason.EmptyAdmittedWindow : null;
    }

    private static DateOnly Later(DateOnly one, DateOnly other) => one > other ? one : other;

    // The first date from the given one on that belongs to the listing despite the other issuers that
    // stated its symbol, or null when none does. An issuer's filings vouch for the slack days either
    // side of them, and it may trade on for months after its last one.
    private static DateOnly? AfterOtherIssuers(
        RetiredShortVolumeListing candidate,
        DateOnly from,
        DateOnly? ownStart,
        DateOnly? afterSibling,
        IReadOnlyCollection<SymbolClaim> claims
    )
    {
        var through = candidate.DelistedOn.Value;
        var ownFirst = claims
            .Where(claim => claim.EquityIssuerId == candidate.EquityIssuerId)
            .Min(claim => (DateOnly?)claim.FirstFiled);
        var others = claims
            .Where(claim =>
                claim.EquityIssuerId != candidate.EquityIssuerId
                && claim.FirstFiled <= through.AddDays(StatementSlackDays)
            )
            .ToList();
        // A claim still made at the delisting, or beside the listing's own issuer's, overlaps it, and
        // nothing tells their dates apart.
        if (
            others.Any(claim =>
                claim.LastFiled.AddDays(StatementSlackDays) >= from
                && (claim.LastFiled >= through || ownFirst <= claim.LastFiled)
            )
        )
            return null;

        // An earlier claim is over once something shows the listing began, or another holder ended,
        // after it. The first imported date shows neither, so a claim that ended before it still
        // counts. Without such proof only the own issuer's first statement tells the holders apart.
        var open = others
            .Where(claim =>
                !(ownStart > claim.LastFiled)
                && !(afterSibling > claim.LastFiled.AddDays(StatementSlackDays))
            )
            .ToList();
        if (open.Count == 0)
            return from;
        if (ownFirst is not { } stated)
            return null;

        var clear = open.Select(claim => claim.LastFiled.AddDays(StatementSlackDays + 1))
            .Append(stated)
            .Append(from)
            .Max();
        return clear <= through ? clear : null;
    }

    // Evidence keeps only the separator-free symbol, so ABC-PA and ABCPA read alike. An issuer whose
    // lines at the time of a claim spell the symbol differently from the candidate, and never like it,
    // stated its own line, not the candidate's. A line it listed only later explains no earlier claim.
    // This is the rule of ListingSymbolStartDeriver with letter case and dates kept.
    private static List<SymbolClaim> ClaimsOn(
        RetiredShortVolumeListing candidate,
        ILookup<string, SymbolClaim> claims,
        ILookup<(Guid, string), RetiredShortVolumeListing> linesOfIssuers
    )
    {
        var symbol = TickerNormalizer.NormalizeIdentity(candidate.Ticker) ?? "";
        var spelled = DashSpelling(candidate.Ticker);
        return claims[symbol]
            .Where(claim =>
            {
                var lines = linesOfIssuers[(claim.EquityIssuerId, symbol)]
                    .Where(line => MayHaveTradedDuring(line, claim))
                    .ToList();
                return lines.Count == 0 || lines.Any(line => DashSpelling(line.Ticker) == spelled);
            })
            .ToList();
    }

    private static bool MayHaveTradedDuring(RetiredShortVolumeListing line, SymbolClaim claim) =>
        !(line.ListedOn > claim.LastFiled.AddDays(StatementSlackDays))
        && (line.Active || !(line.DelistedOn < claim.FirstFiled.AddDays(-StatementSlackDays)));

    private static string DashSpelling(string ticker) => ticker.Replace('.', '-');
}
