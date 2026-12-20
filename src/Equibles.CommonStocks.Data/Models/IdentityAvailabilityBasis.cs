namespace Equibles.CommonStocks.Data.Models;

/// <summary>What shows when a captured answer became available at its source.</summary>
public enum IdentityAvailabilityBasis
{
    /// <summary>
    /// Nothing does. HTTP validators (<c>Last-Modified</c>, <c>ETag</c>) describe a cached
    /// representation, so a capture keeps them and still has no availability time.
    /// </summary>
    NotDemonstrated = 1,

    StatedBySource = 2,
}
