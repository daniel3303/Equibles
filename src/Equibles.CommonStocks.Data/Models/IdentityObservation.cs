using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// One identity row exactly as a source stated it, stored once however many captures state it. It
/// names no stored issuer, security or listing: it is evidence to weigh them against, and a key
/// would let an issuer merge rewrite it. Append-only, enforced by a trigger.
/// </summary>
[Index(nameof(ContentHash), IsUnique = true)]
[Index(nameof(Isin))]
[Index(nameof(Cusip))]
[Index(nameof(Symbol))]
public class IdentityObservation
{
    public long Id { get; set; }

    /// <summary>SHA-256 over every field below, so a changed field or standing is a new row.</summary>
    [Required, MaxLength(64)]
    public string ContentHash { get; set; }

    [MaxLength(32)]
    public string Cik { get; set; }

    [MaxLength(32)]
    public string Isin { get; set; }

    [MaxLength(32)]
    public string Cusip { get; set; }

    [MaxLength(64)]
    public string Symbol { get; set; }

    [MaxLength(200)]
    public string Venue { get; set; }

    [MaxLength(1000)]
    public string Name { get; set; }

    [MaxLength(200)]
    public string StatedAssetClass { get; set; }

    [MaxLength(200)]
    public string StatedSecurityType { get; set; }

    [MaxLength(200)]
    public string StatedSecurityGroup { get; set; }

    public IdentityEvidenceStanding Standing { get; set; }
}
