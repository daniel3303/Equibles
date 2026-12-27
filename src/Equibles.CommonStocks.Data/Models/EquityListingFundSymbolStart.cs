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

    // When the start first guarded the imports and could take rows: set once, while
    // WorkerOptions.ReconcileReusedFundSymbols is on, on a confirmed start nothing contradicts. Only a
    // start that acted owes dates back. Cleared when FirstTradedOn changes.
    public DateTime? ActingSince { get; set; }

    // The first date whose rows were moved or withdrawn, only ever earlier, so a start that moves
    // earlier or goes can have the dates after it read again.
    public DateOnly? WithdrawnFrom { get; set; }

    // The first date reopened because a number's settlement dates contradict this start, only ever
    // earlier, so each stretch is read again once. Cleared when FirstTradedOn changes.
    public DateOnly? ReturnedFrom { get; set; }

    // The rows the last pass that changed any moved to the earlier company, withdrew, and dropped
    // because the earlier company already had one for the date, with the same or other figures.
    public int MovedRows { get; set; }
    public int WithdrawnRows { get; set; }
    public int IdenticalCollisions { get; set; }
    public int ConflictingCollisions { get; set; }
}
