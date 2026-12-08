using System.Globalization;

namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The order-free sum of the row hashes of the stock's inputs the holder list's 13F lane reads at
/// its quarters: the listing's or issuer's common-share rows and every withheld book. Two equal
/// fingerprints were read from the same inputs.
/// </summary>
public sealed record HolderListFingerprint(decimal PositionHash, decimal WithheldHash)
{
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{PositionHash}/{WithheldHash}");
}
