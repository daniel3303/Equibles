using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// A 13F filing of the quarterly archives that names a number, with what it files for it. It is
/// evidence about the number: no position is stored and no filing is queued from it.
/// </summary>
[PrimaryKey(nameof(Cusip), nameof(AccessionNumber))]
public class CusipArchiveFiling
{
    [MaxLength(9)]
    public string Cusip { get; set; }

    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    [Required]
    [MaxLength(16)]
    public string FilerCik { get; set; }

    public DateOnly ReportDate { get; set; }

    public DateOnly FilingDate { get; set; }

    public bool IsAmendment { get; set; }

    /// <summary>A restatement in the same archive replaces this filing.</summary>
    public bool IsRestated { get; set; }

    /// <summary>False when the archive does not state the filing's quantities of this number plainly.</summary>
    public bool PositionsRead { get; set; }

    /// <summary>The shares held outright; null when the filing names the number only as options or principal.</summary>
    public long? Shares { get; set; }

    /// <summary>
    /// The value the filer gives for <see cref="Shares"/>, as filed: in thousands of dollars or in
    /// dollars, which <see cref="FilingDate"/> tells. Null whenever they are.
    /// </summary>
    public long? FiledValue { get; set; }

    /// <summary>The class the filer gives the number; null when it gives none.</summary>
    [MaxLength(150)]
    public string TitleOfClass { get; set; }
}
