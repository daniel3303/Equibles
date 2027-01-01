using Equibles.CommonStocks.Data.Models;

namespace Equibles.EquityMarkets.Data.Catalog;

// One venue family the directory and price lanes know how to serve; the code is the join key on every stored row.
public sealed record EquityMarket(
    string Code,
    string Name,
    string CountryCode,
    IReadOnlyList<string> MarketIdentifierCodes,
    string Currency,
    // The suffix people write after a ticker on this market (".DE", B3's ".SA"); null where none is used.
    string SymbolSuffix,
    string TimeZoneId,
    TimeOnly SessionOpen,
    TimeOnly SessionClose,
    TimeOnly ClosingAuctionEnd,
    string DirectorySource,
    string DelayedTradeSource,
    string DelayedTradeLocationCode,
    IReadOnlyList<string> FirdsVenueCodes = null,
    IReadOnlyList<string> HomeVenueCodes = null,
    string FirdsAuthority = "ESMA",
    int? NumericTickerWidth = null,
    IReadOnlyList<string> ExtendedSessionCodes = null,
    bool HomeRequiresIssuerRequest = false
)
{
    // Let a company-requested listing on another market join the same security as its home line by ISIN.
    // A market without FIRDS and without this flag keeps its country's shares off the registered markets
    // (IssuingCountriesHomedOutsideFirds).
    public bool AllowsRequestedLinesElsewhere { get; init; }

    // The market's venue codes on which a quotation its company never requested is admitted as a second line of a share
    // held on another market (EquityMarketDirectoryGate.IsHeldSecondLine). A code taken off the list has its second lines
    // withdrawn by the next directory pass.
    public IReadOnlyList<string> SecondLineCodes { get; init; } = [];

    // Keeps the market out of customer directories and price readers while its price source is being proven.
    // The register-led pass stores confirmed lines and their claims as unverified listings.
    // The first pass after opening verifies the lines.
    public bool AwaitsPrices { get; init; }

    // The usual week can guide dated close reads outside calendar coverage. It never proves a market is open.
    public bool UseRegularWeekOutsideCalendar { get; init; }

    public EquityTradingWeek RegularTradingWeek { private get; init; }

    public IReadOnlyList<EquityTradingWeekChange> RegularTradingWeekChanges { private get; init; } =
    [];

    public EquityTradingWeek WeekOn(DateOnly date)
    {
        var week = RegularTradingWeek;
        var effective = DateOnly.MinValue;
        foreach (var change in RegularTradingWeekChanges)
        {
            if (change.EffectiveFrom > date || change.EffectiveFrom < effective)
                continue;
            week = change.Week;
            effective = change.EffectiveFrom;
        }
        return week;
    }

    // Dated closures and special sessions are applied by the calendar reader.
    public bool IsRegularTradingDay(DateOnly date) => WeekOn(date).Includes(date.DayOfWeek);

    // A staged market has no settlement window until its regular session has been established.
    public bool HasSessionTimes => SessionOpen < SessionClose && SessionClose <= ClosingAuctionEnd;

    // An assumed week without established hours can settle only a completed local day.
    public bool CanSettleDailyPrices => HasSessionTimes || UseRegularWeekOutsideCalendar;

    // The local time a dated close can be used. A market with no established hours must finish the entire local day.
    // The caller can allow time for delivery after a stated close. It adds no wait after the end of an assumed day.
    public DateTime? LocalDailySettlement(DateOnly date, TimeSpan deliveryDelay = default)
    {
        if (HasSessionTimes)
            return date.ToDateTime(CloseOn(date).ClosingAuctionEnd).Add(deliveryDelay);
        return UseRegularWeekOutsideCalendar && date < DateOnly.MaxValue
            ? date.AddDays(1).ToDateTime(TimeOnly.MinValue)
            : null;
    }

    // Set where a line of the market is never a company's main one, whatever happens to its other lines: a receipt trades
    // a different unit from the share it stands for, so its price and counts never speak for the company.
    public bool NeverPresents { get; init; }

    // Set where callers write the market's tickers bare, as US tickers. A bare ticker names one of its lines only when no
    // US listing holds the ticker.
    public bool AnswersBareTickers { get; init; }

    // The country a reader shows for the market, where the stored CountryCode is not a country of ISO 3166.
    public string ShownCountryCode { get; init; } = CountryCode;

    // Venue codes that quote the market's own shares again in another session (Milan's after-hours MTAH);
    // such a line never prices the share, so it loses the presentation to its share's regular line.
    public IReadOnlyList<string> ExtendedSessionCodes { get; init; } = ExtendedSessionCodes ?? [];

    // The venue codes FIRDS records this market's lines under; a regulator files Xetra by segment, never as XETR.
    public IReadOnlyList<string> FirdsVenueCodes { get; init; } =
        FirdsVenueCodes ?? MarketIdentifierCodes;

    // Set where a home venue's open market includes foreign shares without the issuer's consent (German Freiverkehr);
    // a FIRDS home share then needs a home-venue line that states the issuer requested admission.
    public bool HomeRequiresIssuerRequest { get; init; } = HomeRequiresIssuerRequest;

    // CFI classes, beyond ordinary and preference shares, that can be a company's own listed equity on this market:
    // equity and cooperative certificates FIRDS classes as other equity (EM), depositary receipts (ED) and a share the
    // register classes as convertible (EC). A line of such a class passes the share checks only in the market's own
    // register, on one of its FIRDS venues, with a home venue of the market as its relevant venue, and only while the
    // register lists no share of its issuer under another ISIN: the receipt or certificate of a company whose shares
    // trade is a second line of it, and stays refused as the same class anywhere else does.
    public IReadOnlyList<string> OtherEquityClasses { get; init; } = [];

    // Set where a company's ordinary share is its main listing, so a company presented by a preferred share moves to it.
    // Never set where the preferred share can be the main, most traded line, as on B3.
    public bool OrdinarySharePresents { get; init; }

    // Set where a preferred share is never a company's main listing, not even as its only one: such a company is presented
    // by none of these lines.
    public bool PreferredShareNeverPresents { get; init; }

    // The security kinds the delayed-trades file DelayedTradeSource reads never prints, so a line of one has no delayed
    // print; empty where the file prints every kind the market lists.
    public IReadOnlyList<EquitySecurityKind> DelayedTradeUnprintedKinds { get; init; } = [];

    // Whether the market's delayed-trades file can print a line of this kind; an unknown kind reads as printed.
    public bool PrintsDelayedTrades(EquitySecurityKind? kind) =>
        DelayedTradeSource != null
        && !(kind is { } known && DelayedTradeUnprintedKinds.Contains(known));

    // The source key of the venue's own session-results table (one ready-made bar per line and session), which
    // repairs the daily price feed's bars of the market's settled sessions; null where the venue publishes none.
    public string SessionResultsSource { get; init; }

    // The source key of the venue's archive of one instrument's every session (IInstrumentHistorySource), from which the
    // lines the market's register records as terminated since RetiredLinesSince are stored as withdrawn listings with
    // their daily history; null where the market keeps no retired lines.
    public string RetiredLineSource { get; init; }

    public DateOnly? RetiredLinesSince { get; init; }

    // The operating code people write for a market whose lines are stored under segment codes only (Milan's XMIL);
    // it names the market for a reader and is never stored on a listing.
    public string OperatingCode { get; init; }

    // The zone whose clock fixes the close when it is not the market's own (B3 closes on New York's clock);
    // SessionClose and ClosingAuctionEnd then state the market's clock while both zones keep standard time.
    public string CloseTimeZoneId { get; init; }

    // The midday break on the market's own clock, when continuous trading stops between a morning and an afternoon
    // session (Tokyo, Hong Kong, Singapore, Ho Chi Minh City, the Chinese exchanges); both null where trading runs
    // through the day. A day that closes before the break starts, such as a Hong Kong half day, has no break.
    public TimeOnly? MiddayBreakStart { get; init; }

    public TimeOnly? MiddayBreakEnd { get; init; }

    // Weekdays whose break differs from the usual one above, which every other weekday keeps (Jakarta breaks longer on
    // Fridays). Only a market with a usual break has any.
    public IReadOnlyDictionary<
        DayOfWeek,
        (TimeOnly Start, TimeOnly End)
    > MiddayBreakOverrides { get; init; } =
        new Dictionary<DayOfWeek, (TimeOnly Start, TimeOnly End)>();

    // The midday break of one trading day on the market's own clock, start inclusive and end exclusive; null where
    // trading runs through the day. Whether the day trades at all, or closes before the break, is the calendar's to say.
    public (TimeOnly Start, TimeOnly End)? MiddayBreakOn(DateOnly day) =>
        MiddayBreakOverrides.TryGetValue(day.DayOfWeek, out var own) ? own
        : MiddayBreakStart is { } start && MiddayBreakEnd is { } end ? (start, end)
        : null;

    // A prior dated schedule keeps historical bars on the market's clock when its published session changes.
    public (
        DateOnly Through,
        TimeOnly SessionClose,
        TimeOnly ClosingAuctionEnd
    )? PreviousClosingHours { get; init; }

    // The last continuous print and the closing-auction end on the market's own clock for one trading day.
    public (TimeOnly SessionClose, TimeOnly ClosingAuctionEnd) CloseOn(DateOnly day)
    {
        var (continuous, auction) =
            PreviousClosingHours is { } previous && day <= previous.Through
                ? (previous.SessionClose, previous.ClosingAuctionEnd)
                : (SessionClose, ClosingAuctionEnd);
        if (CloseTimeZoneId == null)
            return (continuous, auction);
        var shift = DaylightShift(CloseTimeZoneId, day) - DaylightShift(TimeZoneId, day);
        return (continuous.Add(-shift), auction.Add(-shift));
    }

    private static TimeSpan DaylightShift(string zoneId, DateOnly day)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        return zone.GetUtcOffset(day.ToDateTime(new TimeOnly(12, 0))) - zone.BaseUtcOffset;
    }

    // The stored codes of the lines that price the market's shares, in catalog order.
    public IEnumerable<string> RegularLineCodes =>
        MarketIdentifierCodes.Where(code => !IsExtendedSession(code));

    // Every venue code, operating or segment, that places a share's home market here.
    public IReadOnlyList<string> HomeVenueCodes { get; init; } =
        HomeVenueCodes ?? MarketIdentifierCodes;

    public bool Contains(string marketIdentifierCode) =>
        marketIdentifierCode != null
        && MarketIdentifierCodes.Contains(marketIdentifierCode, StringComparer.Ordinal);

    public bool IsFirdsVenue(string marketIdentifierCode) =>
        marketIdentifierCode != null
        && FirdsVenueCodes.Contains(marketIdentifierCode, StringComparer.Ordinal);

    public bool IsExtendedSession(string marketIdentifierCode) =>
        marketIdentifierCode != null
        && ExtendedSessionCodes.Contains(marketIdentifierCode, StringComparer.Ordinal);

    public bool IsHomeVenue(string marketIdentifierCode) =>
        marketIdentifierCode != null
        && HomeVenueCodes.Contains(marketIdentifierCode, StringComparer.Ordinal);
}
