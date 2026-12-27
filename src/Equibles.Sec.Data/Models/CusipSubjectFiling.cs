using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A Schedule 13D or 13G filing whose text names a number, as SEC's full-text search lists it. A
/// filing can quote another company's number, so one row alone says nothing about the number.
/// </summary>
[PrimaryKey(nameof(Cusip), nameof(AccessionNumber))]
public class CusipSubjectFiling
{
    [MaxLength(9)]
    public string Cusip { get; set; }

    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    public DateOnly FilingDate { get; set; }

    [Required]
    [MaxLength(32)]
    public string Form { get; set; }

    /// <summary>Every CIK in SEC's order, without leading zeros. The first is the subject company as listed.</summary>
    public List<string> Ciks { get; set; } = [];
}
