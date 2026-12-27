using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// How far SEC's full-text search was read for the Schedule 13D and 13G filings that name a number.
/// The stored <see cref="CusipSubjectFiling"/> rows are those of the last complete read; a later read
/// that fails leaves them and their dates as they were.
/// </summary>
public class CusipSubjectRead
{
    [Key]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>How the last attempt ended.</summary>
    public CusipSubjectReadStatus Status { get; set; }

    public DateTime AttemptedAt { get; set; }

    /// <summary>The total SEC stated on the last attempt; null when it stated none.</summary>
    public int? StatedTotal { get; set; }

    /// <summary>The last filing day the last complete read covers; null while none is complete.</summary>
    public DateOnly? ReadThrough { get; set; }

    /// <summary>When the last complete read was made.</summary>
    public DateTime? ReadAt { get; set; }
}
