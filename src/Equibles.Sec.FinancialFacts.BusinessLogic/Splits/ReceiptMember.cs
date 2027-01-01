namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Whether a class-of-stock member names the issuer's depositary receipts. Issuers file them under the standard
/// member or one of their own ("krkr:AmericanDepositorySharesMember", "tcom:AdsMember"), and a figure per receipt
/// follows every ratio change that leaves the figures per share alone.
/// </summary>
internal static class ReceiptMember
{
    private const string Suffix = "Member";

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Adr",
        "Adrs",
        "Ads",
        "Adss",
        "DepositaryShare",
        "DepositaryShares",
        "DepositoryShare",
        "DepositoryShares",
        "DepositaryReceipt",
        "DepositaryReceipts",
        "DepositoryReceipt",
        "DepositoryReceipts",
    };

    public static bool Is(string member)
    {
        var name = member?[(member.IndexOf(':', StringComparison.Ordinal) + 1)..] ?? "";
        if (name.EndsWith(Suffix, StringComparison.Ordinal))
            name = name[..^Suffix.Length];
        // A class can have receipts of its own: "ClassBAmericanDepositaryShares". A preferred share held through
        // depositary shares is no receipt of the common shares and never says "American".
        return Names.Contains(name)
            || name.Contains("AmericanDepositary", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AmericanDepository", StringComparison.OrdinalIgnoreCase);
    }
}
