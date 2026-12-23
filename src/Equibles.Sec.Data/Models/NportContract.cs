using System.Globalization;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One derivative holding's stored rows as a reader shows them: a name built from what the report
/// states and the contract's notional. Every text surface reads contracts through here, so a
/// contract is named the same wherever it is printed.
/// </summary>
public sealed class NportContract
{
    /// <summary>A derivative line whose report was stored before contracts were read.</summary>
    public const string UnreadName = "Derivative contract, details not available";

    /// <summary>What a surface showing notionals says about them and about a contract's value.</summary>
    public const string NotionalNote =
        "Notional is the exposure a derivative contract states, in its own currency, and is not part of net assets. The value of a swap, future or forward is usually its unrealized gain or loss alone.";

    private static readonly HashSet<string> DerivativeCategories = new(StringComparer.Ordinal)
    {
        "DE",
        "DCO",
        "DCR",
        "DFE",
        "DIR",
        "DO",
    };

    /// <summary>The contract row itself; its columns are what the report states.</summary>
    public NportDerivative Terms { get; private init; }

    /// <summary>For example "Swap on NASDAQ-100 Index, Bank of America NA, ends 2027-11-04".</summary>
    public string Name { get; private init; }

    /// <summary>
    /// The one notional the contract states; null where it states none, or several, which are then
    /// listed in <see cref="Name"/> because no single figure is the contract's.
    /// </summary>
    public decimal? Notional { get; private init; }

    public string NotionalCurrency { get; private init; }

    /// <summary>Null when the holding has no contract row.</summary>
    public static NportContract Read(IEnumerable<NportDerivative> rows)
    {
        var ordered = rows?.OrderBy(row => row.Ordinal).ToList() ?? [];
        var terms = ordered.FirstOrDefault(row => row.Part == NportDerivativePart.Contract);
        if (terms == null)
            return null;

        var further = ordered.Where(row => row.Part == NportDerivativePart.Notional).ToList();
        var single = further.Count == 0 ? terms : null;
        return new NportContract
        {
            Terms = terms,
            Name = BuildName(
                terms,
                ordered.FirstOrDefault(row => row.Part == NportDerivativePart.Underlying),
                further
            ),
            Notional = single?.NotionalAmount,
            NotionalCurrency = single?.NotionalCurrency,
        };
    }

    /// <summary>
    /// The name to show for a holding. The filed one stays when the filer gave one, unless the
    /// line is a contract: there it is often only the counterparty or "Swap", so the terms follow.
    /// </summary>
    public static string DisplayName(string filedName, string assetCategory, NportContract contract)
    {
        var filed =
            string.IsNullOrWhiteSpace(filedName)
            || filedName.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase)
                ? null
                : filedName.Trim();
        if (contract == null)
            return filed ?? (IsDerivative(assetCategory) ? UnreadName : null);
        return filed == null || contract.Name.Contains(filed, StringComparison.OrdinalIgnoreCase)
            ? contract.Name
            : $"{filed}: {contract.Name}";
    }

    public static bool IsDerivative(string assetCategory) =>
        assetCategory != null && DerivativeCategories.Contains(assetCategory);

    private static string BuildName(
        NportDerivative terms,
        NportDerivative underlying,
        List<NportDerivative> furtherNotionals
    )
    {
        var reference = Reference(terms) ?? (underlying == null ? null : Underlying(underlying));
        var parts = new List<string>
        {
            reference == null ? Kind(terms) : $"{Kind(terms)} on {reference}",
        };
        if (terms.PurchasedAmount is { } bought && terms.SoldAmount is { } sold)
            parts.Add(
                $"buys {Money(bought, terms.PurchasedCurrency)}, sells {Money(sold, terms.SoldCurrency)}"
            );
        if (terms.ReceiveType != null && terms.PayType != null)
            parts.Add(
                $"receives {Leg(terms.ReceiveType, terms.ReceiveFloatingIndex)}, pays {Leg(terms.PayType, terms.PayFloatingIndex)}"
            );
        if (terms.StrikePrice is { } strike)
            parts.Add($"strike {Money(strike, terms.StrikeCurrency)}");
        if (terms.CounterpartyName != null)
            parts.Add(terms.CounterpartyName);
        if (terms.ExpirationDate is { } date)
            parts.Add($"{DateWord(terms.Category)} {date:yyyy-MM-dd}");
        if (furtherNotionals.Count > 0)
            parts.Add(
                "notionals "
                    + string.Join(
                        " and ",
                        furtherNotionals
                            .Prepend(terms)
                            .Where(row => row.NotionalAmount != null)
                            .Select(row => Money(row.NotionalAmount.Value, row.NotionalCurrency))
                    )
            );
        return string.Join(", ", parts);
    }

    private static string Kind(NportDerivative row)
    {
        var kind = row.Category switch
        {
            "FWD" => "Forward",
            "FUT" => "Future",
            "SWP" => "Swap",
            "SWO" => "Swaption",
            "WAR" => "Warrant",
            "OPT" => "Option",
            _ => row.Description ?? "Derivative",
        };
        if (row.Category is "OPT" && row.PutOrCall is "Put" or "Call")
            kind = $"{row.PutOrCall} option";
        return row.WrittenOrPurchased is "Written" or "Purchased"
            ? $"{row.WrittenOrPurchased} {kind.ToLowerInvariant()}"
            : kind;
    }

    // An index's name is enough; a security's issue says which of the issuer's lines it is.
    private static string Reference(NportDerivative row)
    {
        var name = row.ReferenceName ?? row.ReferenceDescription ?? row.IndexIdentifier;
        if (
            name == null
            || row.ReferenceTitle?.Contains(name, StringComparison.OrdinalIgnoreCase) == true
        )
            return row.ReferenceTitle;
        return
            row.ReferenceTitle == null
            || name.Contains(row.ReferenceTitle, StringComparison.OrdinalIgnoreCase)
            ? name
            : $"{name} ({row.ReferenceTitle})";
    }

    private static string Underlying(NportDerivative row) =>
        (row.Title ?? Reference(row)) is { } reference
            ? $"{Kind(row).ToLowerInvariant()} on {reference}"
            : Kind(row).ToLowerInvariant();

    // Rates and spreads are left out: filers differ on percent against fraction.
    private static string Leg(string type, string floatingIndex) =>
        floatingIndex ?? type.ToLowerInvariant();

    private static string DateWord(string category) =>
        category switch
        {
            "SWP" => "ends",
            "FWD" => "settles",
            _ => "expires",
        };

    private static string Money(decimal amount, string currency) =>
        string.Create(CultureInfo.InvariantCulture, $"{currency} {amount:#,##0.####}").Trim();
}
