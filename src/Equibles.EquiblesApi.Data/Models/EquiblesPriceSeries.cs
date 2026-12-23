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

    // The account's market value, in USD, and the session whose close it was taken at. Each cycle the company gets it
    // scaled by the latest stored close over that session's stored close: both read from the same stored series, so a
    // split restating the series between reads leaves the value right.
    public double? MarketCap { get; set; }
    public DateOnly? MarketCapCloseDate { get; set; }

    // The company website the account's stock profile names, kept from the monthly profile read for website discovery;
    // as long as the company's own website column allows.
    [MaxLength(256)]
    public string Website { get; set; }
    public DateTime? LastSyncedAt { get; set; }

    // When the series was read the last time after its listing left the install's directory; cleared when it returns.
    public DateTime? RetiredReadAt { get; set; }
}
