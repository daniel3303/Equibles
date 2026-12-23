using System.ComponentModel.DataAnnotations;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>
/// Where a listed company that SAM names as a subaward party's owner stands on the subsidiary
/// list of its annual report (Exhibit 21 of a 10-K, Exhibit 8 of a 20-F). The list's text is
/// the filing's own exhibit row; this row records which report was checked, so a report with
/// no list is not asked for again, and which report's list is in use.
/// </summary>
public class GovernmentSubcontractOwnerList
{
    [Key]
    public Guid EquityIssuerId { get; set; }

    /// <summary>The newest annual report looked at, with or without a list.</summary>
    public Guid? CheckedDocumentId { get; set; }

    public DateTime CheckedAt { get; set; }

    /// <summary>The exhibit holding the list in use, kept while a newer report without one is checked.</summary>
    public Guid? ListArtifactId { get; set; }

    /// <summary>The filing date of the report the list belongs to; an old list stops counting.</summary>
    public DateOnly? ListFiledOn { get; set; }

    /// <summary>When reading the newest report's list last failed; it is tried again after a while.</summary>
    public DateTime? FailedAt { get; set; }
}
