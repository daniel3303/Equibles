namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// What identifies one US listing's positions on Form NPORT-P: its CUSIPs (current, retired or
/// evidenced) and the security's ISIN, when exactly one is on record. A line whose filer states
/// no real CUSIP matches by the ISIN alone, so the two legs never count the same line twice.
/// </summary>
public sealed record NportListingIdentity(IReadOnlyList<string> Cusips, string Isin)
{
    public static readonly NportListingIdentity None = new([], null);

    public bool IsEmpty => Cusips.Count == 0 && Isin == null;
}
