namespace Equibles.Sec.Repositories.Models;

/// <summary>A company's US listing with a given exact symbol.</summary>
public sealed record SpelledListing(Guid Id, bool Delisted);
