using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.Data.Models;

// One FIRDS reference-data row (ISIN on a venue) as the authority last published it; never a listing.
[PrimaryKey(nameof(Authority), nameof(Isin), nameof(Mic))]
[Index(nameof(Authority), nameof(RelevantTradingVenue))]
[Index(nameof(Lei))]
[Index(nameof(Isin))]
public class FirdsInstrumentRecord
{
    [Required, MaxLength(4)]
    public string Authority { get; set; }

    [Required, MaxLength(12)]
    public string Isin { get; set; }

    [Required, MaxLength(4)]
    public string Mic { get; set; }

    // FIRDS IssrReq: the issuer sought this admission, which a venue's own inclusion of a foreign share lacks.
    public bool? IssuerRequested { get; set; }

    [MaxLength(20)]
    public string Lei { get; set; }

    [Required, MaxLength(6)]
    public string Cfi { get; set; }

    [MaxLength(3)]
    public string Currency { get; set; }

    [MaxLength(350)]
    public string FullName { get; set; }

    [MaxLength(35)]
    public string ShortName { get; set; }

    public DateTime? FirstTradeDate { get; set; }
    public DateTime? TerminationDate { get; set; }

    [MaxLength(2)]
    public string RelevantCompetentAuthority { get; set; }

    [MaxLength(4)]
    public string RelevantTradingVenue { get; set; }

    // When the register's statement of this line was first stored or last changed, not when it was last read: a read that
    // repeats it writes nothing. FirdsImportRun.ImportedAt says when the register was last read.
    public DateTime ObservedAt { get; set; }

    // When the line was found missing from a full set of its category, or ended without a date of its own; null while live.
    public DateTime? RemovedAt { get; set; }
}
