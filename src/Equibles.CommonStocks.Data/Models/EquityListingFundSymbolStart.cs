using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// The first date a fund listing's symbol can name the fund in sources keyed by symbol, read from
/// the listing's own first stored price. It has its own table because
/// <see cref="EquityListingSymbolStart"/> holds one row per listing and symbol, resting on another
/// issuer's cover pages, and its readers count on that.
/// </summary>
[PrimaryKey(nameof(EquityListingId), nameof(Ticker))]
public class EquityListingFundSymbolStart
{
    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    public DateOnly FirstTradedOn { get; set; }

    // The first trading day less the grace a new listing gets; rows dated earlier are not the fund's.
    public DateOnly StartsOn { get; set; }

    // When FirstTradedOn last changed.
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    // Null until a later refresh found the same first trading day; nothing acts on the start before.
    public DateTime? ConfirmedAt { get; set; }

    // The day after the last date the listing's starts, this one or an earlier value of it, kept from
    // the fund and still owe it; null until one first acted. It outlives a changed first price, since
    // the dates an earlier value refused are owed whatever replaces it. The start guards the imports
    // and takes rows only while this equals StartsOn, so no date is refused that is not recorded here.
    public DateOnly? OwedBefore { get; set; }

    // The first date whose rows were moved or withdrawn, only ever earlier, so the dates from it can be
    // read again when the start goes.
    public DateOnly? WithdrawnFrom { get; set; }

    // The rows the last pass that changed any moved to the earlier company, withdrew, and dropped
    // because the earlier company already had one for the date, with the same or other figures.
    public int MovedRows { get; set; }
    public int WithdrawnRows { get; set; }
    public int IdenticalCollisions { get; set; }
    public int ConflictingCollisions { get; set; }
}
