using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// What one filing's cover page states about its registrant's 12(b) securities and share counts, read from the
/// captured XBRL envelope. One row per stored document, which is one registrant's copy of one accession, so an
/// amendment or a later report never overwrites what an earlier filing said. <see cref="IssuerSecurityRegistration"/>
/// stays the latest statement of each symbol; this is the history behind it. A statement holds for its own filing and
/// context only and never proves the class of another period.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(FiledDate))]
[Index(nameof(DocumentId), IsUnique = true)]
[Index(nameof(XbrlContentId))]
public class IssuerCoverEvidence
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>The filing the statements were read from; every row is derived from it.</summary>
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>
    /// The capture the rows were read from. A capture is never changed, only replaced or removed with its file, and
    /// the row goes with that file: evidence never outlives what it was read from.
    /// </summary>
    public Guid XbrlContentId { get; set; }
    public virtual File XbrlContent { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>The filing's form as filed, so an amendment keeps its own (10-K/A).</summary>
    [Required]
    public DocumentType Form { get; set; }

    public DateOnly FiledDate { get; set; }

    /// <summary>
    /// The version of the reader the rows come from; 0 while no reading succeeded. A row read with no
    /// <see cref="Registrations"/> means the cover states none for this registrant.
    /// </summary>
    public int ReaderVersion { get; set; }

    /// <summary>
    /// Replays of <see cref="AttemptVersion"/> begun and not finished. One is counted before the filing is opened, so
    /// a filing that stops the process spends its tries too.
    /// </summary>
    public int Attempts { get; set; }
    public int AttemptVersion { get; set; }
    public DateTime? AttemptedAt { get; set; }

    public virtual List<IssuerCoverRegistration> Registrations { get; set; } = [];
    public virtual List<IssuerCoverShareCount> ShareCounts { get; set; } = [];
}
