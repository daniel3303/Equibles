using System.Globalization;
using Equibles.Sec.Data.Helpers;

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

    private static readonly HashSet<string> PlaceholderTitles = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "NA",
        "None",
        "Null",
        "-",
        "--",
        "Derivative",
        "Derivative Contract",
        "Future",
        "Futures",
        "Future Contract",
        "Futures Contract",
        "Forward",
        "Forwards",
        "Forward Contract",
        "Forwards Contract",
        "FX Forward",
        "Currency Forward",
        "Foreign Currency Forward",
        "Foreign Exchange Forward",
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
        var contractIndex = ordered.FindIndex(row => row.Part == NportDerivativePart.Contract);
        if (contractIndex < 0)
            return null;

        var terms = ordered[contractIndex];
        var afterContract = ordered.Skip(contractIndex + 1).ToList();
        // Rows after the first Underlying belong to the nested derivative, never the top-level contract.
        var topLevel = afterContract
            .TakeWhile(row => row.Part != NportDerivativePart.Underlying)
            .ToList();
        var underlying = afterContract.FirstOrDefault(row =>
            row.Part == NportDerivativePart.Underlying
        );
        var furtherCounterparties = topLevel
            .Where(row => row.Part == NportDerivativePart.Counterparty)
            .ToList();
        var furtherNotionals = topLevel
            .Where(row => row.Part == NportDerivativePart.Notional)
            .ToList();
        var single = furtherNotionals.Count == 0 ? terms : null;
        return new NportContract
        {
            Terms = terms,
            Name = BuildName(terms, underlying, furtherCounterparties, furtherNotionals),
            Notional = single?.NotionalAmount,
            NotionalCurrency = single?.NotionalCurrency,
        };
    }

    public static string DisplayName(NportHolding holding, NportContract contract) =>
        DisplayName(holding?.Name, holding?.AssetCategory, contract, holding?.Title);

    /// <summary>
    /// The name to show for a holding. The filed one stays when the filer gave one, unless the
    /// line is a contract: there it is often only the counterparty or "Swap", so the terms follow.
    /// Futures and forwards also keep a meaningful issue title, which distinguishes contracts such
    /// as two-year and five-year Treasury futures that share a generic reference bond.
    /// </summary>
    public static string DisplayName(
        string filedName,
        string assetCategory,
        NportContract contract,
        string filedTitle = null
    )
    {
        var filed = Filed(filedName);
        if (contract == null)
        {
            return filed
                ?? (IsDerivative(assetCategory) ? MeaningfulTitle(filedTitle) ?? UnreadName : null);
        }

        var name = Kept(filed, contract.Name);
        var title = contract.Terms.Category is "FUT" or "FWD"
            ? Kept(MeaningfulTitle(filedTitle), contract.Name)
            : null;
        return Prefix(name, title) is { } prefix ? $"{prefix}: {contract.Name}" : contract.Name;
    }

    public static bool IsDerivative(string assetCategory) =>
        assetCategory != null && DerivativeCategories.Contains(assetCategory);

    private static string BuildName(
        NportDerivative terms,
        NportDerivative underlying,
        List<NportDerivative> furtherCounterparties,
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
        var receives = Leg(terms.ReceiveType, terms.ReceiveFloatingIndex);
        var pays = Leg(terms.PayType, terms.PayFloatingIndex);
        if (receives != null && pays != null && receives != pays)
            parts.Add($"receives {receives}, pays {pays}");
        if (terms.StrikePrice is { } strike)
            parts.Add($"strike {Money(strike, terms.StrikeCurrency)}");
        parts.AddRange(
            furtherCounterparties
                .Prepend(terms)
                .Select(row => Filed(row.CounterpartyName))
                .Where(name => name != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
        );
        if (terms.ExpirationDate is { } date)
            parts.Add($"{DateWord(terms.Category)} {date:yyyy-MM-dd}");
        var notionals = furtherNotionals
            .Prepend(terms)
            .Select(row =>
                row.NotionalAmount is { } amount ? Money(amount, row.NotionalCurrency) : null
            )
            .Where(text => text != null)
            .ToList();
        if (furtherNotionals.Count > 0 && notionals.Count > 0)
            parts.Add("notionals " + string.Join(" and ", notionals));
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
        var qualifier = row.WrittenOrPurchased is "Written" or "Purchased"
            ? row.WrittenOrPurchased
            : Direction(row.PayoffProfile);
        return qualifier != null ? $"{qualifier} {kind.ToLowerInvariant()}" : kind;
    }

    private static string Direction(string payoffProfile)
    {
        if (string.Equals(payoffProfile, "Long", StringComparison.OrdinalIgnoreCase))
            return "Long";
        if (string.Equals(payoffProfile, "Short", StringComparison.OrdinalIgnoreCase))
            return "Short";
        return null;
    }

    private static string Filed(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    private static string MeaningfulTitle(string value) =>
        Filed(value) is { } title && !PlaceholderTitles.Contains(title) ? title : null;

    private static string Kept(string label, string contractName) =>
        label == null || contractName.Contains(label, StringComparison.OrdinalIgnoreCase)
            ? null
            : label;

    private static string Prefix(string name, string title)
    {
        if (title == null || name?.Contains(title, StringComparison.OrdinalIgnoreCase) == true)
            return name;
        return name == null || title.Contains(name, StringComparison.OrdinalIgnoreCase)
            ? title
            : $"{title} ({name})";
    }

    // An index's name is enough; a security's issue says which of the issuer's lines it is.
    private static string Reference(NportDerivative row)
    {
        var name = row.ReferenceName ?? row.ReferenceDescription;
        if (
            name == null
            || row.ReferenceTitle?.Contains(name, StringComparison.OrdinalIgnoreCase) == true
        )
            return row.ReferenceTitle ?? Identifier(row);
        return
            row.ReferenceTitle == null
            || name.Contains(row.ReferenceTitle, StringComparison.OrdinalIgnoreCase)
            ? name
            : $"{name} ({row.ReferenceTitle})";
    }

    private static string Identifier(NportDerivative row) =>
        row.IndexIdentifier
        ?? row.ReferenceTicker
        ?? row.ReferenceIsin
        ?? (NportCusip.IsFiled(row.ReferenceCusip) ? row.ReferenceCusip.Trim() : null)
        ?? row.ReferenceOtherIdentifier;

    private static string Underlying(NportDerivative row) =>
        (row.Title ?? Reference(row)) is { } reference
            ? $"{Kind(row).ToLowerInvariant()} on {reference}"
            : Kind(row).ToLowerInvariant();

    // Null for a leg the report does not identify. On an index or equity swap one leg is the
    // reference's return, filed as "Other" or as "Floating" with no index, and calling that a
    // floating rate would describe another contract. Rates and spreads are left out: filers differ
    // on percent against fraction.
    private static string Leg(string type, string floatingIndex) =>
        type == "Fixed" ? "fixed" : floatingIndex;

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
