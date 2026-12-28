using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Which class of security a number is, without who said so: the same class read first from 13F filers
/// and then from a registration has the same key. The one place that forms and reads the stored text.
/// </summary>
/// <param name="Designator">The whole class or series; empty when the titles name none.</param>
/// <param name="IsDepositaryReceipt">American depositary shares, not the shares they stand for.</param>
public sealed record CusipClassKey(
    ListedSecurityType Kind,
    string Designator,
    bool IsDepositaryReceipt
)
{
    private const char Separator = '|';
    private const string Receipt = "receipt";
    private const string Share = "share";

    /// <summary>
    /// The stored text; null when the class is unread, disputed, or not known in full, so that no
    /// approval can rest on it.
    /// </summary>
    public static string Of(CusipClassReading reading) =>
        reading is { IsRead: true, Designator: { } designator, IsDepositary: { } isDepositary }
        && reading.Kind != ListedSecurityType.Other
            ? new CusipClassKey(reading.Kind, designator, isDepositary).ToString()
            : null;

    /// <summary>Reads a stored text; false for anything <see cref="Of"/> does not write.</summary>
    public static bool TryRead(string key, out CusipClassKey read)
    {
        read = null;
        if (
            key?.Split(Separator) is not [var kind, var designator, var form]
            || !Enum.TryParse<ListedSecurityType>(kind, out var type)
            || !Enum.IsDefined(type)
            || type is ListedSecurityType.Unknown or ListedSecurityType.Other
            || (designator.Length > 0 && !ClassDesignator.IsValid(designator))
        )
            return false;
        var parsed = new CusipClassKey(type, designator, form == Receipt);
        // Another spelling of the same class would never match in the database.
        if (parsed.ToString() != key)
            return false;
        read = parsed;
        return true;
    }

    /// <summary>
    /// The class of a common share: "A", or empty for common stock without classes. False, and null, for
    /// a class that is not known, another kind of security, or a depositary receipt, whose class is that
    /// of the share it stands for.
    /// </summary>
    public static bool TryReadCommonShareClass(string key, out string designator)
    {
        designator =
            TryRead(key, out var read)
            && read is { Kind: ListedSecurityType.CommonShares, IsDepositaryReceipt: false }
                ? read.Designator
                : null;
        return designator != null;
    }

    /// <summary>
    /// The whole class a title of common equity names, read as for a key: "A", "A-12" or "II"; empty
    /// when it names none; null when it names several, or one that cannot be read in full.
    /// </summary>
    public static string DesignatorOfTitle(string title) =>
        ClassDesignator.OfTitle(title, ListedSecurityType.CommonShares);

    /// <summary>
    /// Whether a title names American depositary shares. Only false rules a receipt out: null is a
    /// blank title, or one that mentions a receipt of another kind.
    /// </summary>
    public static bool? IsReceiptTitle(string title) => ClassDesignator.IsReceipt(title);

    public override string ToString() =>
        string.Join(Separator, Kind, Designator, IsDepositaryReceipt ? Receipt : Share);
}
