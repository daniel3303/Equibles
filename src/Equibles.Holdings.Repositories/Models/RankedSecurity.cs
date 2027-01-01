namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// What one row of a market-wide 13F ranking stands for: one exchange-traded product, or with no
/// listing a company's lines together. The only key of a ranking row: an issuer can have many.
/// </summary>
public readonly record struct RankedSecurity(Guid EquityIssuerId, Guid? EquityListingId);
