using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.Data.Models;

// One US listing whose daily bars, dividends and splits this install mirrors from its Equibles account.
[Index(nameof(EquityListingId), IsUnique = true)]
public class EquiblesPriceSeries
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [MaxLength(32)]
    public string Ticker { get; set; }

    // When the whole series was last fetched and stored in place of the previous one; null asks for that fetch,
    // which a new listing and a restated series (a split, a corrected bar) both need.
    public DateTime? HistoryFetchedAt { get; set; }

    // When the account was seen restating the series after that fetch (a price adjustment listed for it, or a
    // re-read session disagreeing with the stored bar); such a series is fetched whole before any other work.
    public DateTime? RestatedAt { get; set; }

    public DateTime? CorporateActionsCheckedAt { get; set; }

    // When the company's industry, sector and market value were last read from the account.
    public DateTime? ProfileCheckedAt { get; set; }

    // The shares the account's market value stands for: that value divided by the close it was taken at. Each cycle
    // the listing's company gets this times its latest stored close, so the value moves with the price between reads.
    public double? MarketCapShareBase { get; set; }
    public DateTime? LastSyncedAt { get; set; }
}
