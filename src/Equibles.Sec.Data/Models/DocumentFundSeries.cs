using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One fund a filing covers, as the filing's own SEC header declares it. A fund family files one report for many
/// funds, and only the header says which. It is kept as filed, so a fund that was renamed later still reads under the
/// name its report uses.
/// </summary>
[Index(nameof(DocumentId), nameof(SeriesId), IsUnique = true)]
[Index(nameof(SeriesId))]
public class DocumentFundSeries
{
    // No value here: a row that joins a stored document with its id already set would be saved as an update.
    public Guid Id { get; set; }

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    [Required, MaxLength(SeriesIdMaxLength)]
    public string SeriesId { get; set; }

    [Required(AllowEmptyStrings = true), MaxLength(NameMaxLength)]
    public string Name { get; set; }

    /// <summary>
    /// The fund's share classes: SEC class ids, names and tickers, one entry of each per class and in one order. A
    /// ticker is empty where the header gives none.
    /// </summary>
    public List<string> ClassIds { get; set; } = [];
    public List<string> ClassNames { get; set; } = [];
    public List<string> ClassTickers { get; set; } = [];

    public const int SeriesIdMaxLength = 16;
    public const int NameMaxLength = 512;
}
