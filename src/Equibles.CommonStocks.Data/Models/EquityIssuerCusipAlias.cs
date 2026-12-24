using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// A CUSIP that previously identified the stock's listed share class. Corporate
/// actions (share-class conversions, reincorporations, name changes) assign the
/// security a new CUSIP; filings keep referencing the retired one — laggard 13F
/// filers for a quarter or two, and every historical data set forever — so
/// import-time CUSIP resolution maps the union of the current CUSIP and these
/// aliases to the stock. Rows are recorded by
/// <c>CommonStockManager.SetCusip</c> whenever a non-null CUSIP changes.
/// </summary>
[Index(nameof(Cusip), IsUnique = true)]
[Index(nameof(EquityIssuerId))]
public class EquityIssuerCusipAlias
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>
    /// The security that carried the CUSIP. Null when it was not recorded; the alias then resolves to
    /// the issuer's main security, as every alias does today whatever this says.
    /// </summary>
    public Guid? EquitySecurityId { get; set; }

    public virtual EquitySecurity Security { get; set; }

    /// <summary>
    /// First and last settlement dates on which the fails archive states the CUSIP, under any symbol.
    /// Null when they were not recorded.
    /// </summary>
    public DateOnly? FirstSettledOn { get; set; }

    public DateOnly? LastSettledOn { get; set; }

    /// <summary>Null when the writer did not judge the CUSIP with the handover rule.</summary>
    public CusipHandoverProof? ProofKind { get; set; }

    /// <summary>The accession or date behind <see cref="ProofKind"/>; null when no single one names it.</summary>
    [MaxLength(64)]
    public string ProofSource { get; set; }

    /// <summary>The handover rule's version; null when the rule did not judge the CUSIP.</summary>
    public int? RuleVersion { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
