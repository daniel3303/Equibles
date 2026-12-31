using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What a balance sheet row's label says about receivables, read by its words. A label may carry its allowance,
/// a note reference or a long parenthesis, so only the name before them is read: McGrath RentCorp's "Accounts
/// receivable, net of allowance for credit losses of $2,400 at September 30, 2026" is its accounts receivable.
/// </summary>
public static class ReceivablesLabel
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string Parties =
        "related[ -]part(y|ies)|(?<!non-)affiliate[sd]?|sponsors?|parent|joint ventures?|(share|stock)holders?|tenants?";

    private const string OtherKinds = "others?|unbilled|non-?trade|employees?|officers?|directors?";

    // A parenthesis that holds a figure or explains one, and an unclosed one; "(related party)" stays, as it names whose
    // receivable it is.
    private static readonly Regex Parenthesis = new(
        @"\((?=[^)]*\d|\s*(net|less|note|see|including|includes|allowance))[^)]*(\)|$)",
        Options
    );

    // The allowance and what follows it, up to a party named after it.
    private static readonly Regex Allowance = new(
        $@"\b(net of|less|after|before|including|includes|of which|allowances?)\b.*?(?=[,–—-]\s*({Parties})\b|$)",
        Options
    );

    private static readonly Regex Qualifiers = new(
        @"^\W*((total|net|current)\b\W*)+|\W*\b(net|current|gross)\b(?=\W*$|\W*[,–—-])",
        Options
    );

    private static readonly Regex AccountsReceivable = new(
        @"\baccounts?\b.*\breceivables?\b"
            + @"|(?<!\bnon[ -]?)\btrade\b(?! (loans?|notes?|financ\w+) receivables?).*\breceivables?\b"
            + @"|(?<!\bnon[ -]?)\bcustomers?( (and|or) \w+)? receivables?\b"
            + @"|\breceivables?\W+((due )?from )?(trade|customers?)\b",
        Options
    );

    // Receivables of another kind that a label may still call accounts receivable: Coca-Cola Consolidated's "Accounts
    // receivable, other" stands beside its trade line.
    private static readonly Regex OtherKind = new(
        $@"^({OtherKinds}|purchased)\b(?!.* and (accounts|trade)\b)"
            + $@"|\breceivables?\W+((due )?from )?({OtherKinds})\b(?! receivables?\b)",
        Options
    );

    // Receivables one party owes, "Accounts receivable from related parties", unless the label names others beside it.
    private static readonly Regex OneParty = new(
        $@"^({Parties})\b(?!.* and (accounts|trade)\b)"
            + $@"|\breceivables?\b(?! and\b)(?!.*\b(trade|customers?|third|others?)\b).*\b({Parties})\b",
        Options
    );

    // A line that goes past receivables: Fortis's "Accounts receivable and other current assets".
    private static readonly Regex OtherAssets = new(
        @"\b(prepa(id|yment)s?|deposits?|other (current )?assets)\b",
        Options
    );

    private static readonly Regex Bare = new(@"^receivables?$", Options);

    private static readonly Regex TaxOnly = new(@"\btax(es)?\b(?!.*\bother\b)", Options);

    private static readonly Regex Lending = new(
        @"\breceivables?\b|\bloans?\b(?! (costs?|fees?))|(?<!\btreasury )\bnotes?\b(?! \d)",
        Options
    );

    /// <summary>
    /// True for a line of the accounts, trade or customer receivables, alone or with others ("Accounts and notes
    /// receivable"), and false for one that names only another kind, one party's, or assets beyond receivables.
    /// </summary>
    public static bool IsLine(string label) =>
        NamesAccounts(label)
        && NameOf(label) is var name
        && !OneParty.IsMatch(name)
        && !OtherAssets.IsMatch(name);

    /// <summary>True for "Receivables" with nothing but net or allowance wording around it.</summary>
    public static bool IsBare(string label) => Bare.IsMatch(NameOf(label));

    /// <summary>
    /// True where a label names accounts, trade or customer receivables, whoever owes them: a related party's or a
    /// securitized pool's too, but not other, unbilled or employee receivables.
    /// </summary>
    public static bool NamesAccounts(string label) =>
        NameOf(label) is var name && AccountsReceivable.IsMatch(name) && !OtherKind.IsMatch(name);

    /// <summary>True where a label names any receivable, note or loan other than a tax receivable.</summary>
    public static bool NamesLending(string label) =>
        NameOf(label) is var name && Lending.IsMatch(name) && !TaxOnly.IsMatch(name);

    private static string NameOf(string label)
    {
        var name = Parenthesis.Replace(label ?? "", " ").Replace("&", " and ");
        name = Allowance.Replace(name, "");
        name = Regex.Replace(name, @"\s+", " ");
        name = Qualifiers.Replace(name, "");
        return name.Trim(' ', ',', '-', '–', '—', ':', ';', '.', '*');
    }
}
