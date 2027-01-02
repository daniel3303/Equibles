using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// An active listing, not a fund's, whose exact symbol a delisted listing of another company used too,
/// and the first date the symbol can name the active one. It rests on the numbers the fails archive
/// pairs with the symbol and on the active listing's own first day. Written only when a daily check finds
/// something else than the one before; <see cref="CompanySymbolCheck"/> says when one last ran.
/// <see cref="EquityListingFundSymbolStart"/> is the same for a fund's listing.
/// </summary>
[PrimaryKey(nameof(EquityListingId), nameof(Ticker))]
public class EquityListingCompanySymbolStart
{
    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    // The day after a closed company's last proven number last settled, or FirstOwnDay when that is
    // earlier. Null when nothing proves one, and Unresolved then says why.
    public DateOnly? StartsOn { get; set; }

    public CompanySymbolUnresolvedReason? Unresolved { get; set; }

    // The closed listing whose number settled last under the symbol.
    public Guid? ClosedEquityListingId { get; set; }
    public virtual EquityListing ClosedListing { get; set; }

    // The numbers proven to be closed companies', in order.
    public List<string> ProvenCusips { get; set; } = [];

    // The active listing's first stored price, or the first settlement of a number proven its own,
    // whichever is earlier. Null when neither is stored: then only the directory says that the symbol
    // changed hands.
    public DateOnly? FirstOwnDay { get; set; }

    // The stored rows dated before this day are in question, and listed with their outcome. It is the
    // start when there is one.
    public DateOnly QuestionedBefore { get; set; }

    // When a check last found something else than the one before.
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    // Null until a later refresh found the same start; nothing acts on it before.
    public DateTime? ConfirmedAt { get; set; }

    // The day before which the imports refuse the listing, and which it is owed should the start go.
    // Null until an enabled refresh acted. The imports read this and never StartsOn, so no date is
    // refused that is not recorded here.
    public DateOnly? OwedBefore { get; set; }

    // The first date whose short-volume, short-interest or weekly rows left the listing, only ever
    // earlier.
    public DateOnly? WithdrawnFrom { get; set; }

    // The first settlement date whose fails the import kept from the listing, only ever earlier.
    public DateOnly? FailsSkippedFrom { get; set; }

    // The proven numbers whose fails the archive was asked to be read again for.
    public List<string> FailsReadCusips { get; set; } = [];

    // The rows every pass so far moved to a closed listing, and dropped because it already had one for
    // the date, with the same or other figures.
    public int MovedRows { get; set; }
    public int IdenticalDuplicates { get; set; }
    public int ConflictingDuplicates { get; set; }
}
