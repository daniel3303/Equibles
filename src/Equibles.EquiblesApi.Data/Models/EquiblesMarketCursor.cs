using System.ComponentModel.DataAnnotations;

namespace Equibles.EquiblesApi.Data.Models;

// Where the whole-market sync of one market stands: one row per country the install mirrors.
public class EquiblesMarketCursor
{
    // The market's ISO country code, such as US or GB.
    [Key]
    [MaxLength(2)]
    public string Market { get; set; }

    // The last session whose market file is stored, and the last day whose price adjustments were read.
    public DateOnly? BarsReadThrough { get; set; }
    public DateOnly? AdjustmentsReadThrough { get; set; }
}
