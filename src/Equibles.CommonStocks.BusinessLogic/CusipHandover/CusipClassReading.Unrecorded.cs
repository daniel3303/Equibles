using System.Text.RegularExpressions;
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
        var filers = ownershipTitles.ToList();
        var registered = Registered(evidence, cusip, symbol);
        // Ownership filers name the share inside a unit, which does not make the unit common stock.
        if (registered?.Kind == ListedSecurityType.Units)
            return registered;
        var owned = OwnedKind(evidence, filers);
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
            return owned == ListedSecurityType.Unknown
                ? registered
                : WithoutContradicted(
                    registered,
                    filers.Where(title => KindOf(evidence, title) == owned).ToList()
                );
        if (owned != ListedSecurityType.Unknown)
        {
            var titles = filers
                .Where(title => KindOf(evidence, title) == owned)
                .Select(title => title.Title)
                .ToList();
            var designators = titles
                .Select(title => ClassDesignator.OfTitle(title, owned))
                .Distinct()
                .ToList();
            // Filers name the ordinary share where the number is that of the receipt for it.
            var receipts = titles.Select(ClassDesignator.IsReceipt).Distinct().ToList();
            var isReceipt = receipts.Count == 1 ? receipts[0] : null;
            if (isReceipt == false && titles.Any(title => OrdinaryShare().IsMatch(title)))
                isReceipt = null;
            return new(owned, string.Empty, false, CusipClassSource.OwnershipFilings)
            {
                Designator = designators.Count == 1 ? designators[0] : null,
                IsDepositary = isReceipt,
            };
        }
        var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
        if (symbol != mainSymbol)
            return Unread;
        return evidence.MainCusip == null
            ? OfSymbol(evidence, mainSymbol)
            : Read(evidence, evidence.MainCusip, mainSymbol);
    }

    // A title is registered for a symbol, and the symbol can be the successor's by now. Filers who name
    // another class for the number, or a receipt for it, leave nobody sure of its class, so no key forms.
    // One that names none denies nothing: many leave it out.
    private static CusipClassReading WithoutContradicted(
        CusipClassReading registered,
        IReadOnlyCollection<OwnershipClassTitle> owned
    )
    {
        var named = owned
            .Select(title => (title.FilerCik, Class: NamedClass(title.Title, registered.Kind)))
            .Where(title => title.Class.Length > 0)
            .Distinct()
            .ToLookup(title => title.Class == registered.Designator);
        return registered with
        {
            Designator =
                named[false].Any() && named[false].Count() >= named[true].Count()
                    ? null
                    : registered.Designator,
            IsDepositary =
                registered.IsDepositary == false
                && owned.Any(title => ClassDesignator.IsReceipt(title.Title) == true)
                    ? null
                    : registered.IsDepositary,
        };
    }

    // The class a title names, or its letter alone when the whole cannot be read.
    private static string NamedClass(string title, ListedSecurityType kind) =>
        ClassDesignator.OfTitle(title, kind)
        ?? TitleLetter().Match(title ?? string.Empty).Groups["letter"].Value.ToUpperInvariant();

    private static ListedSecurityType KindOf(
        CusipHandoverEvidence evidence,
        OwnershipClassTitle title
    ) =>
        title.Kind == ListedSecurityType.Units && !IsBundle(evidence, title.Title)
            ? ListedSecurityType.CommonShares
            : title.Kind;

    // One filer can misname a class; two that agree against fewer do not.
    private static ListedSecurityType OwnedKind(
        CusipHandoverEvidence evidence,
        IEnumerable<OwnershipClassTitle> titles
    )
    {
        var kinds = titles
            .Select(title => (title.FilerCik, Kind: KindOf(evidence, title)))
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

    [GeneratedRegex(@"\bordinary\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrdinaryShare();
}
