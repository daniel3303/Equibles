namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// One listed-CUSIP claim <see cref="ReusedSymbolClaims"/> gives to an earlier user of its symbol, or
/// one offered pair it cannot judge yet.
/// Public and unsealed because the proxy convention validates every type a SqlQuery materializes.
/// </summary>
public class ReusedSymbolClaim
{
    /// <summary>The stored claim, or null for a pair offered but not stored.</summary>
    public Guid? EvidenceId { get; set; }

    public Guid EquityIssuerId { get; set; }

    public string IssuerName { get; set; }

    public string ListedTicker { get; set; }

    /// <summary>The CUSIP in upper case.</summary>
    public string Cusip { get; set; }

    public DateOnly? LastSettledOn { get; set; }

    /// <summary>The first stored trading day of the issuer's own listing of the symbol.</summary>
    public DateOnly? FirstTradedOn { get; set; }

    /// <summary>
    /// Whether the listing's whole price history is stored. Without it the first trading day is not
    /// known, so the row is an offered pair to leave for a later file, not an earlier user's.
    /// </summary>
    public bool HasPriceHistory { get; set; }

    /// <summary>
    /// Whether the issuer holds another number for the symbol that first settled after this one was
    /// gone, the proof a stored claim needs before it is withdrawn.
    /// </summary>
    public bool HasLaterOwnNumber { get; set; }

    /// <summary>
    /// Whether SEC classifies the issuer as an investment company. Any other issuer's claim can be
    /// its own former symbol, from before cover pages stated one, so it stays in doubt.
    /// </summary>
    public bool IsInvestmentCompany { get; set; }
}
