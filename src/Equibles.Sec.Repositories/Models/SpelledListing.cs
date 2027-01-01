namespace Equibles.Sec.Repositories.Models;

/// <summary>A company's US listing with a given exact symbol.</summary>
/// <param name="DelistedOn">Its recorded last day, or null while it trades.</param>
public sealed record SpelledListing(Guid Id, Guid EquityIssuerId, DateOnly? DelistedOn);
