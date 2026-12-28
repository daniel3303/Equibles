using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// The XBRL context of one cover statement and what it alone proves about the registrant and the share class. Missing
/// and contradictory evidence is stored as such, never filled from a ticker, a title, an amount or a current listing.
/// </summary>
public abstract class IssuerCoverStatementRow
{
    public const int QNameMaxLength = 256;
    public const int ContextIdMaxLength = 512;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid IssuerCoverEvidenceId { get; set; }

    /// <summary>The statement's place on the whole cover, from 1; a combined filing's copies share the numbering.</summary>
    public int RowNumber { get; set; }

    /// <summary>The filed <c>contextRef</c>; null for a row printed without tags.</summary>
    [MaxLength(ContextIdMaxLength)]
    public string ContextId { get; set; }

    /// <summary>The span the context states; null when the context could not be read.</summary>
    public DateOnly? PeriodStart { get; set; }
    public DateOnly? PeriodEnd { get; set; }

    /// <summary>
    /// The key of the context's whole <see cref="FinancialDimensionSet"/>, as on a <see cref="FinancialFact"/>: empty
    /// for an unqualified context, null when the context could not be read.
    /// </summary>
    [MaxLength(64)]
    public string DimensionsKey { get; set; }

    public CoverClassEvidence ClassEvidence { get; set; }

    /// <summary>
    /// The class-of-stock axis and member as filed, set only when <see cref="ClassEvidence"/> is
    /// <see cref="CoverClassEvidence.Stated"/>. The member is a name of this filing: another filing can give the same
    /// name to another security.
    /// </summary>
    [MaxLength(QNameMaxLength)]
    public string ClassAxis { get; set; }

    [MaxLength(QNameMaxLength)]
    public string ClassMember { get; set; }

    public CoverRegistrantEvidence RegistrantEvidence { get; set; }

    /// <summary>
    /// The registrant's canonical CIK, set only when <see cref="RegistrantEvidence"/> is
    /// <see cref="CoverRegistrantEvidence.Stated"/>. While it is unresolved, every registrant's copy keeps the row.
    /// </summary>
    [MaxLength(16)]
    public string RegistrantCik { get; set; }

    /// <summary>The CIK the context names as its entity: the filer's, on every row of a combined cover.</summary>
    [MaxLength(16)]
    public string FilerCik { get; set; }

    [MaxLength(QNameMaxLength)]
    public string LegalEntityMember { get; set; }

    /// <summary>The fields the context states with different values. A field named here is no proof.</summary>
    public CoverFieldConflict Conflicts { get; set; }
}
