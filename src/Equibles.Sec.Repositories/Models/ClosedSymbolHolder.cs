namespace Equibles.Sec.Repositories.Models;

/// <summary>A closed company's only US listing with a reused symbol.</summary>
/// <param name="DelistedOn">Its recorded last day.</param>
public sealed record ClosedSymbolHolder(Guid ListingId, Guid EquityIssuerId, DateOnly DelistedOn);
