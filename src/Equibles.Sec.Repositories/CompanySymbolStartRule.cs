using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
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
    /// <param name="spelledAlike">Each company's US listings with the active one's exact symbol.</param>
    public static (SymbolNumberHolder Holder, Guid? ClosedListingId, Guid? ClosedIssuerId) HolderOf(
        Guid activeIssuerId,
        IEnumerable<Guid> issuers,
        ILookup<Guid, SpelledListing> spelledAlike
    )
    {
        var named = issuers.Distinct().ToList();
        if (named.Count == 0)
            return (SymbolNumberHolder.Nobody, null, null);
        if (named.Contains(activeIssuerId))
            return (
                named.Count == 1 ? SymbolNumberHolder.Own : SymbolNumberHolder.Shared,
                null,
                null
            );
        if (named.Count > 1)
            return (SymbolNumberHolder.Others, null, null);

        var listings = spelledAlike[named[0]].Take(2).ToList();
        return listings switch
        {
            [{ Delisted: true } closed] => (SymbolNumberHolder.Closed, closed.Id, named[0]),
            [_, _] => (SymbolNumberHolder.SeveralListings, null, null),
            _ => (SymbolNumberHolder.Others, null, null),
        };
    }

    /// <summary>The start the symbol's numbers prove, or the reason they prove none.</summary>
    /// <param name="activeCusips">Every stored number of the active company.</param>
    public static ReusedCompanySymbol Derive(
        EquityListingReference listing,
        IReadOnlyList<CompanySymbolNumber> numbers,
        IEnumerable<string> activeCusips
    )
    {
        ReusedCompanySymbol Without(
            CompanySymbolUnresolvedReason reason,
            Guid? closedListingId = null
        ) => new(listing, numbers, null, reason, closedListingId, null);

        if (numbers.Count == 0)
            return Without(CompanySymbolUnresolvedReason.NoNumber);
        var last = numbers
            .Where(number => number.Holder == SymbolNumberHolder.Closed)
            .MaxBy(number => number.LastSettledOn);
        if (last == null)
            return Without(
                numbers.Any(number => number.Holder == SymbolNumberHolder.SeveralListings)
                    ? CompanySymbolUnresolvedReason.SeveralClosedListings
                    : CompanySymbolUnresolvedReason.NoProvenNumber
            );

        var startsOn = last.LastSettledOn.AddDays(1);
        var old = numbers.Where(number => number.FirstSettledOn < startsOn).ToList();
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
        if (old.Any(number => activeIssuerParts.Contains(CusipIdentity.Issuer(number.Cusip) ?? "")))
            return Without(CompanySymbolUnresolvedReason.SameIssuer, last.ClosedListingId);
        if (old.Any(number => number.LastSettledOn >= startsOn))
            return Without(CompanySymbolUnresolvedReason.NumberOnBothSides, last.ClosedListingId);

        DateOnly? FirstFrom(params SymbolNumberHolder[] holders) =>
            numbers
                .Where(number =>
                    number.FirstSettledOn >= startsOn && holders.Contains(number.Holder)
                )
                .Min(number => (DateOnly?)number.FirstSettledOn);
        return new(
            listing,
            numbers,
            startsOn,
            null,
            last.ClosedListingId,
            FirstFrom(SymbolNumberHolder.Own, SymbolNumberHolder.Shared)
                ?? FirstFrom(SymbolNumberHolder.Nobody)
        );
    }

    /// <summary>
    /// Whose a stored row is that covers the given days: the closed listing's when each of them lies
    /// inside one proven number of it and inside no other number, or the reason it stays. Null for both
    /// when the row is not in question.
    /// </summary>
    public static (Guid? ClosedListingId, CompanySymbolRowOutcome? Unresolved) Place(
        ReusedCompanySymbol symbol,
        IReadOnlyList<DateOnly> days
    )
    {
        var placed = days.Select(day => Place(symbol, day)).Distinct().ToList();
        if (placed.Count == 1)
            return placed[0];
        return placed.Any(place => place.ClosedListingId != null)
            ? (null, CompanySymbolRowOutcome.PartOfWeek)
            : placed.FirstOrDefault(place => place.Unresolved != null);
    }

    private static (Guid? ClosedListingId, CompanySymbolRowOutcome? Unresolved) Place(
        ReusedCompanySymbol symbol,
        DateOnly day
    )
    {
        var covering = symbol.Numbers.Where(number => number.Covers(day)).Take(2).ToList();
        if (covering.Count == 0)
            return (
                null,
                day >= symbol.StartsOn
                    ? CompanySymbolRowOutcome.BetweenHolders
                    : CompanySymbolRowOutcome.NoNumber
            );
        if (covering.Count > 1)
            return (null, CompanySymbolRowOutcome.SeveralNumbers);
        var number = covering[0];
        return number.Holder switch
        {
            SymbolNumberHolder.Closed when symbol.StartsOn != null => (
                number.ClosedListingId,
                null
            ),
            SymbolNumberHolder.Closed => (null, CompanySymbolRowOutcome.NoStart),
            SymbolNumberHolder.Own => (null, null),
            SymbolNumberHolder.Nobody => (null, CompanySymbolRowOutcome.UnknownNumber),
            _ => (null, CompanySymbolRowOutcome.UnprovenNumber),
        };
    }
}
