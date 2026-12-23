namespace Equibles.Finra.BusinessLogic.Models;

/// <summary>What <see cref="OverTheCounterLineRule"/> answers for the lines it was asked about.</summary>
public sealed class OverTheCounterLines
{
    private readonly Dictionary<Guid, OverTheCounterLine> _claims;

    public OverTheCounterLines(
        IReadOnlySet<Guid> listingIds,
        IEnumerable<OverTheCounterLine> claims
    )
    {
        ListingIds = listingIds;
        _claims = claims.ToDictionary(line => line.Listing.EquityListingId);
    }

    /// <summary>Every such line, those that may take no row included.</summary>
    public IReadOnlySet<Guid> ListingIds { get; }

    /// <summary>The lines that may take rows, on the dates each one states.</summary>
    public IReadOnlyCollection<OverTheCounterLine> Claims => _claims.Values;

    /// <summary>Whether the listing is such a line and the date's row is its own.</summary>
    public bool Takes(Guid listingId, DateOnly date) =>
        _claims.TryGetValue(listingId, out var line) && line.Takes(date);
}
