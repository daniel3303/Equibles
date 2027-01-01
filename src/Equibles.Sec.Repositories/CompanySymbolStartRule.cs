using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Repositories.Models;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Decides from the numbers of the fails archive when a symbol stopped naming a closed company and
/// started naming the active one, and which rows filed under it are proven to be the closed company's.
/// </summary>
public static class CompanySymbolStartRule
{
    /// <summary>Whose a number is, given the companies it resolves to.</summary>
    /// <param name="issuers">Every company a stored number, alias or listed evidence names for it.</param>
    /// <param name="spelledAlike">Every US listing with the active one's exact symbol.</param>
    public static (SymbolNumberHolder Holder, ClosedSymbolHolder Closed) HolderOf(
        Guid activeIssuerId,
        IEnumerable<Guid> issuers,
        IEnumerable<SpelledListing> spelledAlike
    )
    {
        var named = issuers.Distinct().ToList();
        if (named.Count == 0)
            return (SymbolNumberHolder.Nobody, null);
        if (named.Contains(activeIssuerId))
            return (named.Count == 1 ? SymbolNumberHolder.Own : SymbolNumberHolder.Shared, null);
        if (named.Count > 1)
            return (SymbolNumberHolder.Others, null);

        var listings = spelledAlike
            .Where(listing => listing.EquityIssuerId == named[0])
            .Take(2)
            .ToList();
        if (listings.Count > 1)
            return (SymbolNumberHolder.SeveralListings, null);
        return listings is [{ DelistedOn: { } delistedOn } closed]
            ? (SymbolNumberHolder.Closed, new(closed.Id, closed.EquityIssuerId, delistedOn))
            : (SymbolNumberHolder.Others, null);
    }

    /// <summary>The start the symbol's numbers prove, or the reason they prove none.</summary>
    /// <param name="activeCusips">Every stored number of the active company.</param>
    /// <param name="firstTradedOn">The active listing's first stored price, or null.</param>
    /// <param name="lastDelistedOn">The last day of any closed listing with the symbol.</param>
    public static ReusedCompanySymbol Derive(
        EquityListingReference listing,
        IReadOnlyList<CompanySymbolNumber> numbers,
        IEnumerable<string> activeCusips,
        DateOnly? firstTradedOn,
        DateOnly lastDelistedOn
    )
    {
        var firstOwnDay = Earlier(
            firstTradedOn,
            numbers
                .Where(number => number.Holder == SymbolNumberHolder.Own)
                .Min(number => (DateOnly?)number.FirstSettledOn)
        );
        ReusedCompanySymbol Without(
            CompanySymbolUnresolvedReason reason,
            ClosedSymbolHolder closed = null
        ) =>
            new(
                listing,
                numbers,
                null,
                reason,
                closed?.ListingId,
                firstOwnDay,
                numbers
                    .Where(number =>
                        number.Holder != SymbolNumberHolder.Own
                        && number.FirstSettledOn <= lastDelistedOn
                    )
                    .Select(number => number.LastSettledOn)
                    .Append(lastDelistedOn)
                    .Max()
                    .AddDays(1)
            );

        if (numbers.Count == 0)
            return Without(CompanySymbolUnresolvedReason.NoNumber);
        var proven = numbers.Where(number => number.Closed != null).ToList();
        if (proven.Count == 0)
            return Without(
                numbers.Any(number => number.Holder == SymbolNumberHolder.SeveralListings)
                    ? CompanySymbolUnresolvedReason.SeveralClosedListings
                    : CompanySymbolUnresolvedReason.NoProvenNumber
            );

        var last = proven.MaxBy(number => number.LastSettledOn);
        // A closed company's number can go on failing after the active listing began to trade, so its last
        // settlement alone would give the active listing's own days away.
        var startsOn = last.LastSettledOn.AddDays(1);
        if (firstOwnDay is { } own && own < startsOn)
            startsOn = own;

        // A number that settled under the symbol only from the start on, and that nobody is known to
        // hold, can only be the active company's.
        var activeIssuerParts = activeCusips
            .Concat(
                numbers
                    .Where(number =>
                        number.FirstSettledOn >= startsOn
                        && number.Holder == SymbolNumberHolder.Nobody
                    )
                    .Select(number => number.Cusip)
            )
            .Select(CusipIdentity.Issuer)
            .Where(part => part != null)
            .ToHashSet(StringComparer.Ordinal);
        if (
            numbers.Any(number =>
                (number.Closed != null || number.FirstSettledOn < startsOn)
                && activeIssuerParts.Contains(CusipIdentity.Issuer(number.Cusip) ?? "")
            )
        )
            return Without(CompanySymbolUnresolvedReason.SameIssuer, last.Closed);
        if (firstOwnDay <= proven.Max(number => number.Closed.DelistedOn))
            return Without(CompanySymbolUnresolvedReason.Overlap, last.Closed);
        if (
            numbers.Any(number =>
                number.Closed == null
                && number.FirstSettledOn < startsOn
                && number.LastSettledOn >= startsOn
            )
        )
            return Without(CompanySymbolUnresolvedReason.NumberOnBothSides, last.Closed);

        return new(listing, numbers, startsOn, null, last.Closed.ListingId, firstOwnDay, startsOn);
    }

    private static DateOnly? Earlier(DateOnly? left, DateOnly? right) =>
        left == null || right < left ? right : left;

    /// <summary>
    /// Whose a stored row is that covers the given days: the closed listing's when each of them is proven
    /// its, or the reason the row stays. Null for both when the row is not in question.
    /// </summary>
    /// <param name="namesNumber">
    /// Whether each row of the dataset is filed with a number. The fail of a day one number alone covers
    /// is that number's, whenever it settled. Any other row says nothing of whose it is, so a day after
    /// the closed listing's last proves nothing: the active one may trade already.
    /// </param>
    public static (ClosedSymbolHolder Closed, CompanySymbolRowOutcome? Unresolved) Place(
        ReusedCompanySymbol symbol,
        IReadOnlyList<DateOnly> days,
        bool namesNumber
    )
    {
        var placed = days.Select(day => Place(symbol, day, namesNumber)).Distinct().ToList();
        if (placed.Count == 1)
            return placed[0];
        return placed.Any(place => place.Closed != null)
            ? (null, CompanySymbolRowOutcome.PartOfWeek)
            : placed.FirstOrDefault(place => place.Unresolved != null);
    }

    private static (ClosedSymbolHolder Closed, CompanySymbolRowOutcome? Unresolved) Place(
        ReusedCompanySymbol symbol,
        DateOnly day,
        bool namesNumber
    )
    {
        var covering = symbol.Numbers.Where(number => number.Covers(day)).Take(2).ToList();
        if (covering.Count == 0)
            return (null, CompanySymbolRowOutcome.NoNumber);
        if (covering.Count > 1)
            return (null, CompanySymbolRowOutcome.SeveralNumbers);
        if (covering[0].Closed is not { } closed)
            return (
                null,
                covering[0].Holder switch
                {
                    SymbolNumberHolder.Own => null,
                    SymbolNumberHolder.Nobody => CompanySymbolRowOutcome.UnknownNumber,
                    _ => CompanySymbolRowOutcome.UnprovenNumber,
                }
            );
        if (symbol.StartsOn == null)
            return (null, CompanySymbolRowOutcome.NoStart);
        return !namesNumber && (day > closed.DelistedOn || day >= symbol.StartsOn)
            ? (null, CompanySymbolRowOutcome.AfterDelisting)
            : (closed, null);
    }
}
