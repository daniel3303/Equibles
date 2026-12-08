using System.Globalization;

namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The order-free sum of the row hashes of each input the holder list's 13F lane reads at its
/// quarters: the listing's or issuer's common-share rows, every filer's 13F filings and every
/// withheld book. Two equal fingerprints were read from the same inputs.
/// </summary>
public sealed record HolderListFingerprint(
    decimal PositionHash,
    decimal FilingHash,
    decimal WithheldHash
)
{
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{PositionHash}/{FilingHash}/{WithheldHash}");
}
