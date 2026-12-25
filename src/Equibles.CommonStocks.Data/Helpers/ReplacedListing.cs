using System.Globalization;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// A symbol whose line its exchange replaced with a new ISIN, and the line of the same company and share class that took
/// over on <paramref name="ReplacedOn"/>. The two keep separate records, so whoever reads the successor for a caller who
/// asked for the old symbol leads with <see cref="ReadNotice"/>, and a period the successor cannot speak for
/// (<see cref="ReplacedListingPeriod"/>) stays "not found" with <see cref="Pointer"/> behind it.
/// </summary>
public sealed record ReplacedListing(string Asked, string Successor, DateOnly ReplacedOn)
{
    public string ReadNotice =>
        $"{Replacement} This answer reads {Successor}. Prices, holders and other records kept under {Asked} before that date "
        + "are not in it, so a gap there does not mean there were none.";

    public string Pointer =>
        $"{Replacement} Read {Successor} for dates from then on; records kept under {Asked} before that are not part of it.";

    private string Replacement =>
        $"{Asked} was replaced by {Successor} on {ReplacedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, when its "
        + "exchange gave the share a new ISIN.";
}
