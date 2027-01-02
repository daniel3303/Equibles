using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Core.Calendars;
using Equibles.Core.Contracts;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Repositories;
using Equibles.Prices.Repositories.Technicals;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Prices.Mcp.Tools;

[McpServerToolType]
public class StockPriceTools
{
    // A 52-week window whose oldest stored bar starts later than this many days past the
    // year boundary is a shorter listed history, not a full year — markets close for
    // holidays and weekends, but a window starting weeks late is a young listing.
    private const int BaselineSlackDays = 14;

    // The widest window a weekend plus a holiday leaves without a session; an empty window wider than
    // this inside a listing's stored history is a gap in the data.
    private const int MaxSessionlessDays = 4;

    private readonly EquityDailyStockPriceRepository _priceRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly McpToolRunner _runner;
    private readonly ILogger<StockPriceTools> _logger;

    // Injected as a sequence so the dependency stays optional: a deployment that releases every
    // stored bar to every caller registers nothing and resolves an empty one.
    private readonly IDailyBarRelease _release;

    // Markets besides stocks the indicator tool reads; empty unless a deployment registers one.
    private readonly IReadOnlyList<ITechnicalIndicatorMarket> _markets;

    // Optional: a host that resolves a retired US ticker names the line whose stored bars answer it, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // Optional as-traded closes; with none registered the daily table keeps its columns.
    private readonly IDailyRawCloseSource _rawCloses;

    // Optional closes newer than the stored bars; with none registered the latest-close answer keeps to the bars.
    private readonly INewerCloseSource _newerCloses;

    private readonly ICloseSessionGapSource _closeGaps;
    private readonly IVenueSessionCalendarSource _venueCalendars;

    // Optional confirmed price discrepancies; with none registered only splits divide a weekly or monthly bar.
    private readonly IPriceDiscrepancySource _priceDiscrepancies;

    public StockPriceTools(
        EquityDailyStockPriceRepository priceRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<StockPriceTools> logger,
        IEnumerable<IDailyBarRelease> releases = null,
        IEnumerable<ITechnicalIndicatorMarket> markets = null,
        IRetiredTickerSource retiredTickers = null,
        IEnumerable<IDailyRawCloseSource> rawCloses = null,
        IEnumerable<INewerCloseSource> newerCloses = null,
        IEnumerable<ICloseSessionGapSource> closeGaps = null,
        IEnumerable<IVenueSessionCalendarSource> venueCalendars = null,
        IEnumerable<IPriceDiscrepancySource> priceDiscrepancies = null
    )
    {
        _retiredTickers = retiredTickers;
        _rawCloses = rawCloses?.FirstOrDefault();
        _newerCloses = newerCloses?.FirstOrDefault();
        _closeGaps = closeGaps?.FirstOrDefault();
        _venueCalendars = venueCalendars?.FirstOrDefault();
        _priceDiscrepancies = priceDiscrepancies?.FirstOrDefault();
        _priceRepository = priceRepository;
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
        _release = releases?.FirstOrDefault();
        _markets = markets?.ToList() ?? [];
        _logger = logger;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetStockPrices", Title = "Price History", ReadOnly = true)]
    [Description(
        "Get daily, weekly or monthly OHLCV (Open, High, Low, Close, Volume) price history for a stock. Useful for technical analysis, charting, and price trend analysis. Weekly (ISO week) and monthly bars roll up the daily rows, dated by their last session; an incomplete one is marked partial. If a price discrepancy or unconfirmed split divides one, it holds only its latest part. US listings are in USD, others (MIC:TICKER) in local currency, named in the output. Adj Close (shown when it differs from Close) is adjusted for splits and cash dividends; a dash there means no valid adjusted close is stored, and Close is no substitute. Captured corporate-action changes trigger a full-history refresh of the exact listed series, but the stored rows do not certify which split basis the provider returned. Do not treat reconciliation status alone as proof that a window is a consistent total-return series. Zero-volume carry-forward candles are excluded because they do not establish a traded market price."
    )]
    public Task<string> GetStockPrices(
        [Description(
            "Stock ticker (AAPL, MSFT; class shares BRK-B or BRK.B), MIC:TICKER for a non-US listing (XPAR:AIR, XLON:BP, XHKG:00005), or a US listing's ID"
        )]
            string ticker,
        [Description("First day, YYYY-MM-DD (default 1 year ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Bars to return (default 260, max 500); the newest are kept, listed oldest to newest"
        )]
        // 260 covers the default 1-year window: a year holds ~251 trading sessions, so the
        // old default of 250 silently dropped the oldest day(s) of its own default range.
        int maxResults = 260,
        [Description(
            "daily (default), weekly or monthly; weekly or monthly fits a long history in one call"
        )]
            string interval = "daily",
        [Description(
            "Weekly or monthly only: for a week or month divided by a split that is not confirmed restated or by a confirmed price discrepancy, true lists each part as its own bar, false (default) only the latest part"
        )]
            bool includeAllSegments = false
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (!PriceBarAggregation.TryParse(interval, out var barInterval))
                    return $"Invalid interval '{interval}'. Use daily, weekly or monthly.";

                var (listing, stockError) = await ResolveTicker(ticker, includeRetired: true);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError)
                        + await DelistedStorageNote(ticker);

                var hold = await GetHold();
                var delistedNotice = await DelistedNotice(listing, hold);
                var rangeError = ParseRangeStrict(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcYearsAgo(1),
                    out var start,
                    out var end
                );
                if (rangeError != null)
                    return WithDelistedNotice(rangeError, delistedNotice);

                maxResults = McpLimit.Clamp(maxResults);
                var requestedEnd = end;
                var holdNote = ClampToRelease(hold, ref end);

                var rangeQuery = Traded(listing, start, end);
                var aggregated = barInterval != PriceBarInterval.Daily;
                var (total, records, adjustedCloses, breaks) = await ReadRange(
                    listing,
                    rangeQuery,
                    aggregated ? null : maxResults,
                    withBreaks: aggregated
                );
                if (total == 0)
                    return WithDelistedNotice(
                        WithHoldNote(
                            WithAutoResolveNote(
                                await DescribeEmptyRange(listing, hold, start, requestedEnd),
                                listing
                            ),
                            holdNote
                        ),
                        delistedNotice
                    );
                if (aggregated)
                    return WithDelistedNotice(
                        WithHoldNote(
                            WithAutoResolveNote(
                                RenderAggregated(
                                    listing,
                                    records,
                                    barInterval,
                                    start,
                                    end,
                                    maxResults,
                                    holdNote,
                                    adjustedCloses,
                                    breaks,
                                    includeAllSegments
                                ),
                                listing
                            ),
                            holdNote
                        ),
                        delistedNotice
                    );

                // The adjusted series is replaced in full after captured splits and cash
                // dividends. A differing column is useful evidence, but the provider response does
                // not certify one universal split basis across every raw window.
                var hasAdjustment = records.Any(p => adjustedCloses.Of(p) != p.Close);
                var listingTitle = ListingTitle(listing);
                var rawCloses = await RawCloses(records);
                var rawHeader = rawCloses == null ? "" : " Raw Close |";
                var rawRule = rawCloses == null ? "" : "-----------|";

                var result = hasAdjustment
                    ? StartTable(
                        $"Daily prices for {listingTitle}:",
                        "| Date | Open | High | Low | Close | Adj Close | Volume |" + rawHeader,
                        "|------|------|------|-----|-------|-----------|--------|" + rawRule
                    )
                    : StartTable(
                        $"Daily prices for {listingTitle}:",
                        "| Date | Open | High | Low | Close | Volume |" + rawHeader,
                        "|------|------|------|-----|-------|--------|" + rawRule
                    );

                result.AppendRows(
                    records.OrderBy(p => p.Date),
                    p =>
                        (
                            hasAdjustment
                                ? $"| {p.Date:yyyy-MM-dd} | {McpFormat.PriceOrDash(p.Open)} | {McpFormat.Price(p.High)} | {McpFormat.Price(p.Low)} | {McpFormat.Price(p.Close)} | {McpFormat.PriceOrDash(adjustedCloses.Of(p))} | {McpFormat.WholeNumber(p.Volume)} |"
                                : $"| {p.Date:yyyy-MM-dd} | {McpFormat.PriceOrDash(p.Open)} | {McpFormat.Price(p.High)} | {McpFormat.Price(p.Low)} | {McpFormat.Price(p.Close)} | {McpFormat.WholeNumber(p.Volume)} |"
                        )
                        + (
                            rawCloses == null
                                ? ""
                                : $" {McpFormat.PriceOrDash(rawCloses.TryGetValue(p.Date, out var raw) ? raw : null)} |"
                        )
                );

                AppendNewestKeptTruncationNote(result, records.Count, total);
                AppendCloseOutsideRangeNote(
                    result,
                    records.OrderBy(p => p.Date).Select(p => (p.Date, p.High, p.Low, p.Close))
                );
                AppendWithheldOpenNote(
                    result,
                    records.OrderBy(p => p.Date).Where(p => p.Open == null).Select(p => p.Date)
                );

                result.AppendLine();
                result.AppendLine(
                    hasAdjustment
                        ? "_Adj Close is the closing price adjusted for splits and cash dividends. Captured splits and cash dividends trigger a full-history refresh, but stored rows do not certify which split basis the provider returned. Do not infer a consistent total-return window from reconciliation status alone._"
                        : "_Adj Close equals Close on every row shown. Captured splits and cash dividends trigger a full-history refresh, but equality does not prove that a split-spanning window uses one basis._"
                );
                if (records.Any(p => adjustedCloses.Of(p) == null))
                    result.AppendLine(UnusableAdjustedCloseNote(adjustedCloses));
                if (rawCloses != null)
                    result.AppendLine(
                        "_Raw Close is the recorded as-traded close for that session, before any later split or cash distribution adjustment. A dash means no verified as-traded close is available for that day._"
                    );

                McpResultCapture.Record(
                    new StockPriceHistoryCapture(
                        CaptureListing(listing),
                        PriceBarInterval.Daily,
                        start,
                        end,
                        total,
                        records
                            .OrderBy(p => p.Date)
                            .Select(p => DailyBar(p, adjustedCloses))
                            .ToList(),
                        holdNote,
                        rawCloses
                    )
                );
                return WithDelistedNotice(
                    WithHoldNote(WithAutoResolveNote(result.ToString(), listing), holdNote),
                    delistedNotice
                );
            },
            "GetStockPrices",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    [McpServerTool(
        Name = "GetLatestClosingPrices",
        Title = "Latest Closing Prices",
        ReadOnly = true
    )]
    [Description(
        "Get each ticker's newest settled daily close (USD for US listings; MIC:TICKER in its own trading currency, named in a note), with one-session change, volume, and trailing 52-week closing range. Settled history, not an intraday quote. Rows can have different dates while a session settles; use the Date column. A former ticker answers under the company's current one, named in a note. Change requires the immediately preceding trading session's close on that exchange. It is omitted if a session is missing, a gap is unverified or a split separates the closes. Split-limited or partial 52-week ranges are marked. 52W High Date and 52W Low Date give the latest session closing at each extreme. A MIC:TICKER listing whose newest session has only its close so far also gets a row under Newer closes: that is its latest close, without open, high, low or volume."
    )]
    public Task<string> GetLatestClosingPrices(
        [Description(
            "Up to 25 tickers (AAPL, MSFT; class shares BRK-B or BRK.B), or MIC:TICKER for a non-US listing (XPAR:AIR)"
        )]
            string[] tickers
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (tickers == null || tickers.Length == 0)
                    return "No tickers provided.";

                var segments = tickers
                    .SelectMany(ticker => ticker == null ? [null] : ticker.Split(','))
                    .Select(segment => segment?.Trim())
                    .ToList();
                if (segments.All(string.IsNullOrWhiteSpace))
                    return "No tickers provided.";
                // A batch over the cap is answered for its first 25 rather than refused: one long
                // watchlist would otherwise return nothing at all.
                var unread = Math.Max(0, segments.Count - MaxLatestPriceTickers);
                if (unread > 0)
                    segments = segments.Take(MaxLatestPriceTickers).ToList();

                var tickerList = new List<string>();
                var seenTickers = new HashSet<string>(StringComparer.Ordinal);
                // A dotted segment is looked up as typed, so a provider suffix (MC.PA) is not folded to MC-PA.
                var dottedSpelling = new Dictionary<string, string>(StringComparer.Ordinal);
                var invalidSegments = new List<string>();
                foreach (var segment in segments)
                {
                    var normalizedTicker =
                        ListingSymbolResolutionExtensions.TryParseCallerVenue(
                            segment,
                            out var venueCode,
                            out var venueTicker
                        )
                            ? EquityListingSymbol.Display(venueTicker, null, venueCode)
                        : UsListingId.TryParse(segment, out var listingId) ? listingId.ToString()
                        : TickerNormalizer.NormalizeDashListed(segment);
                    if (normalizedTicker == null)
                    {
                        // One symbol this tool cannot read (an index such as ^GSPC) gets its own
                        // row; refusing the batch hid every valid ticker beside it.
                        if (!string.IsNullOrWhiteSpace(segment))
                            invalidSegments.Add(segment);
                        continue;
                    }
                    if (seenTickers.Add(normalizedTicker))
                    {
                        tickerList.Add(normalizedTicker);
                        if (segment.Contains('.') && venueCode == null)
                            dottedSpelling[normalizedTicker] = TickerNormalizer.NormalizeListed(
                                segment
                            );
                    }
                }

                // Nothing readable in the batch: answer before any repository is touched.
                if (tickerList.Count == 0)
                {
                    if (invalidSegments.Count == 0)
                        return "No tickers provided.";
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, invalidSegments[0]);
                    return $"Invalid ticker '{invalidSegments[0]}'. Use 1-32 ASCII letters, digits, dots, or dashes.";
                }

                var result = StartTable(
                    "Latest prices:",
                    "| Ticker | Date | Close | Change | Change % | Volume | 52W High | 52W Low | Off High (% of High) | Above Low (% of Low) | 52W High Date | 52W Low Date |",
                    "|--------|------|-------|--------|----------|--------|----------|---------|----------------------|----------------------|---------------|--------------|"
                );

                // Set when at least one ticker's change columns were withheld because its
                // stored series skips the prior session, so the footnote explains the em-dash
                // rather than leaving the caller to read it as missing coverage.
                var gapped = false;

                // Set when a ticker's 52-week window holds less than a full year of stored
                // history (a recent listing), so the starred range is explained.
                var shortWindow = false;

                // Set when a ticker's raw 52-week window crosses a captured split. Raw rows carry
                // no basis metadata, so bars before the latest split are withheld and starred.
                var splitLimitedWindow = false;
                // Set when a day change is withheld because the previous session sits before a
                // recorded split, whatever the range did.
                var changeAcrossSplit = false;

                // Sessions of the rendered rows: more than one means the newest session is
                // still settling for part of the batch, which earns its own footnote.
                var rowDates = new HashSet<DateOnly>();
                var latestByTicker = new Dictionary<string, LatestPriceSelection>();

                // Quote unit of each venue row, named in a note because the table has no currency column.
                var venueUnits = new Dictionary<string, string>(StringComparer.Ordinal);
                var placeholderByTicker = new Dictionary<string, string>();
                // Venue listings without a traded bar to show, which can still have a newer close.
                var venuesWithoutBar = new Dictionary<Guid, PricedListing>();
                // A bare ticker listed only outside the US is named in one note with its MIC:TICKER spellings.
                var venueSpellings = new List<string>();
                // A bare ticker answered by its sole listing outside the US, and one a retired US listing held.
                var autoResolved = new List<string>();
                var retiredUs = new List<string>();
                // A former ticker answered by the line its company trades today, and the symbols already in a row, since
                // a batch can name both tickers of that line.
                var renamedUs = new List<string>();
                var renamedRows = new HashSet<string>(StringComparer.Ordinal);
                // A MIC:TICKER naming a withdrawn line has no current close; its stored history is read elsewhere.
                var retiredVenues = new List<string>();
                var capturedRows = new List<LatestClosingPriceRow>();
                var unresolvedTickers = new List<string>();
                var hold = await GetHold();

                string AsTyped(string ticker) => dottedSpelling.GetValueOrDefault(ticker) ?? ticker;
                // One read names a list's plain US tickers. The others, and a ticker asked alone, take the single
                // lookup, which knows the former tickers and the listings abroad.
                var plainListings = await _commonStockRepository.ResolveByTickers(
                    tickerList.Count > 1 ? tickerList.Select(AsTyped).ToList() : []
                );
                var listingByTicker = new Dictionary<string, PricedListing>();
                foreach (var ticker in tickerList)
                {
                    var lookup = AsTyped(ticker);
                    if (plainListings.TryGetValue(lookup, out var plain))
                    {
                        listingByTicker[ticker] = new PricedListing(
                            plain.Stock,
                            plain.Line.Ticker,
                            null
                        );
                        continue;
                    }
                    // A listing that trades, named by its ID, is read by that ID: its ticker can name two of its
                    // company's lines. One that ended has no latest close and is refused below.
                    if (
                        await _retiredTickers.LineOf(_commonStockRepository, lookup) is
                        { Listing.Active: true } line
                    )
                    {
                        listingByTicker[ticker] = new PricedListing(
                            line.Stock,
                            line.Listing.Ticker,
                            null,
                            Line: line
                        );
                        continue;
                    }
                    var (listing, usError, usMiss) = await ResolveTickerOrUsMiss(lookup);
                    var renamed = usMiss
                        ? await _retiredTickers.AfterMiss(
                            _commonStockRepository,
                            lookup,
                            RetiredTickerRead.LatestPrice
                        )
                        : null;
                    if (renamed?.Listing != null)
                    {
                        listing = new PricedListing(
                            renamed.Stock,
                            renamed.Listing.Ticker,
                            null,
                            Retired: renamed
                        );
                        renamedUs.Add(
                            $"{MarkdownTable.EscapeCell(ticker)} → {listing.PriceTicker} ({MarkdownTable.EscapeCell(listing.Stock.Name)})"
                        );
                    }
                    var abroad =
                        usMiss && listing == null
                            ? await ResolveBareTickerAbroad(lookup, usError)
                            : null;
                    if (abroad?.Listing != null)
                    {
                        listing = abroad.Listing;
                        autoResolved.Add(
                            $"{MarkdownTable.EscapeCell(ticker)} → {listing.Symbol} ({MarkdownTable.EscapeCell(listing.Stock.Name)})"
                        );
                    }
                    if (listing == null)
                    {
                        AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, ticker);
                        placeholderByTicker[ticker] = "Not found";
                        unresolvedTickers.Add(ticker);
                        if (await RetiredVenueRefusal(lookup) is { } retiredVenue)
                            retiredVenues.Add(MarkdownTable.EscapeCell(retiredVenue));
                        if (abroad?.RetiredNote != null)
                            retiredUs.Add(
                                $"{MarkdownTable.EscapeCell(ticker)} → {MarkdownTable.EscapeCell(abroad.RetiredNote.TrimEnd('.'))}"
                            );
                        var venues = abroad?.Venues ?? [];
                        var more = abroad?.More ?? false;
                        if (venues.Count > 0)
                            venueSpellings.Add(
                                $"{MarkdownTable.EscapeCell(ticker)} → "
                                    + string.Join(
                                        ", ",
                                        venues.Select(venue =>
                                            $"{venue.Symbol} ({MarkdownTable.EscapeCell(venue.IssuerName)})"
                                        )
                                    )
                                    + (more ? ", among others" : "")
                            );
                        continue;
                    }
                    listingByTicker[ticker] = listing;
                }

                // Newest two bars of every row in one read: the latest row plus the prior close
                // needed for the day-over-day change columns.
                var newestTwo = await NewestTwo(listingByTicker.Values, hold);
                foreach (var ticker in tickerList)
                {
                    if (!listingByTicker.TryGetValue(ticker, out var listing))
                        continue;
                    var latestTwo = listing.SeriesId is { } seriesId
                        ? newestTwo[seriesId].Where(bar => listing.Holds(bar.Date)).ToList()
                        : [];
                    if (latestTwo.Count == 0)
                    {
                        if (listing.Venue != null)
                            venuesWithoutBar[listing.Venue.Id] = listing;
                        else if (hold == null || !await Traded(listing).AnyAsync())
                            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
                        placeholderByTicker[ticker] = "No data";
                        continue;
                    }

                    latestByTicker[ticker] = new LatestPriceSelection(
                        listing,
                        latestTwo[0],
                        latestTwo.Count > 1 ? latestTwo[1] : null
                    );
                }

                // One split query for the whole batch; attribution is resolved in memory per listing.
                var batchSplits = new List<StockSplit>();
                if (latestByTicker.Count > 0)
                {
                    var stockIds = latestByTicker
                        .Values.Select(selection => selection.Listing.Stock.Id)
                        .Distinct()
                        .ToArray();
                    var earliestCutoff = latestByTicker.Values.Min(selection =>
                        selection.Price.Date.AddDays(-365)
                    );
                    var latestEnd = latestByTicker.Values.Max(selection => selection.Price.Date);
                    batchSplits = await _stockSplitRepository
                        .GetAll()
                        .Where(split =>
                            stockIds.Contains(split.EquityIssuerId)
                            && split.EffectiveDate > earliestCutoff
                            && split.EffectiveDate <= latestEnd
                        )
                        .ToListAsync();
                }

                var venuePairs = latestByTicker
                    .Values.Where(selection => selection.Listing.Venue != null)
                    .Select(selection => new LatestCloseSessions(
                        selection.Listing.Venue.Id,
                        selection.Listing.Venue.MarketIdentifierCode,
                        selection.Price.Date,
                        selection.Previous?.Date
                    ))
                    .DistinctBy(listing => listing.ListingId)
                    .ToList();
                var active = latestByTicker
                    .Values.Where(selection => selection.Listing.Venue is { Active: true })
                    .Select(selection => selection.Listing.Venue.Id)
                    .ToHashSet();
                var missingSessions = await MissingSessions(
                    venuePairs.Where(pair => active.Contains(pair.ListingId)).ToList(),
                    hold
                );
                var venueCalendars = await VenueCalendars(venuePairs);
                var windows = venuePairs
                    .Where(pair =>
                        pair.Previous is { } previous
                        && pair.Latest.DayNumber - previous.DayNumber > 1
                        && venueCalendars
                            .GetValueOrDefault(pair.ListingId)
                            ?.Next(previous, pair.Latest) == pair.Latest
                    )
                    .Select(p => (p.ListingId, p.Previous.GetValueOrDefault(), p.Latest))
                    .ToList();
                var intervening =
                    windows.Count == 0
                        ? []
                        : await _priceRepository
                            .GetBetweenSessions(windows)
                            .AsNoTracking()
                            .ToListAsync();
                var between = intervening.ToLookup(row => row.EquityListingId);
                var reportedGaps = new List<string>();
                var splitsByIssuer = new IssuerSplitIndex(batchSplits);
                var yearByTicker = latestByTicker.ToDictionary(
                    row => row.Key,
                    row => YearEndingOn(row.Value, splitsByIssuer)
                );
                var yearOfCloses = await YearOfCloses(
                    latestByTicker.Select(row => (row.Value.Price, yearByTicker[row.Key].Range))
                );
                // Two spellings of one venue listing (SAP.DE and XETR:SAP) answer one row.
                var answeredVenueListings = new HashSet<Guid>();
                // So do the ticker and the ID of one US listing.
                var answeredUsListings = new HashSet<Guid>();
                var venueRows = new List<(string Symbol, Guid ListingId, DateOnly? Date)>();
                foreach (var ticker in tickerList)
                {
                    if (!latestByTicker.TryGetValue(ticker, out var selection))
                    {
                        result.AppendLine(PlaceholderRow(ticker, placeholderByTicker[ticker]));
                        continue;
                    }

                    var listing = selection.Listing;
                    if (listing.Venue != null && !answeredVenueListings.Add(listing.Venue.Id))
                        continue;
                    if (
                        listing.Retired != null
                        && (
                            tickerList.Contains(listing.PriceTicker)
                            || !renamedRows.Add(listing.PriceTicker)
                        )
                    )
                        continue;
                    EquityDailyStockPrice price = selection.Price;
                    EquityDailyStockPrice previous = selection.Previous;
                    if (
                        listing.Venue == null
                        && listing.Retired == null
                        && !answeredUsListings.Add(price.EquityListingId)
                    )
                        continue;
                    var (cutoff, basis, rangeWindow) = yearByTicker[ticker];
                    var rowSymbol =
                        listing.Venue == null && listing.Retired == null && listing.Line == null
                            ? ticker
                            : listing.Symbol;
                    var quotationUnit = listing.Venue == null ? null : QuoteUnit(listing.Venue);
                    if (listing.Venue != null)
                        venueUnits[rowSymbol] = quotationUnit;
                    var missing =
                        listing.Venue != null
                        && missingSessions.TryGetValue(listing.Venue.Id, out var gap)
                        && (hold == null || gap < hold.Session)
                            ? (DateOnly?)gap
                            : null;
                    if (missing is { } missingDate)
                        reportedGaps.Add(
                            $"{rowSymbol} on {McpFormat.Invariant(missingDate, "yyyy-MM-dd")}"
                        );
                    var previousClose =
                        missing != null || previous == null ? null
                        : listing.Venue == null
                            ? DayChangeBasis(price, previous, basis.SplitBoundaryDate)
                        : venueCalendars
                            .GetValueOrDefault(listing.Venue.Id)
                            ?.Basis(
                                previous.Date,
                                previous.Close,
                                price.Date,
                                between[listing.Venue.Id],
                                basis.Start
                            );
                    var rowChangeAcrossSplit =
                        previousClose == null
                        && previous != null
                        && basis.SplitBoundaryDate is { } boundary
                        && previous.Date < boundary;
                    changeAcrossSplit |= rowChangeAcrossSplit;
                    var changeCell = "—";
                    var changePctCell = "—";
                    decimal? dayChange = null;
                    decimal? dayChangePercent = null;
                    if (previousClose != null)
                    {
                        var change = price.Close - previousClose.Value;
                        dayChange = change;
                        dayChangePercent = change / previousClose.Value * 100m;
                        changeCell = McpFormat.SignedPrice(change);
                        changePctCell =
                            McpFormat.Invariant(dayChangePercent.Value, "+0.00;-0.00;0.00") + "%";
                    }
                    else if (
                        previous != null
                        && listing.Venue == null
                        && !IsPriorSession(price, previous)
                    )
                    {
                        // Only a skipped session earns the footnote. A prior row with a
                        // non-positive close or one before a split boundary is blanked too, and
                        // saying "no row for the session before" about either would be wrong.
                        gapped = true;
                    }
                    var range = ClosingRange.Of(
                        yearOfCloses[price.EquityListingId]
                            .Where(close => listing.Holds(close.Date))
                    );
                    var cells =
                        range == null
                            ? FiftyTwoWeekCells.Empty
                            : BuildFiftyTwoWeekCells(
                                price.Close,
                                range.High,
                                range.Low,
                                range.Oldest,
                                cutoff,
                                rangeWindow.IsSplitLimited,
                                range.HighDate,
                                range.LowDate
                            );
                    var rowShort52WeekWindow =
                        range != null
                        && range.Oldest > cutoff.AddDays(BaselineSlackDays)
                        && !rangeWindow.IsSplitLimited;
                    var rowSplitLimited52WeekWindow = range != null && rangeWindow.IsSplitLimited;
                    shortWindow |= rowShort52WeekWindow;
                    splitLimitedWindow |= rangeWindow.IsSplitLimited;

                    rowDates.Add(price.Date);
                    if (listing.Venue != null)
                        venueRows.Add((rowSymbol, listing.Venue.Id, price.Date));
                    capturedRows.Add(
                        new LatestClosingPriceRow(
                            price.EquityListingId,
                            rowSymbol,
                            ListingName(listing),
                            listing.Venue != null,
                            listing.Venue == null ? "USD" : listing.Venue.TradingCurrency,
                            price.Date,
                            price.Close,
                            previousClose,
                            dayChange,
                            dayChangePercent,
                            price.Volume,
                            range?.High,
                            range?.Low,
                            rowShort52WeekWindow,
                            rowSplitLimited52WeekWindow,
                            rowChangeAcrossSplit,
                            quotationUnit
                        )
                    );
                    result.AppendLine(
                        $"| {rowSymbol} | {price.Date:yyyy-MM-dd} | {McpFormat.Price(price.Close)} | {changeCell} | {changePctCell} | {McpFormat.WholeNumber(price.Volume)} | {cells.High} | {cells.Low} | {cells.OffHigh} | {cells.AboveLow} | {cells.HighDate} | {cells.LowDate} |"
                    );
                }

                foreach (var (listingId, listing) in venuesWithoutBar)
                    venueRows.Add((listing.Symbol, listingId, null));
                var newerListings = await AppendNewerCloses(result, venueRows, hold);
                foreach (var (listingId, listing) in venuesWithoutBar)
                {
                    if (newerListings.Contains(listingId))
                        venueUnits[listing.Symbol] = QuoteUnit(listing.Venue);
                    else if (hold == null || !await Traded(listing).AnyAsync())
                        AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
                }

                if (venueUnits.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: rows written MIC:TICKER are listings outside the US, quoted in their own "
                            + "trading currency: "
                            + string.Join(
                                "; ",
                                venueUnits.Select(unit => $"{unit.Key} in {unit.Value}")
                            )
                            + ". Their Change requires the previous session's close on that exchange. "
                            + "A missing session or unverified gap leaves it blank. Every other row is in USD."
                    );
                }

                if (reportedGaps.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        $"Sessions with no verified close: {string.Join(", ", reportedGaps)}."
                    );
                }

                if (gapped)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: a Change of \"—\" means the stored series has no row for the session "
                            + "before the date shown, so no one-day move can be stated. The close and "
                            + "volume on that row are still correct. Use GetStockPrices to see which "
                            + "sessions are present."
                    );
                }

                if (rowDates.Count > 1)
                {
                    // The settling explanation only holds when the spread is a single session;
                    // a wider spread means some series are simply behind (stale or delisted
                    // listings keep their last stored session) and blaming the nightly settle
                    // would tell the caller a years-old close is a fresh artifact.
                    var newest = rowDates.Max();
                    var oneSessionSpread =
                        venueUnits.Count == 0
                        && rowDates.Min() >= UsMarketCalendar.PreviousTradingDay(newest);
                    result.AppendLine();
                    result.AppendLine(
                        oneSessionSpread
                            ? "Note: rows span two adjacent sessions (see the Date column). Each "
                                + "ticker shows its newest SETTLED daily bar, and for a few hours "
                                + "after a US close some tickers still show the prior session while "
                                + "the fresh bar settles. Anchor any dated output on each row's "
                                + "Date, not on the newest date in the batch."
                            : "Note: rows span more than one session (see the Date column) — some "
                                + "stored series end earlier than others, so anchor any dated "
                                + "output on each row's Date, not on the newest date in the batch."
                    );
                }

                if (shortWindow)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: a 52-week value marked \\* covers a stored history shorter than 52 "
                            + "weeks (for example a recent listing), so it is the range since the "
                            + "history begins, not a full year."
                    );
                }

                if (splitLimitedWindow)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: a 52-week value marked \\* begins at the latest recorded split "
                            + "inside the requested year, because the bars before it are not "
                            + "confirmed restated onto today's basis (GetStockSplits says which "
                            + "splits are); the figures compare only the post-split interval. A "
                            + "split confirmed restated does not shorten the range."
                    );
                }

                if (changeAcrossSplit)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: a Change of \"—\" can mean the previous session falls before a "
                            + "recorded split, where the two closes are not compared."
                    );
                }

                foreach (var segment in invalidSegments.Distinct(StringComparer.Ordinal))
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, segment);
                    unresolvedTickers.Add(segment);
                    result.AppendLine(
                        PlaceholderRow(MarkdownTable.EscapeCell(segment), "Invalid ticker")
                    );
                }
                if (invalidSegments.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: an \"Invalid ticker\" row is not a listing symbol (1-32 ASCII letters, digits, dots, or dashes; MIC:TICKER outside the US). Index symbols such as ^GSPC are not listings."
                    );
                }
                if (autoResolved.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: bare ticker(s) with no US listing resolved to their sole covered listing outside the US: "
                            + string.Join("; ", autoResolved)
                            + ". Pass the MIC:TICKER spelling to target that exchange directly."
                    );
                }
                if (renamedUs.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: former ticker(s) answered by the ticker the company trades under now: "
                            + string.Join("; ", renamedUs)
                            + "."
                    );
                }
                if (retiredUs.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: these \"Not found\" tickers no longer trade in the US under that symbol: "
                            + string.Join("; ", retiredUs)
                            + "."
                    );
                }
                if (retiredVenues.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine($"Note: {string.Join(" ", retiredVenues)}");
                }
                if (venueSpellings.Count > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Note: a bare ticker reads US listings. These \"Not found\" tickers are listed outside "
                            + "the US; pass the MIC:TICKER spelling of the one you mean: "
                            + string.Join("; ", venueSpellings)
                            + "."
                    );
                }
                if (unread > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        $"Note: only the first {MaxLatestPriceTickers} tickers were read; ask for the other {unread} in another call."
                    );
                }

                if (capturedRows.Count > 0)
                {
                    McpResultCapture.Record(
                        new LatestClosingPricesCapture(
                            capturedRows,
                            unresolvedTickers,
                            hold?.Note,
                            unread
                        )
                    );
                }

                return WithHoldNote(result.ToString(), hold?.Note);
            },
            "GetLatestClosingPrices",
            $"tickers: {string.Join(",", tickers ?? [])}"
        );
    }

    // The newest two released bars of each listing, newest first, under the listing that holds them.
    private async Task<ILookup<Guid, EquityDailyStockPrice>> NewestTwo(
        IEnumerable<PricedListing> listings,
        DailyBarHold hold
    )
    {
        var seriesIds = listings
            .Select(listing => listing.SeriesId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        var bars =
            seriesIds.Count == 0
                ? []
                : await _priceRepository.GetNewestTraded(seriesIds, 2, hold?.Session).ToListAsync();
        return bars.OrderByDescending(bar => bar.Date).ToLookup(bar => bar.EquityListingId);
    }

    // The trailing year of a row, anchored on the row's own session so a stock that stopped trading doesn't
    // fabricate a fresh range. A completed provider refresh cannot certify the basis of raw rows, so a captured split
    // inside the requested year moves the comparison start to that split date, unless the split history confirms this
    // exact series restated across it. The day change keeps the strict window either way.
    private static PriceYear YearEndingOn(LatestPriceSelection selection, IssuerSplitIndex splits)
    {
        var (listing, price, _) = selection;
        var cutoff = price.Date.AddDays(-365);
        var issuerSplits = splits.For(listing.Stock.Id);
        if (listing.Venue != null)
        {
            var venueSplits = PriceSeriesSplitScope.ForPriceComparison(
                issuerSplits,
                listing.Venue.Id
            );
            return new PriceYear(
                cutoff,
                ComparablePriceWindow.Resolve(cutoff, price.Date, venueSplits),
                CertifiedSplitBasis
                    .VenueWindow(cutoff, price.Date, venueSplits, listing.Venue)
                    .FromSplit()
            );
        }
        var applicableSplits = PriceSeriesSplitScope.ForPriceComparison(
            listing.OwnSplits(issuerSplits),
            listing.PriceTicker
        );
        return new PriceYear(
            cutoff,
            ComparablePriceWindow.Resolve(cutoff, price.Date, applicableSplits),
            CertifiedSplitBasis.RangeWindow(
                cutoff,
                price.Date,
                applicableSplits,
                listing.PriceTicker
            )
        );
    }

    // The closes behind each row's 52-week range, under the listing that holds them. Two rows of one listing share
    // their newest session, and with it the window.
    private async Task<ILookup<Guid, ListingClose>> YearOfCloses(
        IEnumerable<(EquityDailyStockPrice Newest, ComparablePriceWindow Range)> rows
    )
    {
        var windows = rows.DistinctBy(row => row.Newest.EquityListingId)
            .Select(row => (row.Newest.EquityListingId, row.Range.Start, row.Newest.Date))
            .ToList();
        var closes =
            windows.Count == 0 ? [] : await _priceRepository.GetTradedCloses(windows).ToListAsync();
        return closes.ToLookup(close => close.EquityListingId);
    }

    // Kept apart from the rows above: their volume and 52-week range belong to the full bar's session.
    // A row without a date is a listing with no traded bar to show. Returns the listings it stated a close for.
    private async Task<IReadOnlySet<Guid>> AppendNewerCloses(
        StringBuilder result,
        IReadOnlyCollection<(string Symbol, Guid ListingId, DateOnly? Date)> rows,
        DailyBarHold hold
    )
    {
        if (_newerCloses == null || rows.Count == 0)
            return new HashSet<Guid>();

        IReadOnlyDictionary<Guid, NewerClose> closes;
        try
        {
            closes = await _newerCloses.GetNewerCloses(
                rows.Select(row => row.ListingId).ToList(),
                hold
            );
        }
        // The source is optional: its failure costs the extra table, never the prices already read.
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Newer closes could not be read; the stored bars answer");
            return new HashSet<Guid>();
        }
        var newer = rows.Where(row =>
                closes.TryGetValue(row.ListingId, out var close)
                && close.Close > 0
                && (row.Date == null || close.Date > row.Date)
                && (hold == null || close.Date < hold.Session)
            )
            .ToList();
        if (newer.Count == 0)
            return new HashSet<Guid>();

        result.AppendLine();
        result.AppendLine(
            "Newer closes (close only: open, high, low and volume are not available yet; each is that "
                + "listing's latest settled close, and the table above keeps its newest full daily bar, or No data where it has none):"
        );
        result.AppendLine();
        result.AppendLine("| Ticker | Date | Close | Change | Change % |");
        result.AppendLine("|--------|------|-------|--------|----------|");
        foreach (var row in newer)
        {
            var close = closes[row.ListingId];
            var change = close.PreviousClose is > 0 ? close.Close - close.PreviousClose : null;
            var changeCell = change == null ? "—" : McpFormat.SignedPrice(change.Value);
            var percentCell =
                change == null
                    ? "—"
                    : McpFormat.Invariant(
                        change.Value / close.PreviousClose.Value * 100m,
                        "+0.00;-0.00;0.00"
                    ) + "%";
            result.AppendLine(
                $"| {row.Symbol} | {close.Date:yyyy-MM-dd} | {McpFormat.Price(close.Close)} | {changeCell} | {percentCell} |"
            );
        }
        return newer.Select(row => row.ListingId).ToHashSet();
    }

    private async Task<IReadOnlyDictionary<Guid, DateOnly>> MissingSessions(
        IReadOnlyCollection<LatestCloseSessions> venues,
        DailyBarHold hold
    ) =>
        _closeGaps == null || venues.Count == 0
            ? new Dictionary<Guid, DateOnly>()
            : await _closeGaps.GetMissingSessions(venues, hold);

    private async Task<Dictionary<Guid, VenueSessionCalendar>> VenueCalendars(
        List<LatestCloseSessions> venues
    )
    {
        // The split read covers the trailing year of each released bar. Nothing before that
        // window can establish a comparable basis, even with a complete calendar.
        var pairs = venues.Where(pair => pair.Previous >= pair.Latest.AddDays(-365)).ToList();
        var calendars =
            pairs.Count == 0 || _venueCalendars == null
                ? new Dictionary<LatestCloseSessions, VenueSessionCalendar>()
                : await _venueCalendars.GetCalendars(pairs);
        var result = new Dictionary<Guid, VenueSessionCalendar>();
        foreach (var pair in pairs)
        {
            if (calendars.TryGetValue(pair, out var calendar))
                result[pair.ListingId] = calendar;
            else if (
                EquityMarketCatalog.ByMarketIdentifierCode(pair.MarketIdentifierCode) is { } market
            )
                result[pair.ListingId] = new VenueSessionCalendar(market.IsRegularTradingDay);
        }
        return result;
    }

    public Task<string> GetLatestClosingPrices(string tickers) =>
        GetLatestClosingPrices(tickers?.Split(',', StringSplitOptions.TrimEntries));

    [McpServerTool(
        Name = "GetTechnicalIndicators",
        Title = "Technical Indicators",
        ReadOnly = true
    )]
    [Description(
        "Technical indicators for one stock or ETF, several per call, in one table by date, newest first. Pass ids with optional parameters in parentheses, positional or named, such as rsi, sma(50), macd(12,26,9). Trend: sma ema wma hma vwma dema tema trima kama t3 smma mcginley linreg macd ppo apo adx aroon vortex ichimoku psar supertrend chandelier pivots fibpivots camarilla. Momentum: rsi stoch stochrsi willr cci mom roc ao uo bbp trix cmo dpo coppock kst crsi bop tsi fisher. Volatility: bbands keltner donchian envelopes atr natr tr stddev hv chop mass. Volume: obv adl pvt cho mfi cmf rvol force eom vo. ListTechnicalIndicators gives each id's parameters, bounds and columns. At most 10 indicators and 16 columns a call. Each warms up on history before startDate, so a value never depends on the other indicators; running totals (obv, adl, pvt) start on the range's first day. A value whose look-back crosses a stock split is left out. maxResults=1 gives the latest values."
    )]
    public Task<string> GetTechnicalIndicators(
        [Description(
            "Stock ticker (AAPL, MSFT; class shares BRK-B or BRK.B), MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID."
        )]
            string ticker,
        [Description(
            "A list such as [\"rsi\", \"sma(50)\", \"sma(200)\", \"macd\"], or one string such as \"rsi, sma(50), bbands(period=20,stdDev=2)\""
        )]
            JsonElement indicators,
        [Description("First day, YYYY-MM-DD (default 6 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description("Days to return, newest first (default 60, max 500)")] int maxResults = 60,
        [Description(
            "stock (default; also ETFs); ListTechnicalIndicators names any other market served"
        )]
            string market = null
    ) =>
        GetTechnicalIndicators(
            ticker,
            IndicatorItems(indicators),
            startDate,
            endDate,
            maxResults,
            market
        );

    public Task<string> GetTechnicalIndicators(
        string ticker,
        string indicators,
        string startDate = null,
        string endDate = null,
        int maxResults = 60,
        string market = null
    ) => GetTechnicalIndicators(ticker, [indicators], startDate, endDate, maxResults, market);

    private Task<string> GetTechnicalIndicators(
        string ticker,
        IReadOnlyList<string> indicators,
        string startDate,
        string endDate,
        int maxResults,
        string market
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (indicators == null)
                    return "indicators must be a list of ids or one comma-separated string, such as \"rsi, sma(50)\".";
                var (requests, parseError) = TechnicalIndicatorParser.Parse(indicators);
                if (parseError != null)
                    return parseError;

                maxResults = McpLimit.Clamp(maxResults);

                if (!IsStockMarket(market))
                {
                    var other = _markets.FirstOrDefault(candidate =>
                        candidate
                            .Aliases.Prepend(candidate.Name)
                            .Contains(market.Trim(), StringComparer.OrdinalIgnoreCase)
                    );
                    return other == null
                        ? $"Unknown market '{market.Trim()}'. This server reads {MarketNames()}."
                        : await MarketIndicators(
                            other,
                            ticker,
                            requests,
                            startDate,
                            endDate,
                            maxResults
                        );
                }

                var (listing, records, renderFrom, holdNote, adjustedCloses, error) =
                    await LoadAscendingPriceWindow(
                        ticker,
                        startDate,
                        endDate,
                        TechnicalIndicatorCalculator.WarmupBars(requests)
                    );
                // Only a withdrawn line carries the notice, so a listed one costs no extra read.
                var delistedNotice =
                    listing?.Retired != null || listing?.Venue is { Active: false }
                        ? await DelistedNotice(listing, await GetHold())
                        : null;
                if (error != null)
                    return listing == null && _markets.Count > 0
                        ? $"{error.TrimEnd()} For {MarketList()}, pass market."
                        : WithDelistedNotice(error, delistedNotice);

                var splits = await IndicatorSplits(listing, records[0].Date, records[^1].Date);
                var results = requests
                    .SelectMany(request =>
                        TechnicalIndicatorCalculator.Compute(
                            [request],
                            records,
                            renderFrom,
                            request.Definition.UsesVolume ? splits.Volumes : splits.Prices
                        )
                    )
                    .ToList();
                RecordIndicators(
                    listing,
                    results,
                    records,
                    renderFrom,
                    maxResults,
                    holdNote,
                    adjustedCloses
                );

                var notes = new List<string>();
                if (
                    splits.Prices is { } priceSplit
                    && results.Any(result =>
                        result.SplitCut && !result.Request.Definition.UsesVolume
                    )
                )
                    notes.Add(
                        $"_Values that reach back across the {priceSplit:yyyy-MM-dd} split are left out: stored prices on its two sides may sit on different bases._"
                    );
                if (
                    splits.Volumes is { } volumeSplit
                    && results.Any(result =>
                        result.SplitCut && result.Request.Definition.UsesVolume
                    )
                )
                    notes.Add(
                        $"_Values that read volume and reach back across the {volumeSplit:yyyy-MM-dd} split are left out: stored volumes on its two sides may sit on different bases._"
                    );
                if (AutoResolveNote(listing) is { } autoNote)
                    notes.Add(autoNote);
                return WithDelistedNotice(
                    RenderIndicatorTable(
                        ListingTitle(listing),
                        results,
                        records.Count,
                        renderFrom,
                        maxResults,
                        i => DateAndCloseCells(records[i]),
                        (output, _, value) => Cell(output, value),
                        "the stock's price units (USD for a US listing, otherwise the unit named in the title)",
                        records[renderFrom].Date,
                        notes,
                        holdNote
                    ),
                    delistedNotice
                );
            },
            "GetTechnicalIndicators",
            market == null ? $"ticker: {ticker}" : $"ticker: {ticker}, market: {market}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // One indicator answer for every market: the title, a Date and Close column then one per indicator column, newest
    // first, and the notes on dashes, price units, running totals, then the caller's own.
    private static string RenderIndicatorTable(
        string subject,
        IReadOnlyList<TechnicalIndicatorResult> results,
        int count,
        int renderFrom,
        int maxResults,
        Func<int, string> dateAndClose,
        Func<TechnicalIndicatorOutput, int, decimal?, string> cell,
        string priceUnits,
        DateOnly firstDay,
        IReadOnlyList<string> trailingNotes,
        string holdNote
    )
    {
        var columns = results
            .SelectMany(result =>
                result.Request.Definition.Outputs.Select((output, line) => (result, output, line))
            )
            .ToList();
        var header =
            "| Date | Close | "
            + string.Join(
                " | ",
                columns.Select(column => column.result.Request.ColumnLabel(column.output))
            )
            + " |";
        var separator = "|------|-------|" + string.Concat(columns.Select(_ => "----|"));

        var notes = new List<string>
        {
            "_'—' marks a value whose window lacks enough earlier price history._",
        };
        var priced = results
            .Where(result =>
                result.Request.Definition.Outputs.Any(output =>
                    output.Unit == TechnicalIndicatorUnit.Price
                )
            )
            .Select(result => result.Request.Definition.ShortName)
            .Distinct()
            .ToList();
        if (priced.Count > 0)
            notes.Add($"_{Listed(priced)} {(priced.Count == 1 ? "is" : "are")} in {priceUnits}._");
        var totals = results
            .Where(result => result.Request.Definition.Anchored)
            .Select(result => result.Request.Definition.ShortName)
            .Distinct()
            .ToList();
        var withoutRange = results
            .Where(result => result.RangeCut)
            .Select(result => result.Request.Definition.ShortName)
            .Distinct()
            .ToList();
        if (withoutRange.Count > 0)
            notes.Add(
                $"_{Listed(withoutRange)} {(withoutRange.Count == 1 ? "leaves" : "leave")} out values that read a day without a published open, high or low that {(withoutRange.Count == 1 ? "it reads" : "they read")}._"
            );
        if (totals.Count > 0)
            notes.Add(
                $"_{Listed(totals)} {(totals.Count == 1 ? "is a running total" : "are running totals")} counted from {firstDay:yyyy-MM-dd} (the first day of the range); {(totals.Count == 1 ? "its level shifts" : "their levels shift")} with startDate, so compare slopes, not levels._"
            );
        notes.AddRange(trailingNotes);

        return RenderNewestFirst(
            $"Technical indicators for {subject}: {string.Join(", ", results.Select(result => result.Request.Label))}",
            header,
            separator,
            count,
            renderFrom,
            maxResults,
            i =>
                $"| {dateAndClose(i)} | "
                + string.Join(
                    " | ",
                    columns.Select(column =>
                        cell(
                            column.output,
                            column.result.ExtraDecimals.ElementAtOrDefault(column.line),
                            column.result.Values[column.line][i]
                        )
                    )
                )
                + " |",
            string.Join(Environment.NewLine, notes),
            holdNote
        );
    }

    // The indicators over another market's bars (a coin, a currency pair), read through the market a deployment
    // registered. Prices print in full at the precision they were computed to, as that market's own price tools do.
    private async Task<string> MarketIndicators(
        ITechnicalIndicatorMarket market,
        string ticker,
        IReadOnlyList<TechnicalIndicatorRequest> requests,
        string startDate,
        string endDate,
        int maxResults
    )
    {
        if (!market.ServesVolume)
        {
            var volume = requests
                .Where(request => request.Definition.UsesVolume)
                .Select(request => request.Definition.Id)
                .Distinct()
                .ToList();
            if (volume.Count > 0)
                return $"{Listed(volume)} {(volume.Count == 1 ? "reads" : "read")} traded volume, which the {market.Name} market does not serve; ask without {(volume.Count == 1 ? "it" : "them")}. Indicators that read volume: {string.Join(", ", TechnicalIndicatorCatalog.All.Where(definition => definition.UsesVolume).Select(definition => definition.Id))}.";
        }
        var rangeError = ParseRangeStrict(
            startDate,
            endDate,
            McpToolExecutor.UtcMonthsAgo(6),
            out var start,
            out var end
        );
        if (rangeError != null)
            return rangeError;

        var read = await market.Read(
            ticker,
            start,
            end,
            TechnicalIndicatorCalculator.WarmupBars(requests)
        );
        if (read.Error != null)
            return read.Error;
        if (read.Bars.Count <= read.RenderFrom)
        {
            AnswerOutcome.Mark(AnswerOutcome.NoData, read.Symbol);
            return $"No daily bars for {read.Symbol} in the specified date range."
                + string.Concat(read.Notes.Select(note => $" {note}"));
        }

        var results = TechnicalIndicatorCalculator.Compute(
            requests,
            read.Bars,
            read.RenderFrom,
            null,
            read.Traits
        );
        RecordMarketIndicators(market, read, results, maxResults);

        var notes = new List<string>();
        var counted = results
            .Where(result =>
                result.Request.Definition.Outputs.Any(output =>
                    output.Unit == TechnicalIndicatorUnit.Shares
                )
            )
            .Select(result => result.Request.Definition.ShortName)
            .Distinct()
            .ToList();
        if (counted.Count > 0)
            notes.Add(
                $"_{Listed(counted)} {(counted.Count == 1 ? "counts" : "count")} volume in {read.VolumeUnit}._"
            );
        var traded = results
            .Where(result =>
                result.Request.Definition.Outputs.Any(output =>
                    output.Unit == TechnicalIndicatorUnit.Value
                )
            )
            .Select(result => result.Request.Definition.ShortName)
            .Distinct()
            .ToList();
        if (traded.Count > 0)
            notes.Add(
                $"_{Listed(traded)} {(traded.Count == 1 ? "is" : "are")} in {read.PriceUnit} × {read.VolumeUnit}._"
            );
        notes.AddRange(read.Notes.Select(note => $"_{note}_"));

        return RenderIndicatorTable(
            read.Title,
            results,
            read.Bars.Count,
            read.RenderFrom,
            maxResults,
            i => $"{read.Bars[i].Date:yyyy-MM-dd} | {Full(read.Bars[i].Close)}",
            (output, extra, value) => MarketCell(output, extra, value),
            read.PriceUnit,
            read.Bars[read.RenderFrom].Date,
            notes,
            null
        );
    }

    private static bool IsStockMarket(string market) =>
        string.IsNullOrWhiteSpace(market)
        || market.Trim().ToLowerInvariant() is "stock" or "stocks" or "etf" or "etfs";

    // "stock (default)", or "stock (default), crypto and forex" on a deployment with more markets.
    private string MarketNames() =>
        Listed(["stock (default)", .. _markets.Select(market => market.Name)]);

    // "crypto (a coin such as BTC, in US dollars) or forex (…)".
    private string MarketList()
    {
        var described = _markets.Select(market => $"{market.Name} ({market.Description})").ToList();
        return described.Count == 1
            ? described[0]
            : $"{string.Join(", ", described.Take(described.Count - 1))} or {described[^1]}";
    }

    // A market column at the precision it was computed to, trailing zeros dropped: the catalogue's decimals (four
    // for a price level) plus the digits the scaled computation added.
    private static string MarketCell(TechnicalIndicatorOutput output, int extra, decimal? value) =>
        value is not { } number
            ? "—"
            : Full(
                Math.Round(
                    number,
                    Math.Clamp(
                        (output.Decimals ?? TechnicalIndicatorSeriesTraits.FormulaDecimals) + extra,
                        0,
                        28
                    ),
                    MidpointRounding.AwayFromZero
                )
            );

    // A number in full with trailing zeros dropped (0.2694, not 0.269400000000), never in exponent form.
    private static string Full(decimal value) =>
        (value / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    [McpServerTool(
        Name = "ListTechnicalIndicators",
        Title = "List Technical Indicators",
        ReadOnly = true
    )]
    [Description(
        "Lists every technical indicator GetTechnicalIndicators serves: its id, family, parameters with bounds and defaults, the columns it prints and how to read it."
    )]
    public string ListTechnicalIndicators()
    {
        var result = StartTable(
            "Technical indicators GetTechnicalIndicators serves:",
            "| Id | Indicator | Family | Parameters | Columns | Reading |",
            "|----|-----------|--------|------------|---------|---------|"
        );
        foreach (var definition in TechnicalIndicatorCatalog.All)
        {
            var parameters =
                definition.Parameters.Count == 0
                    ? "none"
                    : TechnicalIndicatorParser.Describe(definition);
            var columns = string.Join(", ", definition.Outputs.Select(output => output.Label));
            result.AppendLine(
                $"| {definition.Id} | {definition.Name} | {definition.Family} | {parameters} | {columns} | {definition.Reading} |"
            );
        }
        result.AppendLine();
        result.AppendLine(
            "_Write an indicator as its id with optional parameters, positional or named: sma(50), macd(12,26,9), bbands(period=20,stdDev=2)._"
        );
        if (_markets.Count > 0)
        {
            var volume = string.Join(
                ", ",
                TechnicalIndicatorCatalog
                    .All.Where(definition => definition.UsesVolume)
                    .Select(definition => definition.Id)
            );
            var sentences = new List<string>
            {
                $"Besides stocks and ETFs (market stock, the default), GetTechnicalIndicators reads {MarketList()}: pass market.",
            };
            sentences.AddRange(
                _markets
                    .Where(market => !market.ServesVolume)
                    .Select(market =>
                        $"The {market.Name} market serves no indicator that reads volume ({volume})."
                    )
            );
            result.AppendLine($"_{string.Join(" ", sentences)}_");
        }
        return result.ToString();
    }

    // The indicators' short names as prose: "SMA", "SMA and ATR", "SMA, MACD and ATR".
    private static string Listed(IReadOnlyList<string> names) =>
        names.Count == 1
            ? names[0]
            : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    // Some clients send the list as one string, others as an array of strings.
    private static IReadOnlyList<string> IndicatorItems(JsonElement indicators) =>
        indicators.ValueKind switch
        {
            JsonValueKind.String => [indicators.GetString()],
            JsonValueKind.Array
                when indicators
                    .EnumerateArray()
                    .All(item => item.ValueKind == JsonValueKind.String) => indicators
                .EnumerateArray()
                .Select(item => item.GetString())
                .ToList(),
            _ => null,
        };

    private static string Cell(TechnicalIndicatorOutput output, decimal? value) =>
        value is not { } number ? "—"
        // Whole-number columns (share totals, the force index) print with thousands separators.
        : output.Decimals == 0 ? McpFormat.WholeNumber((long)Math.Round(number))
        : output.Decimals is { } decimals ? McpFormat.Invariant(number, $"F{decimals}")
        : McpFormat.Price(number);

    // The latest captured split inside the read that an indicator cannot cross. One of prices alone is cut where the
    // price chart is: a series crosses only its own splits the history confirms restated. That proof covers the closes,
    // so one that reads volume is cut at every split.
    private async Task<(DateOnly? Prices, DateOnly? Volumes)> IndicatorSplits(
        PricedListing listing,
        DateOnly first,
        DateOnly last
    )
    {
        if (first >= last)
            return (null, null);
        var splits = await _stockSplitRepository
            .GetByStock(listing.Stock.Id)
            .Where(split => split.EffectiveDate > first && split.EffectiveDate <= last)
            .ToListAsync();
        var applicable =
            listing.Venue == null
                ? PriceSeriesSplitScope.ForPriceComparison(
                    listing.OwnSplits(splits),
                    listing.PriceTicker
                )
                : splits
                    .Where(split =>
                        split.EquityListingId == listing.Venue.Id || split.EquityListingId == null
                    )
                    .ToList();
        var prices =
            listing.Venue == null
                ? CertifiedSplitBasis.ChartWindow(first, last, applicable, listing.PriceTicker)
                : CertifiedSplitBasis.VenueWindow(first, last, applicable, listing.Venue);
        return (
            prices.SplitBoundaryDate,
            ComparablePriceWindow.Resolve(first, last, applicable).SplitBoundaryDate
        );
    }

    private static string ListingName(PricedListing listing) =>
        listing.Venue != null
        || string.Equals(
            UsEquityDirectory.MainLine(listing.Stock)?.Ticker,
            listing.PriceTicker,
            StringComparison.OrdinalIgnoreCase
        )
            ? listing.Stock.Name
            : null;

    private static StockPriceCaptureListing CaptureListing(PricedListing listing) =>
        new(
            listing.Stock,
            listing.PriceTicker,
            listing.Venue,
            listing.Symbol,
            ListingName(listing),
            listing.Venue == null ? null : QuoteUnit(listing.Venue)
        );

    // The as-traded closes for the rows a daily answer shows, keyed only by those rows' dates, so a source that
    // answers more never adds a row or a cell. Null when no source is registered; empty when the rows span more
    // than one listing, since a close belongs to exactly one.
    private async Task<IReadOnlyDictionary<DateOnly, decimal>> RawCloses(
        IReadOnlyList<EquityDailyStockPrice> records
    )
    {
        if (_rawCloses == null)
            return null;
        var listingIds = records.Select(p => p.EquityListingId).Distinct().ToList();
        if (listingIds.Count != 1)
            return new Dictionary<DateOnly, decimal>();
        var dates = records.Select(p => p.Date).ToHashSet();
        var answer = await _rawCloses.GetRawCloses(listingIds[0], dates);
        return (answer ?? new Dictionary<DateOnly, decimal>())
            .Where(pair => dates.Contains(pair.Key) && pair.Value > 0m)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    // The range's row count, its newest rows (all of them without a limit) and the listing's boundary, from one state of
    // the series: the importer replaces a whole history at once, and a boundary read before that says nothing about the
    // rows after it. A split is stamped applied in that same replacement, so the days a bar may not cross are read here too.
    private Task<(
        int Total,
        List<EquityDailyStockPrice> Records,
        AdjustedCloseBoundary AdjustedCloses,
        List<PriceBarBreak> Breaks
    )> ReadRange(
        PricedListing listing,
        IQueryable<EquityDailyStockPrice> range,
        int? newest,
        bool withBreaks
    )
    {
        IQueryable<EquityDailyStockPrice> rows = range.OrderByDescending(p => p.Date);
        if (newest is { } limit)
            rows = rows.Take(limit);
        return _priceRepository.ReadInOneSnapshot(async token =>
        {
            var total = await range.CountAsync(token);
            if (total == 0)
                return (
                    0,
                    new List<EquityDailyStockPrice>(),
                    default(AdjustedCloseBoundary),
                    new List<PriceBarBreak>()
                );
            var records = await rows.ToListAsync(token);
            return (
                total,
                records,
                await AdjustedCloses(listing, token),
                withBreaks ? await PriceBarBreaks(listing, records, token) : []
            );
        });
    }

    // Untracked, like the bars: a stamp the context already holds may be older than this snapshot.
    private async Task<List<PriceBarBreak>> PriceBarBreaks(
        PricedListing listing,
        List<EquityDailyStockPrice> records,
        CancellationToken cancellationToken
    )
    {
        var splits = await _stockSplitRepository
            .GetEffectiveByStock(listing.Stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        // The listing whose bars were read, not its ticker, which another process may have changed since it was resolved.
        var listingId = records[0].EquityListingId;
        return PriceBarBreak
            .Splits(
                listing.Venue == null
                    ? StoredBarSplitBoundaries.ForUsSeries(
                        listing.OwnSplits(splits),
                        listingId,
                        [listing.PriceTicker, await StoredTicker(listingId, cancellationToken)]
                    )
                    : StoredBarSplitBoundaries.ForVenue(splits, listingId)
            )
            .Concat(
                PriceBarBreak.PriceDiscrepancies(
                    await PriceDiscrepancies(listing, records, cancellationToken)
                )
            )
            .ToList();
    }

    private Task<string> StoredTicker(Guid listingId, CancellationToken cancellationToken) =>
        _commonStockRepository
            .GetListings()
            .Where(listing => listing.Id == listingId)
            .Select(listing => listing.Ticker)
            .SingleAsync(cancellationToken);

    // The confirmed discrepancies among the bars just read. A date that opens none of them after the first says
    // nothing about two sessions of this answer, so it divides nothing.
    private async Task<List<DateOnly>> PriceDiscrepancies(
        PricedListing listing,
        List<EquityDailyStockPrice> records,
        CancellationToken cancellationToken
    )
    {
        if (
            _priceDiscrepancies == null
            || listing.Venue != null
            || listing.SeriesId is not { } listingId
            || records.Count < 2
        )
            return [];
        var bars = records.OrderBy(bar => bar.Date).ToList();
        var days =
            await _priceDiscrepancies.GetPriceDiscrepancies(listingId, bars, cancellationToken)
            ?? [];
        return bars.Skip(1).Select(bar => bar.Date).Intersect(days).ToList();
    }

    private async Task<AdjustedCloseBoundary> AdjustedCloses(
        PricedListing listing,
        CancellationToken cancellationToken
    ) =>
        listing.SeriesId is { } seriesId
            ? await _priceRepository.LoadAdjustedCloseBoundary(seriesId, cancellationToken)
            : default;

    // Why cells are dashes, and that no other column stands in for them. A bar whose close is zero
    // too is no evidence against the others, so there may be no boundary to name.
    private static string UnusableAdjustedCloseNote(AdjustedCloseBoundary adjustedCloses) =>
        $"_Adj Close is unavailable (—){(adjustedCloses.UnusableThrough is { } through ? $" through {through:yyyy-MM-dd}" : " where it shows a dash")}: the stored dividend adjustment gives no valid price there. Close is not adjusted for dividends, so do not use it instead or state a dividend-adjusted return that starts there._";

    private static PriceBar DailyBar(
        EquityDailyStockPrice price,
        AdjustedCloseBoundary adjustedCloses
    ) =>
        new(
            price.Date,
            price.Date,
            price.Open,
            price.High,
            price.Low,
            price.Close,
            adjustedCloses.Of(price),
            price.Volume,
            false
        );

    // Records the rows the indicator table prints, oldest first: the table walks newest first from the last record
    // down to renderFrom and stops after maxResults rows. Each indicator keeps the bars before the first printed row
    // that its first values read, so a reader can tell which values a split inside that window reaches.
    private static void RecordIndicators(
        PricedListing listing,
        IReadOnlyList<TechnicalIndicatorResult> results,
        List<EquityDailyStockPrice> records,
        int renderFrom,
        int maxResults,
        string holdNote,
        AdjustedCloseBoundary adjustedCloses
    )
    {
        var first = Math.Max(renderFrom, records.Count - maxResults);
        McpResultCapture.Record(
            new StockIndicatorCapture(
                CaptureListing(listing),
                records.Skip(first).Select(price => DailyBar(price, adjustedCloses)).ToList(),
                results
                    .Select(result =>
                    {
                        var warmupFrom = Math.Max(
                            result.SliceStart,
                            first - (result.ReadsBack - 1)
                        );
                        return new StockIndicatorCaptureSeries(
                            result.Request.Definition.Id,
                            result.Request.Label,
                            result.Request.ParameterText,
                            result
                                .Request.Definition.Outputs.Select(output => output.Label)
                                .ToList(),
                            result
                                .Values.Select(line =>
                                    (IReadOnlyList<decimal?>)line.Skip(first).ToList()
                                )
                                .ToList(),
                            result.ReadsBack,
                            records
                                .Skip(warmupFrom)
                                .Take(Math.Max(0, first - warmupFrom))
                                .Select(price => price.Date)
                                .ToList()
                        );
                    })
                    .ToList(),
                records.Count - renderFrom,
                holdNote
            )
        );
    }

    // The market answer's capture: the printed rows' bars with their exact volumes beside them, and each indicator's
    // printed values with the decimals they carry.
    private static void RecordMarketIndicators(
        ITechnicalIndicatorMarket market,
        TechnicalIndicatorMarketRead read,
        IReadOnlyList<TechnicalIndicatorResult> results,
        int maxResults
    )
    {
        var first = Math.Max(read.RenderFrom, read.Bars.Count - maxResults);
        var printed = read.Bars.Skip(first).ToList();
        McpResultCapture.Record(
            new StockIndicatorCapture(
                null,
                printed
                    .Select(bar => new PriceBar(
                        bar.Date,
                        bar.Date,
                        bar.Open,
                        bar.High,
                        bar.Low,
                        bar.Close,
                        bar.Close,
                        (long)Math.Round(bar.Volume),
                        false
                    ))
                    .ToList(),
                results
                    .Select(result =>
                    {
                        var warmupFrom = Math.Max(
                            result.SliceStart,
                            first - (result.ReadsBack - 1)
                        );
                        return new StockIndicatorCaptureSeries(
                            result.Request.Definition.Id,
                            result.Request.Label,
                            result.Request.ParameterText,
                            result
                                .Request.Definition.Outputs.Select(output => output.Label)
                                .ToList(),
                            result
                                .Values.Select(line =>
                                    (IReadOnlyList<decimal?>)line.Skip(first).ToList()
                                )
                                .ToList(),
                            result.ReadsBack,
                            read.Bars.Skip(warmupFrom)
                                .Take(Math.Max(0, first - warmupFrom))
                                .Select(bar => bar.Date)
                                .ToList()
                        )
                        {
                            ExtraDecimals = result.ExtraDecimals,
                        };
                    })
                    .ToList(),
                read.Bars.Count - read.RenderFrom,
                null
            )
            {
                Market = new StockIndicatorMarketSubject(
                    market.Name,
                    read.Symbol,
                    read.Title,
                    read.PriceUnit,
                    read.VolumeUnit,
                    market.ServesVolume,
                    read.Traits,
                    printed.Select(bar => bar.Volume).ToList()
                ),
            }
        );
    }

    // CommonStock.Name describes the primary SEC listing. Secondary symbols can identify a
    // different share class or fund series, and no authoritative per-listing name is stored.
    // A venue listing names its own issuer and the unit its prices are quoted in.
    private static string ListingTitle(PricedListing listing) =>
        listing.Venue != null
            ? $"{listing.Symbol} ({listing.Stock.Name}), quoted in {QuoteUnit(listing.Venue)}"
        : string.Equals(
            UsEquityDirectory.MainLine(listing.Stock).Ticker,
            listing.PriceTicker,
            StringComparison.OrdinalIgnoreCase
        )
            ? $"{listing.PriceTicker} ({listing.Stock.Name})"
        : listing.PriceTicker;

    // Stored venue prices stay in the unit the exchange quotes, so London reads in pence as it trades.
    private static string QuoteUnit(EquityListing venue) =>
        venue.TradingCurrency == null ? "the listing's local currency"
        : venue.QuoteUnitMultiplier is null or 1m ? venue.TradingCurrency
        : venue.TradingCurrency == "GBP" && venue.QuoteUnitMultiplier == 0.01m
            ? "GBX (pence; 100 GBX = 1 GBP)"
        : $"units of {McpFormat.Invariant(venue.QuoteUnitMultiplier.Value, "0.######")} {venue.TradingCurrency}";

    // Untracked, so every request reads the rows as they are stored now, never a copy its context already holds.
    private IQueryable<EquityDailyStockPrice> Traded(PricedListing listing)
    {
        var bars =
            listing.Venue != null ? _priceRepository.GetTradedByListing(listing.Venue.Id)
            : (listing.Line?.Listing ?? listing.Retired?.Listing) is { } exact
                ? _priceRepository.GetTradedByListing(exact.Id)
            : _priceRepository.GetTradedByStock(listing.Stock, listing.PriceTicker);
        if (listing.Line != null)
            bars = listing.Line.Days.Own(bars, p => p.Date);
        return bars.AsNoTracking();
    }

    private IQueryable<EquityDailyStockPrice> Traded(
        PricedListing listing,
        DateOnly start,
        DateOnly end
    ) => Traded(listing).Where(p => p.Date >= start && p.Date <= end);

    // Resolves a ticker to its exact listing, folding BRK.B to the stored BRK-B, so a secondary listing
    // never falls through to the filer's primary bars; MIC:TICKER, or MC.PA after a US miss, names a venue.
    // A bare ticker no US issuer owns reads its one listing abroad, or is refused naming the candidates.
    // includeRetired is set only by readers of stored daily bars alone: a MIC:TICKER no active line claims may then
    // read its one readable withdrawn venue line, and a bare ticker no US issuer trades the US line a host names for it.
    private async Task<(PricedListing Listing, string Error)> ResolveTicker(
        string ticker,
        bool includeRetired = false
    )
    {
        var (listing, error, usMiss) = await ResolveTickerOrUsMiss(ticker, includeRetired);
        if (!usMiss)
            return (listing, error);
        var abroad = await ResolveBareTickerAbroad(ticker, error);
        return (abroad.Listing, abroad.Error);
    }

    // A bare ticker no current US issuer owns. A retired US listing that carried it is never handed to a
    // listing abroad (FL stays Foot Locker's, not a Canadian FL), so the reply names that listing first.
    // Otherwise one verified listing abroad answers it, recorded as auto-resolved, and several are named.
    private async Task<BareTickerResolution> ResolveBareTickerAbroad(string ticker, string usError)
    {
        var retired = await _commonStockRepository.DescribeRetiredUsTicker(ticker);
        var (venues, more) = await _commonStockRepository.FindVenuesForBareTicker(ticker);
        if (retired.AnyRetired)
        {
            var error = $"{usError} {retired.Note}";
            if (venues.Count > 0)
                error +=
                    $" Outside the US '{ticker.Trim()}' is listed as "
                    + string.Join(
                        ", ",
                        venues.Select(venue => $"{venue.Symbol} ({venue.IssuerName})")
                    )
                    + (more ? ", among others" : "")
                    + "; pass MIC:TICKER if you meant that listing.";
            return new BareTickerResolution(null, error, retired.Note, venues, more);
        }

        if (venues.Count == 1 && !more)
        {
            var (stock, venue, _) = await _commonStockRepository.ResolveListing(venues[0].Symbol);
            if (venue != null)
                return new BareTickerResolution(
                    new PricedListing(stock, venue.Ticker, venue, ticker.Trim()),
                    null,
                    null,
                    venues,
                    false
                );
        }

        return new BareTickerResolution(
            null,
            ListingSymbolResolutionExtensions.NameVenueSpellings(usError, ticker, venues, more),
            null,
            venues,
            more
        );
    }

    // Says a bare ticker read a listing abroad, so the caller sees the exchange and unit it got.
    private static string AutoResolveNote(PricedListing listing) =>
        listing.AutoResolvedFrom == null
            ? null
            : $"_Note: '{listing.AutoResolvedFrom}' has no US listing; resolved to {listing.Symbol} ({listing.Stock.Name}), quoted in {QuoteUnit(listing.Venue)}. Pass {listing.Symbol} directly to target this exchange._";

    private static string WithAutoResolveNote(string output, PricedListing listing) =>
        AutoResolveNote(listing) is { } note
            ? $"{output.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{note}{Environment.NewLine}"
            : output;

    // Why a resolved listing's range holds no traded bar. A range after the newest settled bar, or a short
    // one between stored sessions (a weekend, a holiday), is not missing data; a listing with no stored bars,
    // a range before its history, or a long empty gap is.
    private async Task<string> DescribeEmptyRange(
        PricedListing listing,
        DailyBarHold hold,
        DateOnly start,
        DateOnly end
    )
    {
        var span = await Released(Traded(listing), hold)
            .GroupBy(_ => 1)
            .Select(g => new { First = g.Min(p => p.Date), Last = g.Max(p => p.Date) })
            .FirstOrDefaultAsync();
        // Null for a line that still trades, one a ticker change continued on included.
        var ended = (listing.Venue ?? listing.Retired?.Listing) is { Active: false } line
            ? line
            : null;
        if (span == null)
        {
            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
            // A withheld bar is stored all the same, so none is claimed where one could be.
            if (ended != null && (hold == null || ended.DelistedOn < hold.Session))
                return $"No daily price history is stored for {listing.Symbol}, for this date range or any other.";
            return $"No price data found for {listing.Symbol} in the specified date range.";
        }
        if (start > span.Last && ended != null)
        {
            // Nothing traded after the end; without a known one, or before it, sessions may be missing.
            if (ended.DelistedOn is not { } endedOn || start <= endedOn)
                AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
            return $"No price data found for {listing.Symbol} from {start:yyyy-MM-dd} to {end:yyyy-MM-dd}. This listing is retired, and its stored daily history runs from {span.First:yyyy-MM-dd} to {span.Last:yyyy-MM-dd}.";
        }
        if (start > span.Last)
            return $"No settled daily bar found for {listing.Symbol} from {start:yyyy-MM-dd} to {end:yyyy-MM-dd} — the latest settled close is {span.Last:yyyy-MM-dd}. Today's session settles shortly after market close; use a live quote or intraday price tool, where this server offers one, for current-session pricing.";
        if (end < span.First)
        {
            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
            return $"No price data found for {listing.Symbol} from {start:yyyy-MM-dd} to {end:yyyy-MM-dd} — stored daily history runs from {span.First:yyyy-MM-dd} to {span.Last:yyyy-MM-dd}.";
        }
        if (end.DayNumber - start.DayNumber > MaxSessionlessDays)
            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
        return $"No traded price data found for {listing.Symbol} from {start:yyyy-MM-dd} to {end:yyyy-MM-dd} (stored daily history runs {span.First:yyyy-MM-dd} to {span.Last:yyyy-MM-dd}; weekends and market holidays have no bars).";
    }

    // What a miss on a delisted company's own US ticker adds: whether any daily bar is stored for it. A server with a
    // retired-ticker source answers such a ticker itself, and any other retired ticker may be another security's.
    private async Task<string> DelistedStorageNote(string ticker)
    {
        if (_retiredTickers != null)
            return null;
        var (stock, readTicker, _) = await _commonStockRepository.ResolveByTickerForHistory(ticker);
        if (stock == null || UsEquityDirectory.MainLine(stock) is not { Active: false })
            return null;
        var hold = await GetHold();
        var bars = Released(Traded(new PricedListing(stock, readTicker, null)), hold);
        if (await bars.AnyAsync())
            return $" Daily price history is stored for the delisted US listing '{readTicker}'. Read it by its listing ID, {UsEquityDirectory.MainLine(stock).Id}.";
        return hold == null
            ? $" No daily price history is stored for the delisted US listing '{readTicker}'."
            : null;
    }

    // UsMiss is true only when no US issuer owns a bare ticker, the one miss a venue spelling may answer instead.
    private async Task<(PricedListing Listing, string Error, bool UsMiss)> ResolveTickerOrUsMiss(
        string ticker,
        bool includeRetired = false
    )
    {
        if (!ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
        {
            var resolved = await ResolvePricedSpelling(ticker);
            if (resolved.Stock == null && ticker != null && ticker.Contains('.'))
            {
                var dashed = await ResolvePricedSpelling(ticker.Replace('.', '-'));
                if (dashed.Stock != null)
                    resolved = dashed;
            }
            if (resolved.Stock != null)
                return (new PricedListing(resolved.Stock, resolved.PriceTicker, null), null, false);
            var usMiss = resolved.UsError == CommonStockRepositoryExtensions.NotFound(ticker);
            // A stored-bar reader takes the line a host names for a retired US ticker after a plain US miss, before a
            // provider suffix.
            var retired =
                includeRetired && usMiss
                    ? await _retiredTickers.AfterMiss(
                        _commonStockRepository,
                        ticker,
                        RetiredTickerRead.PriceHistory
                    )
                    : null;
            if (retired?.Refusal != null)
                return (null, retired.Refusal, false);
            if (retired?.Listing != null)
                return (
                    new PricedListing(
                        retired.Stock,
                        retired.Listing.Ticker,
                        null,
                        Retired: retired,
                        Line: retired.Days == null
                            ? null
                            : new NamedUsLine(retired.Stock, retired.Listing, retired.Days)
                    ),
                    null,
                    false
                );
            if (ticker == null || !ticker.Contains('.'))
                return (null, resolved.Error, usMiss);

            var suffixed = await _commonStockRepository.ResolveSuffixAfterUsMiss(
                ticker,
                resolved.UsError
            );
            return suffixed.Venue == null
                ? (null, resolved.Error, usMiss)
                : (
                    new PricedListing(suffixed.Stock, suffixed.Venue.Ticker, suffixed.Venue),
                    null,
                    false
                );
        }

        var (stock, venue, error) = includeRetired
            ? await _commonStockRepository.ResolveListingIncludingRetired(ticker)
            : await _commonStockRepository.ResolveListing(ticker);
        return venue == null
            ? (null, error, false)
            : (new PricedListing(stock, venue.Ticker, venue), null, false);
    }

    // The notice every answer about a withdrawn venue line opens with: the exchange that no longer lists it, its
    // delisting date when recorded, and its last stored session. Null for a line still listed.
    private async Task<string> DelistedNotice(PricedListing listing, DailyBarHold hold)
    {
        if (listing?.Retired != null)
            return listing.Retired.Note;
        if (listing?.Venue is not { Active: false } venue)
            return null;
        var lastSession = await Released(Traded(listing), hold)
            .OrderByDescending(p => p.Date)
            .Select(p => (DateOnly?)p.Date)
            .FirstOrDefaultAsync();
        var delisted = venue.DelistedOn is { } on
            ? $": it was delisted on {on:yyyy-MM-dd}, and"
            : ";";
        var stored = lastSession is { } last
            ? $"its last stored session is {last:yyyy-MM-dd}"
            : "it has no stored session";
        return $"_Note: {listing.Symbol} is no longer listed on {ExchangeName(venue)}{delisted} {stored}._";
    }

    // "London Stock Exchange (XLON)", or the bare code for a venue the market catalog does not know.
    private static string ExchangeName(EquityListing venue) =>
        EquityMarketCatalog.ByMarketIdentifierCode(venue.MarketIdentifierCode) is { } market
            ? $"{market.Name} ({venue.MarketIdentifierCode})"
            : venue.MarketIdentifierCode;

    private static string WithDelistedNotice(string output, string delistedNotice) =>
        delistedNotice == null
            ? output
            : $"{delistedNotice}{Environment.NewLine}{Environment.NewLine}{output}";

    // The sentence a current-listing reader adds when a MIC:TICKER it refused names a readable withdrawn line.
    private async Task<string> RetiredVenueRefusal(string ticker)
    {
        if (!ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
            return null;
        var (_, venue, _) = await _commonStockRepository.ResolveListingIncludingRetired(ticker);
        return venue is { Active: false }
            ? $"{EquityListingSymbol.Display(venue)} is no longer listed on {ExchangeName(venue)}; its stored daily history is available from GetStockPrices."
            : null;
    }

    // UsError is the issuer lookup's own error, null when a US issuer owns the spelling, so a suffix never
    // answers for a ticker a US issuer holds.
    private async Task<(
        EquityIssuer Stock,
        string PriceTicker,
        string Error,
        string UsError
    )> ResolvePricedSpelling(string lookupTicker)
    {
        var (stock, error) = await _commonStockRepository.ResolveByTicker(lookupTicker);
        if (stock == null)
            return (null, null, error, error);

        var priceTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, lookupTicker);
        return priceTicker == null
            ? (null, null, $"Stock '{lookupTicker}' not found.", null)
            : (stock, priceTicker, null, null);
    }

    // Strict argument parsing shared by the date-ranged price tools: a non-empty date must
    // be exactly yyyy-MM-dd (no silent fallback to the default window), and an inverted
    // range is a caller error rather than an empty-looking result.
    private static string ParseRangeStrict(
        string startDate,
        string endDate,
        DateOnly defaultStart,
        out DateOnly start,
        out DateOnly end
    )
    {
        start = defaultStart;
        end = DateOnly.FromDateTime(DateTime.UtcNow);

        if (!string.IsNullOrWhiteSpace(startDate))
        {
            if (!McpOutput.TryParseDate(startDate, out var parsedStart))
                return McpOutput.InvalidArgument("startDate", startDate, "yyyy-MM-dd");
            start = DateOnly.FromDateTime(parsedStart);
        }

        if (!string.IsNullOrWhiteSpace(endDate))
        {
            if (!McpOutput.TryParseDate(endDate, out var parsedEnd))
                return McpOutput.InvalidArgument("endDate", endDate, "yyyy-MM-dd");
            end = DateOnly.FromDateTime(parsedEnd);
        }

        if (start > end)
            return $"startDate ({start:yyyy-MM-dd}) is after endDate ({end:yyyy-MM-dd}) - swap the dates.";

        return null;
    }

    // Appended after tables that keep the NEWEST rows but render oldest-to-newest, where
    // the shared "Showing first N" wording would point at the wrong end of the table. At the
    // cap "raise maxResults" is impossible advice, so the note names the cap instead.
    // The window's daily rows are bounded by the date range, so they roll up in memory; the newest
    // maxResults bars are kept, oldest first.
    private static string RenderAggregated(
        PricedListing listing,
        List<EquityDailyStockPrice> daily,
        PriceBarInterval interval,
        DateOnly start,
        DateOnly end,
        int maxResults,
        string holdNote,
        AdjustedCloseBoundary adjustedCloses,
        List<PriceBarBreak> breaks,
        bool includeAllSegments
    )
    {
        var bars = PriceBarAggregation.Aggregate(
            daily,
            interval,
            start,
            end,
            DateOnly.FromDateTime(DateTime.UtcNow),
            adjustedCloses,
            breaks,
            includeAllSegments
        );
        if (bars.Count == 0)
            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
        if (bars.Count == 0)
            return $"No price data found for {listing.Symbol} in the specified date range.";

        var shown = bars.Skip(Math.Max(0, bars.Count - maxResults)).ToList();
        var hasAdjustment = shown.Any(bar => bar.AdjustedClose != bar.Close);
        var label = interval == PriceBarInterval.Weekly ? "Weekly" : "Monthly";
        var period = interval == PriceBarInterval.Weekly ? "Week of" : "Month";
        // The column appears only beside a bar that holds part of its period, so every other answer keeps its shape.
        var hasSegments = shown.Any(bar => bar.Segment != null);
        var segmentHeader = hasSegments ? " Sessions Covered |" : "";
        var segmentRule = hasSegments ? "------------------|" : "";
        var result = hasAdjustment
            ? StartTable(
                $"{label} prices for {ListingTitle(listing)}:",
                $"| Date | {period} | Open | High | Low | Close | Adj Close | Volume |"
                    + segmentHeader,
                "|------|------|------|------|-----|-------|-----------|--------|" + segmentRule
            )
            : StartTable(
                $"{label} prices for {ListingTitle(listing)}:",
                $"| Date | {period} | Open | High | Low | Close | Volume |" + segmentHeader,
                "|------|------|------|------|-----|-------|--------|" + segmentRule
            );
        result.AppendRows(
            shown,
            bar =>
            {
                var date = bar.Partial ? $"{bar.Date:yyyy-MM-dd}*" : $"{bar.Date:yyyy-MM-dd}";
                var periodLabel =
                    interval == PriceBarInterval.Weekly
                        ? $"{bar.PeriodStart:yyyy-MM-dd}"
                        : $"{bar.PeriodStart:yyyy-MM}";
                var prices =
                    $"{McpFormat.PriceOrDash(bar.Open)} | {McpFormat.Price(bar.High)} | {McpFormat.Price(bar.Low)} | {McpFormat.Price(bar.Close)}";
                var sessions = hasSegments ? $" {SessionsCovered(bar)} |" : "";
                return hasAdjustment
                    ? $"| {date} | {periodLabel} | {prices} | {McpFormat.PriceOrDash(bar.AdjustedClose)} | {McpFormat.WholeNumber(bar.Volume)} |{sessions}"
                    : $"| {date} | {periodLabel} | {prices} | {McpFormat.WholeNumber(bar.Volume)} |{sessions}";
            }
        );

        AppendNewestKeptTruncationNote(result, shown.Count, bars.Count);
        AppendCloseOutsideRangeNote(
            result,
            shown.Select(bar => (bar.Date, bar.High, bar.Low, bar.Close))
        );
        AppendWithheldOpenNote(
            result,
            shown.Where(bar => bar.Open == null).Select(bar => bar.Date),
            rolledUp: true
        );

        result.AppendLine();
        if (shown.Any(bar => bar.Partial))
            result.AppendLine(
                "_* Not a complete week or month: the date range covers only part of it, it is still trading, "
                    + (
                        hasSegments
                            ? "its last weekday has no price stored yet, or a break its Sessions Covered cell names divides it._"
                            : "or its last weekday has no price stored yet._"
                    )
            );
        if (hasSegments)
            result.AppendLine(
                "_Sessions Covered: "
                    + BreakMeanings(shown)
                    + "No bar combines the two sides. Open, High, Low, Close and Volume cover only the sessions listed. "
                    + (
                        includeAllSegments
                            ? "Each part of the week or month is its own bar: do not add their volumes or compare their prices._"
                            : "Only the latest part of the week or month is shown; call GetStockPrices with includeAllSegments true to list the earlier parts as bars of their own._"
                    )
            );
        result.AppendLine(
            "_Each bar rolls up the stored daily rows (first open, highest high, lowest low, last close and Adj Close, summed volume) and is dated by its last session. No bar combines sessions across a captured split that is not confirmed restated, but bars on opposite sides of such a split, or of a price discrepancy, can sit on different bases._"
        );
        if (shown.Any(bar => bar.AdjustedClose == null))
            result.AppendLine(UnusableAdjustedCloseNote(adjustedCloses));
        McpResultCapture.Record(
            new StockPriceHistoryCapture(
                CaptureListing(listing),
                interval,
                start,
                end,
                bars.Count,
                shown,
                holdNote,
                IncludesAllSegments: includeAllSegments
            )
        );
        return result.ToString();
    }

    // The first and last session of a bar that holds part of its period, its place there and the breaks beside it.
    private static string SessionsCovered(PriceBar bar)
    {
        if (bar.Segment is not { } segment)
            return "—";
        var breaks = new List<string>();
        if (segment.PrecedingBreak is { } preceding)
            breaks.Add($"from the {preceding.Date:yyyy-MM-dd} {BreakName(preceding.Kind)}");
        if (segment.FollowingBreak is { } following)
            breaks.Add($"before the {following.Date:yyyy-MM-dd} {BreakName(following.Kind)}");
        return $"{segment.FirstSession:yyyy-MM-dd} to {bar.Date:yyyy-MM-dd}, part {segment.Number} of {segment.Count}, {string.Join(", ", breaks)}";
    }

    private static string BreakName(PriceBarBreakKind kind) =>
        kind == PriceBarBreakKind.Split ? "split" : "price discrepancy";

    // What each kind of break in the shown rows means, so an answer never explains one it does not hold.
    private static string BreakMeanings(IReadOnlyCollection<PriceBar> shown)
    {
        var kinds = shown
            .Where(bar => bar.Segment != null)
            .SelectMany(bar => new[] { bar.Segment.PrecedingBreak, bar.Segment.FollowingBreak })
            .Select(item => item?.Kind)
            .ToHashSet();
        return (
                kinds.Contains(PriceBarBreakKind.Split)
                    ? "the stored prices and volumes before and after a split named there are not confirmed on one share basis. "
                    : ""
            )
            + (
                kinds.Contains(PriceBarBreakKind.PriceDiscrepancy)
                    ? "At a price discrepancy the stored prices change level in a way the closes as traded do not; no split is recorded for it, so do not read it as one or as a market move. "
                    : ""
            );
    }

    // High and Low are the traded extremes and Close is the exchange's published close, so a reader who takes the close
    // for a trade of the bar would call such a row an error.
    private static void AppendCloseOutsideRangeNote(
        StringBuilder result,
        IEnumerable<(DateOnly Date, decimal High, decimal Low, decimal Close)> bars
    )
    {
        var dates = bars.Where(bar => bar.Close > bar.High || bar.Close < bar.Low)
            .Select(bar => bar.Date)
            .ToList();
        if (dates.Count == 0)
            return;
        var named = NamedDates(dates);
        result.AppendLine();
        result.AppendLine(
            $"_Close lies outside High and Low on {named}: it is the published closing price, which a closing auction or closing quote can set just beyond the prices traded. High and Low are the traded prices._"
        );
    }

    // A dash alone reads as missing data, and a reader could fill it from the close.
    private static void AppendWithheldOpenNote(
        StringBuilder result,
        IEnumerable<DateOnly> withheld,
        bool rolledUp = false
    )
    {
        var dates = withheld.ToList();
        if (dates.Count == 0)
            return;
        result.AppendLine();
        result.AppendLine(
            $"_Open is withheld (—) on {NamedDates(dates)}: the opening price reported for {(rolledUp ? "the bar's first session" : "the session")} fell just outside its High and Low. High, Low, Close and Volume are as reported; do not use another price as the open._"
        );
    }

    // The newest few dates of a list that runs oldest first, and how many came before them.
    private static string NamedDates(IReadOnlyCollection<DateOnly> dates)
    {
        const int maxDates = 5;
        var newest = string.Join(
            ", ",
            dates.TakeLast(maxDates).Select(date => $"{date:yyyy-MM-dd}")
        );
        return dates.Count <= maxDates ? newest : $"{newest} and {dates.Count - maxDates} earlier";
    }

    private static void AppendNewestKeptTruncationNote(StringBuilder result, int shown, int total)
    {
        if (shown >= total)
            return;
        var advice =
            shown >= McpLimit.MaxResults
                ? $"maxResults is at its cap of {McpLimit.MaxResults}; narrow the date range to see older rows"
                : "raise maxResults or narrow the date range to see older rows";
        result.AppendLine();
        result.AppendLine(
            $"_Showing the newest {shown} of {total} records in the range - {advice}._"
        );
    }

    private async Task<(
        PricedListing Listing,
        List<EquityDailyStockPrice> Records,
        int RenderFrom,
        string HoldNote,
        AdjustedCloseBoundary AdjustedCloses,
        string Error
    )> LoadAscendingPriceWindow(string ticker, string startDate, string endDate, int warmupBars)
    {
        var (listing, stockError) = await ResolveTicker(ticker, includeRetired: true);
        if (stockError != null)
            return (
                null,
                null,
                0,
                null,
                default,
                McpToolExecutor.MarkTickerResolutionError(ticker, stockError)
            );

        var rangeError = ParseRangeStrict(
            startDate,
            endDate,
            McpToolExecutor.UtcMonthsAgo(6),
            out var start,
            out var end
        );
        if (rangeError != null)
            return (listing, null, 0, null, default, rangeError);

        var holdNote = ClampToRelease(await GetHold(), ref end);
        // Warm-up look-back: indicators with a lookback window are computed over extra
        // bars fetched BEFORE the requested start so the early in-range rows aren't
        // null-padded warm-up dashes; only rows from RenderFrom onward are rendered.
        var inRange = Traded(listing, start, end).OrderBy(p => p.Date);
        var before = Traded(listing)
            .Where(p => p.Date < start)
            .OrderByDescending(p => p.Date)
            .Take(warmupBars);
        // One state of the series for all three, as in ReadRange.
        var (records, warmup, adjustedCloses) = await _priceRepository.ReadInOneSnapshot(
            async token =>
            {
                var range = await inRange.ToListAsync(token);
                var earlier =
                    range.Count > 0 && warmupBars > 0
                        ? await before.ToListAsync(token)
                        : new List<EquityDailyStockPrice>();
                return (range, earlier, await AdjustedCloses(listing, token));
            }
        );

        if (records.Count == 0)
            AnswerOutcome.Mark(AnswerOutcome.NoData, listing.Symbol);
        if (records.Count == 0)
            return (
                listing,
                null,
                0,
                holdNote,
                default,
                WithHoldNote(
                    $"No price data found for {listing.Symbol} in the specified date range.",
                    holdNote
                )
            );

        warmup.Reverse();
        records.InsertRange(0, warmup);

        return (listing, records, warmup.Count, holdNote, adjustedCloses, null);
    }

    // The session withheld from the current caller, or null when every stored bar is released.
    private Task<DailyBarHold> GetHold() =>
        _release?.GetHold() ?? Task.FromResult<DailyBarHold>(null);

    private static IQueryable<EquityDailyStockPrice> Released(
        IQueryable<EquityDailyStockPrice> bars,
        DailyBarHold hold
    ) => hold == null ? bars : bars.Where(p => p.Date < hold.Session);

    // Ends a range before the withheld session and returns the note the caller is owed, or
    // null when the range never reached that session.
    private static string ClampToRelease(DailyBarHold hold, ref DateOnly end)
    {
        if (hold == null || end < hold.Session)
            return null;
        end = hold.Session.AddDays(-1);
        return hold.Note;
    }

    private static string WithHoldNote(string output, string holdNote) =>
        holdNote == null
            ? output
            : $"{output.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{holdNote}{Environment.NewLine}";

    // Thin forwarder to the shared helper so the load-bearing title/blank/header/separator
    // sequence lives in one documented place; kept as a named method so existing
    // reflection-based pins still resolve it.
    private static StringBuilder StartTable(string title, string columnsRow, string separatorRow) =>
        MarkdownTable.Start(title, columnsRow, separatorRow);

    // Renders the newest-first indicator table shared by the technical-indicator tools:
    // the load-bearing title/header/separator start, the newest-first row loop from
    // renderFrom (warm-up rows before it stay hidden), a truncation note when maxResults
    // cut the renderable rows, then an optional footnote.
    private static string RenderNewestFirst(
        string title,
        string columnsRow,
        string separatorRow,
        int count,
        int renderFrom,
        int maxResults,
        Func<int, string> formatRow,
        string footnote = null,
        string holdNote = null
    )
    {
        var result = StartTable(title, columnsRow, separatorRow);
        AppendNewestFirstRows(result, count, renderFrom, maxResults, formatRow);

        var available = count - renderFrom;
        var shown = Math.Min(available, maxResults);
        if (shown < available)
        {
            // These tables render newest-first, so name the kept end explicitly; and when
            // the shown count already sits AT the cap, "raise maxResults" is impossible
            // advice — the date range is this family's real continuation.
            var advice =
                shown >= McpLimit.MaxResults
                    ? $"maxResults is at its cap of {McpLimit.MaxResults}; narrow the date range to see older rows"
                    : "raise maxResults or narrow the date range to see older rows";
            result.AppendLine();
            result.AppendLine(
                $"_Showing the newest {shown} of {available} records in the range - {advice}._"
            );
        }

        if (footnote != null)
        {
            result.AppendLine();
            result.AppendLine(footnote);
        }

        return WithHoldNote(result.ToString(), holdNote);
    }

    private static void AppendNewestFirstRows(
        StringBuilder result,
        int count,
        int renderFrom,
        int maxResults,
        Func<int, string> formatRow
    )
    {
        var emitted = 0;
        for (var i = count - 1; i >= renderFrom && emitted < maxResults; i--)
        {
            result.AppendLine(formatRow(i));
            emitted++;
        }
    }

    // The close a day change is measured FROM, or null when there is none.
    //
    // "The second-newest stored row" is NOT that close. The end-of-day price lane crawls the
    // whole common-stock universe and can finish a session or more behind, so on any given day
    // a slice of the universe is missing its most recent bar and the row below it is two or
    // more sessions back. Differencing that states a multi-session move as the day's move —
    // the close is right, the percentage is inflated, and nothing says so. Thinly traded
    // symbols make it extreme: a row 25 sessions apart from its predecessor reported a
    // five-figure percentage as a day change.
    //
    // So the basis is chosen by DATE, never by position: only the row dated the trading day
    // immediately before the latest one qualifies. Otherwise there is no day change to state,
    // and an absent percentage is honest where a wrong one is not.
    private static decimal? DayChangeBasis(
        EquityDailyStockPrice latest,
        EquityDailyStockPrice previous,
        DateOnly? splitBoundaryDate
    ) =>
        IsPriorSession(latest, previous)
        && previous.Close > 0
        && (splitBoundaryDate == null || previous.Date >= splitBoundaryDate)
            ? previous.Close
            : null;

    // Whether the second-newest stored row is the session immediately before the newest one.
    // Shared with the caller so the "series skips a session" footnote and the decision to blank
    // the columns can never disagree.
    //
    // The test is "no NYSE session was skipped", NOT "the prior row is exactly the NYSE previous
    // session". Every date strictly between the previous NYSE session and the latest one is a
    // weekend or an NYSE holiday, so a bar there belongs to a security trading on some other
    // calendar — foreign ordinaries quoted here keep trading through Juneteenth, Good Friday and
    // Memorial Day, and 121-297 of them carry a bar on each. Demanding an exact match blanked a
    // correct one-session move for every one of them on the day after an NYSE holiday.
    private static bool IsPriorSession(
        EquityDailyStockPrice latest,
        EquityDailyStockPrice previous
    ) =>
        previous != null
        && previous.Date < latest.Date
        && previous.Date >= UsMarketCalendar.PreviousTradingDay(latest.Date);

    // The six rendered 52-week cells for one row, plus whether the range earned the
    // short-history star so the caller can emit the explaining footnote exactly once.
    private sealed record FiftyTwoWeekCells(
        string High,
        string Low,
        string OffHigh,
        string AboveLow,
        bool Starred,
        string HighDate,
        string LowDate
    )
    {
        public static readonly FiftyTwoWeekCells Empty = new("—", "—", "—", "—", false, "—", "—");
    }

    // Renders the trailing 52-week range cells from the window aggregate. The window is
    // anchored on the row's own session (cutoff = row date minus 365 days); a window whose
    // oldest bar starts more than BaselineSlackDays past the cutoff covers a shorter listed
    // history than a year, so its absolute values carry a star rather than being withheld.
    private static FiftyTwoWeekCells BuildFiftyTwoWeekCells(
        decimal close,
        decimal high,
        decimal low,
        DateOnly oldest,
        DateOnly cutoff,
        bool splitLimited,
        DateOnly highDate,
        DateOnly lowDate
    )
    {
        var starred = splitLimited || oldest > cutoff.AddDays(BaselineSlackDays);
        var star = starred ? "\\*" : "";
        // The row's own close must be positive too: a corrupt $0 bar would otherwise render
        // both distances as -100%, breaking the ≤0 / ≥0 sign contract the columns promise.
        return new FiftyTwoWeekCells(
            McpFormat.Price(high) + star,
            McpFormat.Price(low) + star,
            high > 0 && close > 0
                ? McpFormat.Invariant((close / high - 1m) * 100m, "+0.00;-0.00;0.00") + "%"
                : "—",
            low > 0 && close > 0
                ? McpFormat.Invariant((close / low - 1m) * 100m, "+0.00;-0.00;0.00") + "%"
                : "—",
            starred,
            highDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            lowDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        );
    }

    private sealed record LatestPriceSelection(
        PricedListing Listing,
        EquityDailyStockPrice Price,
        EquityDailyStockPrice Previous
    );

    // Comparable stops at any recorded split, for the day change; Range crosses the ones confirmed restated.
    private sealed record PriceYear(
        DateOnly Cutoff,
        ComparablePriceWindow Comparable,
        ComparablePriceWindow Range
    );

    private sealed record ClosingRange(
        decimal High,
        decimal Low,
        DateOnly Oldest,
        DateOnly HighDate,
        DateOnly LowDate
    )
    {
        // Each extreme is dated by the latest session attaining it, compared on the stored close, so a tie two
        // decimals cannot tell apart is not a tie. Null without a close.
        public static ClosingRange Of(IEnumerable<ListingClose> closes)
        {
            var newestFirst = closes.OrderByDescending(close => close.Date).ToList();
            if (newestFirst.Count == 0)
                return null;
            // MaxBy and MinBy keep the first of equals.
            var high = newestFirst.MaxBy(close => close.Close);
            var low = newestFirst.MinBy(close => close.Close);
            return new ClosingRange(
                high.Close,
                low.Close,
                newestFirst[^1].Date,
                high.Date,
                low.Date
            );
        }
    }

    // The exact series a price tool reads: a US filer's listed symbol, or one venue listing. AutoResolvedFrom
    // is the bare ticker a caller typed when it read the venue listing because no US listing carries it. Line is
    // the listing a caller named by its ID, whose bars keep to its own days.
    private sealed record PricedListing(
        EquityIssuer Stock,
        string PriceTicker,
        EquityListing Venue,
        string AutoResolvedFrom = null,
        RetiredTickerMatch Retired = null,
        NamedUsLine Line = null
    )
    {
        public string Symbol => Venue == null ? PriceTicker : EquityListingSymbol.Display(Venue);

        // The listing whose bars answer, or null when the ticker names no series.
        public Guid? SeriesId =>
            Venue?.Id
            ?? Line?.Listing.Id
            ?? Retired?.Listing.Id
            ?? EquityDailyStockPriceRepository.FindSeriesListingId(Stock, PriceTicker);

        public bool Holds(DateOnly day) => Line == null || Line.Days.Holds(day);

        // The issuer's splits, less those of another listing under this one's ticker.
        public IEnumerable<StockSplit> OwnSplits(IEnumerable<StockSplit> splits) =>
            Line == null ? splits : PriceSeriesSplitScope.OfLine(splits, Line.Listing, Line.Days);
    }

    // Listing is set when a bare ticker read its sole listing abroad; otherwise Error is the reply, RetiredNote
    // names a retired US listing that held the ticker, and Venues are the listings abroad that use it.
    private sealed record BareTickerResolution(
        PricedListing Listing,
        string Error,
        string RetiredNote,
        IReadOnlyList<BareTickerVenue> Venues,
        bool More
    );

    // Placeholder row for a ticker with no price to show (unknown symbol or no data),
    // keeping the em-dash columns identical across the per-ticker fallback branches.
    private const int MaxLatestPriceTickers = 25;

    private static string PlaceholderRow(string ticker, string status) =>
        $"| {ticker} | — | {status} | — | — | — | — | — | — | — | — | — |";

    // Leading "Date | Close" cells of every technical-indicator row.
    private static string DateAndCloseCells(EquityDailyStockPrice record) =>
        $"{record.Date:yyyy-MM-dd} | {McpFormat.Price(record.Close)}";
}
