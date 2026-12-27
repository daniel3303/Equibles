using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

public sealed partial record CusipClassReading
{
    private const int MinimumOwnershipFilers = 2;

    /// <summary>
    /// Reads a number no record holds, which has no 13F titles of its own: the 12(b) title first,
    /// then the class titles Schedule 13D and 13G filers give it, then, for a number that traded
    /// under the main symbol, the main share's reading.
    /// </summary>
    public static CusipClassReading ReadUnrecorded(
        CusipHandoverEvidence evidence,
        string cusip,
        string symbol,
        IEnumerable<OwnershipClassTitle> ownershipTitles
    )
    {
        var registered = Registered(evidence, cusip, symbol);
        // Ownership filers name the share inside a unit, which does not make the unit common stock.
        if (registered?.Kind == ListedSecurityType.Units)
            return registered;
        var owned = OwnedKind(evidence, ownershipTitles);
        if (
            registered != null
            && owned != ListedSecurityType.Unknown
            && registered.IsCommon != (owned == ListedSecurityType.CommonShares)
        )
            return new(
                ListedSecurityType.Unknown,
                string.Empty,
                false,
                CusipClassSource.Both,
                Disputed: true
            );
        if (registered != null)
            return registered;
        if (owned != ListedSecurityType.Unknown)
            return new(owned, string.Empty, false, CusipClassSource.OwnershipFilings);
        var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
        if (symbol != mainSymbol)
            return Unread;
        return evidence.MainCusip == null
            ? OfSymbol(evidence, mainSymbol)
            : Read(evidence, evidence.MainCusip, mainSymbol);
    }

    // One filer can misname a class; two that agree against fewer do not.
    private static ListedSecurityType OwnedKind(
        CusipHandoverEvidence evidence,
        IEnumerable<OwnershipClassTitle> titles
    )
    {
        var kinds = titles
            .Select(title =>
                (
                    title.FilerCik,
                    Kind: title.Kind == ListedSecurityType.Units && !IsBundle(evidence, title.Title)
                        ? ListedSecurityType.CommonShares
                        : title.Kind
                )
            )
            .Where(entry =>
                entry.Kind is not (ListedSecurityType.Unknown or ListedSecurityType.Other)
            )
            .Distinct()
            .GroupBy(entry => entry.Kind)
            .Select(group => (Kind: group.Key, Filers: group.Count()))
            .OrderByDescending(entry => entry.Filers)
            .ToList();
        var total = kinds.Sum(entry => entry.Filers);
        return total >= MinimumOwnershipFilers && kinds[0].Filers * 2 > total
            ? kinds[0].Kind
            : ListedSecurityType.Unknown;
    }
}
