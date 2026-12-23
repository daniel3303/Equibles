using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// A registrant name change stated on a Form 8-K / 8-K/A inline-XBRL cover: the displayed
/// registrant name and tagged former legal name, keyed to one filing so later filings never
/// overwrite earlier history and consumers select the latest applicable evidence.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(FiledDate))]
[Index(nameof(DocumentId), IsUnique = true)]
public class IssuerCoverNameChange
{
    public const int NameMaxLength = 500;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>The filing the statement was read from; the row is derived from it.</summary>
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    [Required]
    public DocumentType Form { get; set; }

    public DateOnly FiledDate { get; set; }

    /// <summary>The report's event date (earliest event reported), or filing date when absent.</summary>
    public DateOnly EventDate { get; set; }

    /// <summary>The displayed registrant name from the cover page.</summary>
    [Required]
    [MaxLength(NameMaxLength)]
    public string RegistrantName { get; set; }

    /// <summary>The tagged former legal or registered name from the cover page.</summary>
    [Required]
    [MaxLength(NameMaxLength)]
    public string FormerName { get; set; }
}
