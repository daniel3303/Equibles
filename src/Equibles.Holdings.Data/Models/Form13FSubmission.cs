using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// Every Form 13F holdings report (13F-HR and 13F-HR/A) as filed, one row an accession. The
/// holdings tables keep only the filings whose positions survive: a restatement deletes the
/// rollup of the original it replaces, and with it the day the book first became public. This
/// table keeps that day.
/// </summary>
/// <remarks>
/// A book is one filer and one report date. It was first filed on the earliest
/// <see cref="FilingDate"/> among its rows that are not amendments. A book with amendments alone
/// has no known original, and its amendment's date never stands in for one.
/// </remarks>
[Index(nameof(AccessionNumber), IsUnique = true)]
[Index(nameof(FilerCik), nameof(ReportDate))]
[Index(nameof(DataSetFileName))]
public class Form13FSubmission
{
    // Client-generated: these rows are stored by upsert, which leaves a database-generated key out of
    // its insert, and the column has no default to fill it.
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>The filer's CIK without leading zeros, as <see cref="InstitutionalHolder.Cik"/> stores it.</summary>
    [Required]
    [MaxLength(16)]
    public string FilerCik { get; set; }

    /// <summary>The period of report as filed, also where it is not a calendar quarter end.</summary>
    public DateOnly ReportDate { get; set; }

    public DateOnly FilingDate { get; set; }

    /// <summary>
    /// Whether EDGAR received it as a 13F-HR/A. The cover page's own amendment box is not used:
    /// some filers tick it on every original.
    /// </summary>
    public bool IsAmendment { get; set; }

    /// <summary>What the cover page says the amendment does; null where it says nothing.</summary>
    public Form13FAmendmentType? AmendmentType { get; set; }

    /// <summary>
    /// The SEC 13F data set the row was read from; null until the quarter's data set confirms a
    /// filing recorded at import. A data set with rows here has been read whole.
    /// </summary>
    [MaxLength(128)]
    public string DataSetFileName { get; set; }
}
