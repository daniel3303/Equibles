namespace Equibles.Sec.Data.Helpers;

/// <summary>
/// How a Form NPORT-P holding line states its CUSIP. A filer that has no CUSIP for a security
/// leaves the field empty or masks it with zeros and identifies the line by its ISIN instead.
/// </summary>
public static class NportCusip
{
    /// <summary>
    /// Whether the line states a real CUSIP: nine characters once trimmed and not all zeros.
    /// </summary>
    public static bool IsFiled(string cusip)
    {
        var filed = cusip?.Trim();
        return filed is { Length: 9 } && filed.Any(character => character != '0');
    }
}
