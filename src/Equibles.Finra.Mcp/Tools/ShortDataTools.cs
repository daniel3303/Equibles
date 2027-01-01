using System.ComponentModel;
using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Contracts;
using Equibles.Finra.Mcp.Models;
using Equibles.Finra.Repositories;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Extensions;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Finra.Mcp.Tools;

[McpServerToolType]
public class ShortDataTools
{
    // FINRA reports days to cover capped at 999.99 — a stored 999.99 means "999.99 or
    // more", not a real reading. Rendered and ranked as a sentinel, never as a genuine
    // extreme value (an "F1" format would round it to a fictitious "1000.0").
    private const decimal FinraDaysToCoverCap = 999.99m;

    private readonly DailyShortVolumeRepository _shortVolumeRepository;
    private readonly ShortInterestRepository _shortInterestRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly ShortSqueezeScoreManager _shortSqueezeScoreManager;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly IMemoryCache _memoryCache;
    private readonly McpToolRunner _runner;

    // Injected as a sequence so the dependency stays genuinely optional: a deployment that
    // cannot estimate the pending settlement registers nothing and resolves an empty one.
    private readonly IShortInterestEstimateSource _estimateSource;

    // Optional: a deployment holding short-interest regimes outside the US reads a MIC:TICKER listing through it.
    private readonly IListingShortSource _listingSource;

    // Optional: a host that resolves a retired US ticker answers it from the line's own history, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // Optional: a host that knows which listings are exchange-traded products names them on the market-wide board.
    private readonly IListedProductNameSource _productNameSource;

    public ShortDataTools(
        DailyShortVolumeRepository shortVolumeRepository,
        ShortInterestRepository shortInterestRepository,
        EquityIssuerRepository commonStockRepository,
        ShortSqueezeScoreManager shortSqueezeScoreManager,
        StockSplitRepository stockSplitRepository,
        IMemoryCache memoryCache,
        IEnumerable<IShortInterestEstimateSource> estimateSources,
        ErrorManager errorManager,
        ILogger<ShortDataTools> logger,
        IListingShortSource listingSource = null,
        IRetiredTickerSource retiredTickers = null,
        IListedProductNameSource productNameSource = null
    )
    {
        _listingSource = listingSource;
        _retiredTickers = retiredTickers;
        _productNameSource = productNameSource;
        _shortVolumeRepository = shortVolumeRepository;
        _shortInterestRepository = shortInterestRepository;
        _commonStockRepository = commonStockRepository;
        _shortSqueezeScoreManager = shortSqueezeScoreManager;
        _stockSplitRepository = stockSplitRepository;
        _memoryCache = memoryCache;
        _estimateSource = estimateSources.FirstOrDefault();
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetShortVolume", Title = "Daily Short Sale Volume", ReadOnly = true)]
    [Description(
        "Get daily short sale volume history for a stock or ETF listing from FINRA's files: short, short-exempt and total volume, and short % per trading day. Volumes cover trades reported to FINRA facilities (off-exchange/TRF) only, NOT consolidated tape volume, and 40-50% short is the normal market-making baseline, so never quote it as a share of the stock's total volume. This is daily flow, not short interest: use GetShortInterest for positions, GetLargestShortVolume for a market-wide single-day ranking, GetShortSqueezeScores for squeeze candidates."
    )]
    public Task<string> GetShortVolume(
        [Description("Stock or ETF ticker (AAPL, VOO, GME), or a US listing's ID")] string ticker,
        [Description("First day, YYYY-MM-DD (default 3 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Trading days to return (default 90, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 90
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (stock, stockError) = await _commonStockRepository.ResolveByTicker(ticker);
                var retired =
                    stockError == null
                        ? null
                        : await _retiredTickers.AfterMiss(
                            _commonStockRepository,
                            ticker,
                            RetiredTickerRead.Listing
                        );
                if (stockError != null && retired?.Stock == null)
                {
                    var missError = retired?.Refusal ?? stockError;
                    McpToolExecutor.MarkTickerResolutionError(ticker, missError);
                    return WithListingPointer(ticker, missError);
                }
                stock = retired?.Stock ?? stock;
                var listedTicker =
                    retired?.ReadTicker ?? SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);

                var (start, end, rangeError) = ParseStrictDateRange(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcMonthsAgo(3)
                );
                if (rangeError != null)
                    return rangeError;

                // One exact line is read by its own id: its company can have listed the ticker again.
                var history =
                    retired == null
                        ? _shortVolumeRepository.GetHistoryByListing(stock, listedTicker)
                        : _shortVolumeRepository.GetHistoryByListingId(retired.Listing.Id);
                if (retired?.Days is { } days)
                    history = days.Own(history, row => row.Date);
                var query = history.Where(d => d.Date >= start && d.Date <= end);

                maxResults = McpLimit.Clamp(maxResults);

                var total = await query.CountAsync();
                var records = await query
                    .OrderByDescending(d => d.Date)
                    .Take(maxResults)
                    .ToListAsync();

                if (records.Count == 0)
                {
                    // Distinguish "nothing stored" and "range predates coverage" from a genuine
                    // per-stock gap — the full-universe FINRA daily files were only loaded from
                    // a fixed floor, so an older range would otherwise read as a false factual
                    // "this stock had no short volume" claim. A gap names the stored span, since
                    // a line delisted before the default window holds rows a wider range reads.
                    var storedDays = history.Select(d => (DateOnly?)d.Date);
                    var earliest = await storedDays.MinAsync();
                    var latest = await storedDays.MaxAsync();
                    if (earliest == null)
                        return retired.Lead(
                            $"No FINRA short volume history is stored for {listedTicker}."
                        );
                    if (end < earliest.Value)
                        return retired.Lead(
                            $"No short volume data for {listedTicker} before {earliest:yyyy-MM-dd} — coverage starts on {earliest:yyyy-MM-dd}. Adjust the date range."
                        );
                    return retired.Lead(
                        $"No short volume data found for {listedTicker} in the specified date range (stored history spans {earliest:yyyy-MM-dd} to {latest:yyyy-MM-dd}). Adjust the date range."
                    );
                }

                // Restate each day's volumes onto today's split basis so the series is
                // continuous across a split (a raw pre-split day would otherwise show a
                // phantom step against post-split days). The same-day Short % is a ratio of
                // two counts on the same date, so it is split-invariant and left as-is.
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                if (retired?.Days != null)
                    splits = PriceSeriesSplitScope.OfLine(splits, retired.Listing, retired.Days);
                var unresolvedBasis = records.Any(row =>
                    PriceSeriesSplitScope.HasUnresolvedBasis(splits, listedTicker, row.Date)
                );
                splits = unresolvedBasis
                    ? []
                    : ShareCountSplitScope.ForListedSeries(
                        splits,
                        UsEquityDirectory.MainLine(stock).Ticker,
                        listedTicker
                    );

                var table = MarkdownTable.Render(
                    records.OrderBy(r => r.Date).ToList(),
                    $"No short volume data found for {listedTicker} in the specified date range.",
                    $"Daily short volume for {listedTicker}{ListingName(stock, listedTicker)}:",
                    "_Volumes are trades reported to FINRA facilities (off-exchange/TRF) only — not consolidated tape volume; a 40-50% Short % is the normal baseline. Short Exempt = short sales exempt from Reg SHO price-test restrictions. "
                        + (
                            unresolvedBasis
                                ? "Share counts are as reported on each date; unresolved split attribution prevents comparison on one share basis._"
                                : "Share counts are restated onto today's split basis._"
                        ),
                    "| Date | Short Volume | Short Exempt | Total Volume | Short % |",
                    "|------|-------------|--------------|-------------|---------|",
                    r =>
                        RenderShortVolumeRow(
                            $"{r.Date:yyyy-MM-dd}",
                            r,
                            SplitAdjustment.ShareCountFactor(r.Date, splits)
                        )
                );

                return retired.Lead(
                    AppendNote(table, NewestKeptNote(records.Count, total, "trading days"))
                );
            },
            "GetShortVolume",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    [McpServerTool(Name = "GetShortInterest", Title = "Short Interest History", ReadOnly = true)]
    [Description(
        "Get bi-monthly short interest history for a stock or ETF listing. A US ticker reads FINRA: per settlement date, the short position, change from the previous settlement, average daily volume and days to cover; share counts are on today's split basis, days to cover as reported (capped at 999.99). A foreign company's US over-the-counter line (NSRGY or OTCM:NSRGY) reads FINRA too, in units of that US line as reported, not split-restated. MIC:TICKER outside the US reads the regimes covered for that listing, each in its own section, never added together, and says so where none is. High days to cover (>5) suggests a potential short squeeze; for % of shares outstanding and a squeeze ranking use GetShortSqueezeScores, for the market-wide latest settlement GetShortInterestSnapshot. For US primary operating-company stocks only, a model estimate of the settlement FINRA has not published yet may follow BELOW the table; never present it as a FINRA figure."
    )]
    public Task<string> GetShortInterest(
        [Description(
            "Stock or ETF ticker (AAPL, VOO, GME), MIC:TICKER for a non-US listing (XTSE:RY), or a US listing's ID"
        )]
            string ticker,
        [Description("First day, YYYY-MM-DD (default 1 year ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Settlements to return (default 24, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 24,
        [Description(
            "Settlements to skip, newest first; pass the offset the previous answer states to read older ones"
        )]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                maxResults = McpLimit.Clamp(maxResults);
                offset = McpLimit.ClampOffset(offset);

                // A listing outside the US has no FINRA short interest: MIC:TICKER, or a provider suffix after a plain
                // US miss, reads the regimes the host covers for that listing.
                if (ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
                {
                    var (issuer, venue, venueError) = await _commonStockRepository.ResolveListing(
                        ticker
                    );
                    if (venue == null)
                    {
                        // The miss is this call's final answer, so its outcome is marked here.
                        return McpToolExecutor.MarkTickerResolutionError(ticker, venueError);
                    }
                    return await ReadListing(issuer, venue, maxResults, offset, startDate, endDate);
                }

                var (stock, stockError) = await _commonStockRepository.ResolveByTicker(ticker);
                // After a plain US miss the retired US line is tried before a provider suffix, as prices are.
                var retired =
                    stockError == null
                        ? null
                        : await _retiredTickers.AfterMiss(
                            _commonStockRepository,
                            ticker,
                            RetiredTickerRead.Listing
                        );
                if (stockError != null && retired?.Stock == null)
                {
                    if (retired?.Refusal != null)
                        return McpToolExecutor.MarkTickerResolutionError(ticker, retired.Refusal);
                    var suffixed = await _commonStockRepository.ResolveSuffixAfterUsMiss(
                        ticker,
                        stockError
                    );
                    return suffixed.Venue == null
                        ? McpToolExecutor.MarkTickerResolutionError(ticker, stockError)
                        : await ReadListing(
                            suffixed.Stock,
                            suffixed.Venue,
                            maxResults,
                            offset,
                            startDate,
                            endDate
                        );
                }
                stock = retired?.Stock ?? stock;
                var listedTicker =
                    retired?.ReadTicker ?? SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);

                var (start, end, rangeError) = ParseStrictDateRange(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcYearsAgo(1)
                );
                if (rangeError != null)
                    return rangeError;

                // One exact line is read by its own id: its company can have listed the ticker again.
                var history =
                    retired == null
                        ? _shortInterestRepository.GetHistoryByListing(stock, listedTicker)
                        : _shortInterestRepository.GetHistoryByListingId(retired.Listing.Id);
                if (retired?.Days is { } days)
                    history = days.Own(history, row => row.SettlementDate);
                var query = history.Where(s =>
                    s.SettlementDate >= start && s.SettlementDate <= end
                );

                var total = await query.CountAsync();

                var display = await query
                    .OrderByDescending(s => s.SettlementDate)
                    .Skip(offset)
                    .Take(maxResults)
                    .ToListAsync();
                if (display.Count == 0 && offset > 0)
                    return retired.Lead(
                        $"No results at offset {offset} - only {total} settlements in the range for {listedTicker}; lower offset."
                    );
                var calculationRows = display.ToList();
                if (display.Count > 0)
                {
                    var oldestDisplayed = display.Min(record => record.SettlementDate);
                    var predecessor = await history
                        .Where(record => record.SettlementDate < oldestDisplayed)
                        .OrderByDescending(record => record.SettlementDate)
                        .FirstOrDefaultAsync();
                    if (predecessor != null)
                        calculationRows.Add(predecessor);
                }
                display = display.OrderBy(record => record.SettlementDate).ToList();

                // Restate each settlement's share counts (short position, change, average
                // daily volume) onto today's split basis so the series is continuous across a
                // split. Days to cover is a same-settlement ratio (position ÷ ADV) and is left
                // as reported — restating the numerator and denominator by the same factor
                // leaves it unchanged anyway.
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                if (retired?.Days != null)
                    splits = PriceSeriesSplitScope.OfLine(splits, retired.Listing, retired.Days);
                if (
                    calculationRows.Any(row =>
                        PriceSeriesSplitScope.HasUnresolvedBasis(
                            splits,
                            listedTicker,
                            row.SettlementDate
                        )
                    )
                )
                    return retired.Lead(
                        $"Split-adjusted short interest for {listedTicker} is unavailable for this range because historical split attribution is unresolved. Original FINRA observations are retained."
                    );
                splits = ShareCountSplitScope.ForListedSeries(
                    splits,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    listedTicker
                );

                // FINRA's raw change is (current − previous) where the previous position is on
                // the PREVIOUS settlement's split basis, so scaling it by the current factor
                // renders a cross-basis number at the settlement straddling a split. Whenever
                // the predecessor settlement is on file (and FINRA's change really references
                // it), display the difference of the two restated positions instead, so the
                // Change column reconciles row-to-row across a split boundary.
                var ascAll = calculationRows.OrderBy(r => r.SettlementDate).ToList();
                var changeById = new Dictionary<Guid, long>(ascAll.Count);
                for (var i = 0; i < ascAll.Count; i++)
                {
                    var cur = ascAll[i];
                    var factor = SplitAdjustment.ShareCountFactor(cur.SettlementDate, splits);
                    var prev = i > 0 ? ascAll[i - 1] : null;
                    changeById[cur.Id] =
                        prev != null && prev.CurrentShortPosition == cur.PreviousShortPosition
                            ? SplitAdjustment.AdjustShareCount(cur.CurrentShortPosition, factor)
                                - SplitAdjustment.AdjustShareCount(
                                    prev.CurrentShortPosition,
                                    SplitAdjustment.ShareCountFactor(prev.SettlementDate, splits)
                                )
                            : SplitAdjustment.AdjustShareCount(cur.ChangeInShortPosition, factor);
                }

                var table = MarkdownTable.Render(
                    display,
                    $"No short interest data found for {listedTicker} in the specified date range.",
                    $"Short interest for {listedTicker}{ListingName(stock, listedTicker)}:",
                    "_Share counts are restated onto today's split basis so the series is continuous across splits; Days to Cover is as reported by FINRA (capped at 999.99)._",
                    "| Settlement Date | Short Position | Change | Avg Daily Volume | Days to Cover |",
                    "|----------------|---------------|--------|-----------------|---------------|",
                    r =>
                        RenderShortInterestRow(
                            $"{r.SettlementDate:yyyy-MM-dd}",
                            r,
                            SplitAdjustment.ShareCountFactor(r.SettlementDate, splits),
                            changeById[r.Id]
                        )
                );

                var answer = AppendNote(
                    table,
                    offset == 0
                        ? NewestKeptNote(display.Count, total, "settlements")
                        : McpOutput.PagedTruncationNote(display.Count, total, offset)
                );
                // Only a listing FINRA reports nothing for at all: a date range that holds no settlement of a listing with
                // history must not read as short interest reported only abroad.
                if (total == 0 && _listingSource != null && !await history.AnyAsync())
                {
                    // A company listed outside the US too may have its short interest reported only there: point to those
                    // listings, from the listing registry.
                    var elsewhere = await _listingSource.ListingsElsewhere(stock);
                    if (!string.IsNullOrWhiteSpace(elsewhere))
                        answer = $"{answer.TrimEnd('\n')} {elsewhere}";
                }
                // The estimate answers where short interest stands now: only the first page of a window reaching today,
                // and never for a retired ticker, which no estimate covers.
                if (retired != null || offset > 0 || !WindowReachesPresent(end))
                    return retired.Lead(answer);
                if (SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker))
                    return answer;

                var estimate =
                    _estimateSource == null ? null : await _estimateSource.Describe(stock);
                return AppendEstimate(answer, estimate);
            },
            "GetShortInterest",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // A US-only read asked for a listing outside the US names the read that covers it, where the host covers any.
    private string WithListingPointer(string ticker, string error) =>
        _listingSource != null && EquityListingSymbol.TryParse(ticker, out _, out _)
            ? $"{error} For a listing outside the US, GetShortInterest reads the short interest its regulators publish."
            : error;

    // A listing outside the US reaches the host's source with the checked arguments; without one, only US listings are
    // covered, which is said plainly rather than answered with an empty table that would read as no short interest.
    private async Task<string> ReadListing(
        EquityIssuer issuer,
        EquityListing listing,
        int maxResults,
        int offset,
        string startDate,
        string endDate
    )
    {
        var symbol = EquityListingSymbol.Display(listing);
        if (_listingSource == null)
            return $"No short-interest regime is covered for {symbol} ({issuer.Name}), so nothing here says how much of it is "
                + "sold short. Short interest covers US listings (FINRA).";
        var (start, end, rangeError) = ParseStrictDateRange(
            startDate,
            endDate,
            McpToolExecutor.UtcYearsAgo(1)
        );
        if (rangeError != null)
            return rangeError;
        return await _listingSource.Read(
            new ListingShortQuery(issuer, listing, symbol, maxResults, offset, start, end)
        );
    }

    private static string ListingName(EquityIssuer stock, string listedTicker) =>
        !SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker)
            ? $" ({stock.Name})"
            : string.Empty;

    [McpServerTool(
        Name = "GetShortInterestSnapshot",
        Title = "Market-Wide Short Interest Snapshot",
        ReadOnly = true
    )]
    [Description(
        "Market-wide snapshot of the latest FINRA bi-monthly short interest settlement, one row per listed security, highest days to cover first by default. FINRA caps days to cover at 999.99: capped rows are a sentinel, almost always illiquid names, and rank after real readings; minAvgDailyVolume (e.g. 100000) drops them. Raw snapshot: for squeeze candidates use GetShortSqueezeScores, for one stock or ETF's history GetShortInterest, for daily short-sale flow GetShortVolume or GetLargestShortVolume."
    )]
    public Task<string> GetShortInterestSnapshot(
        [Description("Minimum days to cover (default 0)")] decimal minDaysToCover = 0,
        [Description("Rows to return (default 50, max 500)")] int maxResults = 50,
        [Description(
            "Rows to skip, for paging (max 100000, then narrow the filters). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 500)"
        )]
            int offset = 0,
        [Description(
            "Minimum average daily volume in shares, e.g. 100000 to drop illiquid names whose tiny volume inflates days to cover (default 0, no floor)"
        )]
            long minAvgDailyVolume = 0,
        [Description(
            "daysToCover (default; rows at the 999.99 cap last), shortPosition, or change (largest increase in short position first)"
        )]
            string sortBy = "daysToCover"
    )
    {
        return _runner.Execute(
            async () =>
            {
                var latestDate = await _shortInterestRepository
                    .GetLatestSettlementDate()
                    .FirstOrDefaultAsync();
                if (latestDate == default)
                    return "No short interest data available.";

                var query = _shortInterestRepository
                    .GetUsBySettlementDate(latestDate)
                    .Include(s => s.Listing.Security.Issuer.Presentation.Listing)
                    .Include(s => s.Listing.Security.Issuer.Presentation.PreviousListing)
                    .Where(s => s.DaysToCover != null)
                    .Where(s => s.AverageDailyVolume != null && s.AverageDailyVolume > 0);

                if (minDaysToCover > 0)
                {
                    query = query.Where(s => s.DaysToCover >= minDaysToCover);
                }

                var sortKey = string.IsNullOrWhiteSpace(sortBy) ? "daysToCover" : sortBy.Trim();
                if (
                    !sortKey.Equals("daysToCover", StringComparison.OrdinalIgnoreCase)
                    && !sortKey.Equals("shortPosition", StringComparison.OrdinalIgnoreCase)
                    && !sortKey.Equals("change", StringComparison.OrdinalIgnoreCase)
                )
                {
                    return McpOutput.InvalidArgument(
                        "sortBy",
                        sortBy,
                        "daysToCover, shortPosition, change"
                    );
                }

                offset = McpLimit.ClampOffset(offset);
                var rawRecords = await query.ToListAsync();
                var validListings = await _commonStockRepository.GetUniqueActiveListingKeys();
                rawRecords = rawRecords
                    .Where(row =>
                        validListings.Contains(
                            new ListedSecurityKey(
                                row.Listing.Security.EquityIssuerId,
                                row.ListedTicker
                            )
                        )
                    )
                    .ToList();
                var stockIds = rawRecords
                    .Select(row => row.Listing.Security.EquityIssuerId)
                    .Distinct()
                    .ToList();
                var splitsByIssuer = new IssuerSplitIndex(
                    await _stockSplitRepository
                        .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
                        .Where(split => stockIds.Contains(split.EquityIssuerId))
                        .ToListAsync()
                );
                var previousDate = await _shortInterestRepository
                    .GetAllSettlementDates()
                    .Where(day => day < latestDate)
                    .OrderByDescending(day => day)
                    .FirstOrDefaultAsync();
                // Materialized once so the sort, count and page never re-run the restatement.
                var adjusted = rawRecords
                    .Where(row =>
                        !PriceSeriesSplitScope.HasUnresolvedBasis(
                            splitsByIssuer.For(row.Listing.Security.EquityIssuerId),
                            row.ListedTicker,
                            previousDate
                        )
                    )
                    .Select(row =>
                    {
                        var listedTicker = row.ListedTicker;
                        var scoped = ShareCountSplitScope.ForListedSeries(
                            splitsByIssuer.For(row.Listing.Security.EquityIssuerId),
                            UsEquityDirectory.MainLine(row.Listing.Security.Issuer).Ticker,
                            listedTicker
                        );
                        var factor = SplitAdjustment.ShareCountFactor(latestDate, scoped);
                        var previousFactor = SplitAdjustment.ShareCountFactor(previousDate, scoped);
                        var position = SplitAdjustment.AdjustShareCount(
                            row.CurrentShortPosition,
                            factor
                        );
                        var previous = SplitAdjustment.AdjustShareCount(
                            row.PreviousShortPosition,
                            previousFactor
                        );
                        return new
                        {
                            Row = row,
                            ListedTicker = listedTicker,
                            Factor = factor,
                            Position = position,
                            Change = position - previous,
                        };
                    })
                    .Where(row =>
                        minAvgDailyVolume <= 0
                        || SplitAdjustment.AdjustShareCount(
                            row.Row.AverageDailyVolume.Value,
                            row.Factor
                        ) >= minAvgDailyVolume
                    )
                    .ToList();
                var ranked = (
                    sortKey.Equals("shortPosition", StringComparison.OrdinalIgnoreCase)
                        ? adjusted
                            .OrderByDescending(row => row.Position)
                            .ThenBy(row => row.ListedTicker)
                    : sortKey.Equals("change", StringComparison.OrdinalIgnoreCase)
                        ? adjusted
                            .OrderByDescending(row => row.Change)
                            .ThenByDescending(row => row.Position)
                            .ThenBy(row => row.ListedTicker)
                    : adjusted
                        .OrderBy(row => row.Row.DaysToCover >= FinraDaysToCoverCap ? 1 : 0)
                        .ThenByDescending(row => row.Row.DaysToCover)
                        .ThenByDescending(row => row.Position)
                        .ThenBy(row => row.ListedTicker)
                ).ToList();
                var total = ranked.Count;
                var records = ranked.Skip(offset).Take(McpLimit.Clamp(maxResults)).ToList();
                if (records.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {total} rows match; lower offset.";

                var volumeClause =
                    minAvgDailyVolume > 0
                        ? $" and average daily volume >= {McpFormat.WholeNumber(minAvgDailyVolume)}"
                        : "";
                var table = MarkdownTable.Render(
                    records,
                    $"No short interest data found for settlement date {latestDate:yyyy-MM-dd} with days to cover >= {minDaysToCover.ToString(CultureInfo.InvariantCulture)}{volumeClause}.",
                    $"Short interest snapshot — settlement date {latestDate:yyyy-MM-dd} (sorted by {sortKey}, descending):",
                    "_FINRA caps Days to Cover at 999.99 — \">=999.99 (FINRA cap)\" rows are that sentinel (true value unknown, typically illiquid names) and rank after real readings in the default sort._",
                    "| Ticker | Short Position | Change | Avg Daily Volume | Days to Cover |",
                    "|--------|---------------|--------|-----------------|---------------|",
                    r => RenderShortInterestRow(r.ListedTicker, r.Row, r.Factor, r.Change)
                );

                return AppendNote(
                    table,
                    McpOutput.PagedTruncationNote(records.Count, total, offset)
                );
            },
            "GetShortInterestSnapshot",
            $"minDaysToCover: {minDaysToCover}, minAvgDailyVolume: {minAvgDailyVolume}, sortBy: {sortBy}, offset: {offset}"
        );
    }

    [McpServerTool(
        Name = "GetLargestShortVolume",
        Title = "Largest Short Volume by Day",
        ReadOnly = true
    )]
    [Description(
        "Get the stocks and ETFs with the largest daily short sale volume on one trading day (default latest), from FINRA's files, largest first. Short % is the share of that day's FINRA-facility (off-exchange/TRF) volume sold short (40-50% is a normal market-making baseline), NOT short interest: use GetShortInterest or GetShortInterestSnapshot for open positions, GetShortSqueezeScores for squeeze candidates, GetShortVolume for one security's daily history. sortBy=shortPercent with a minTotalVolume floor ranks by short intensity instead of size."
    )]
    public Task<string> GetLargestShortVolume(
        [Description("Trading day, YYYY-MM-DD (default latest)")] string date = null,
        [Description("Minimum short volume in shares (default 0)")] long minShortVolume = 0,
        [Description("Rows to return (default 50, max 500)")] int maxResults = 50,
        [Description(
            "Rows to skip, for paging (max 100000, then narrow the filters). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 500)"
        )]
            int offset = 0,
        [Description(
            "shortVolume (default) or shortPercent; with shortPercent set minTotalVolume, or illiquid names dominate"
        )]
            string sortBy = "shortVolume",
        [Description("Minimum total FINRA-reported volume in shares (default 0, no floor)")]
            long minTotalVolume = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var latestDate = await _shortVolumeRepository.GetLatestDate().FirstOrDefaultAsync();
                if (latestDate == default)
                    return "No short volume data available.";

                var tradingDay = latestDate;
                if (!string.IsNullOrWhiteSpace(date))
                {
                    if (!McpOutput.TryParseDate(date, out var parsedDay))
                        return McpOutput.InvalidArgument("date", date, "yyyy-MM-dd");
                    tradingDay = DateOnly.FromDateTime(parsedDay);
                }

                var query = _shortVolumeRepository
                    .GetByDate(tradingDay)
                    .Include(d => d.Listing.Security.Issuer.Presentation.Listing)
                    .Include(d => d.Listing.Security.Issuer.Presentation.PreviousListing)
                    .Where(d => d.TotalVolume > 0);

                var sortKey = string.IsNullOrWhiteSpace(sortBy) ? "shortVolume" : sortBy.Trim();
                if (
                    !sortKey.Equals("shortVolume", StringComparison.OrdinalIgnoreCase)
                    && !sortKey.Equals("shortPercent", StringComparison.OrdinalIgnoreCase)
                )
                {
                    return McpOutput.InvalidArgument("sortBy", sortBy, "shortVolume, shortPercent");
                }

                offset = McpLimit.ClampOffset(offset);
                var rawRecords = await query.ToListAsync();
                var validListings = await _commonStockRepository.GetUniqueActiveListingKeys();
                rawRecords = rawRecords
                    .Where(row =>
                        validListings.Contains(
                            new ListedSecurityKey(
                                row.Listing.Security.EquityIssuerId,
                                row.ListedTicker
                            )
                        )
                    )
                    .ToList();
                var stockIds = rawRecords
                    .Select(row => row.Listing.Security.EquityIssuerId)
                    .Distinct()
                    .ToList();
                var splitsByIssuer = new IssuerSplitIndex(
                    await _stockSplitRepository
                        .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
                        .Where(split => stockIds.Contains(split.EquityIssuerId))
                        .ToListAsync()
                );
                // Materialized once so the sort, count and page never re-run the restatement.
                var adjusted = rawRecords
                    .Where(row =>
                        !PriceSeriesSplitScope.HasUnresolvedBasis(
                            splitsByIssuer.For(row.Listing.Security.EquityIssuerId),
                            row.ListedTicker,
                            row.Date
                        )
                    )
                    .Select(row =>
                    {
                        var listedTicker = row.ListedTicker;
                        var scoped = ShareCountSplitScope.ForListedSeries(
                            splitsByIssuer.For(row.Listing.Security.EquityIssuerId),
                            UsEquityDirectory.MainLine(row.Listing.Security.Issuer).Ticker,
                            listedTicker
                        );
                        var factor = SplitAdjustment.ShareCountFactor(row.Date, scoped);
                        return new
                        {
                            Row = row,
                            ListedTicker = listedTicker,
                            Factor = factor,
                            ShortVolume = SplitAdjustment.AdjustShareCount(row.ShortVolume, factor),
                            TotalVolume = SplitAdjustment.AdjustShareCount(row.TotalVolume, factor),
                        };
                    })
                    .Where(row =>
                        row.ShortVolume >= minShortVolume && row.TotalVolume >= minTotalVolume
                    )
                    .ToList();
                var ranked = (
                    sortKey.Equals("shortPercent", StringComparison.OrdinalIgnoreCase)
                        ? adjusted
                            .OrderByDescending(row => row.Row.ShortVolume / row.Row.TotalVolume)
                            .ThenByDescending(row => row.ShortVolume)
                            .ThenBy(row => row.ListedTicker)
                        : adjusted
                            .OrderByDescending(row => row.ShortVolume)
                            .ThenBy(row => row.ListedTicker)
                ).ToList();
                var total = ranked.Count;
                var records = ranked.Skip(offset).Take(McpLimit.Clamp(maxResults)).ToList();
                if (records.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {total} rows match; lower offset.";

                IReadOnlyDictionary<Guid, string> productNames = null;
                var referenceIds = records
                    .Where(r => r.Row.Listing.IsReferenceListed)
                    .Select(r => r.Row.EquityListingId)
                    .Distinct()
                    .ToList();
                if (referenceIds.Count > 0 && _productNameSource != null)
                    productNames = await _productNameSource.ResolveExchangeTraded(referenceIds);

                var totalVolumeClause =
                    minTotalVolume > 0
                        ? $" and total volume >= {McpFormat.WholeNumber(minTotalVolume)}"
                        : "";
                var table = MarkdownTable.Render(
                    records,
                    $"No short volume data found for trading day {tradingDay:yyyy-MM-dd} with short volume >= {McpFormat.WholeNumber(minShortVolume)}{totalVolumeClause}.",
                    $"Largest short volume — trading day {tradingDay:yyyy-MM-dd} (sorted by {sortKey}, descending):",
                    "_Volumes are trades reported to FINRA facilities (off-exchange/TRF) only — not consolidated tape volume; a 40-50% Short % is the normal baseline. Short Exempt = short sales exempt from Reg SHO price-test restrictions._",
                    "| Ticker | Company | Short Volume | Short Exempt | Total Volume | Short % |",
                    "|--------|---------|-------------|--------------|-------------|---------|",
                    // The lead "cell" carries both the ticker and company columns — the shared
                    // renderer splices it in front of the volume cells verbatim.
                    r =>
                        RenderShortVolumeRow(
                            $"{r.ListedTicker} | {ListingCompany(r.Row.Listing, r.ListedTicker, productNames)}",
                            r.Row,
                            r.Factor
                        )
                );

                return AppendNote(
                    table,
                    McpOutput.PagedTruncationNote(records.Count, total, offset)
                );
            },
            "GetLargestShortVolume",
            $"date: {date}, sortBy: {sortBy}, minTotalVolume: {minTotalVolume}, offset: {offset}"
        );
    }

    // Render with InvariantCulture so the MCP markdown does not fork the separators by host
    // locale (e.g. de-DE would render 5.000.000 / 62,5%). `shareFactor` restates the volume
    // counts onto today's split basis (1 = no adjustment, the single-date snapshot tools).
    private static string RenderShortVolumeRow(
        string leadCell,
        DailyShortVolume r,
        decimal shareFactor = 1m
    )
    {
        // Short % is computed from raw counts — it is a same-day ratio and split-invariant,
        // so the factor cancels; adjusting only the displayed absolute volumes.
        var shortPct = r.TotalVolume > 0 ? (double)(r.ShortVolume / r.TotalVolume) * 100 : 0;
        var shortVolume = SplitAdjustment.AdjustShareCount(r.ShortVolume, shareFactor);
        var exemptVolume = SplitAdjustment.AdjustShareCount(r.ShortExemptVolume, shareFactor);
        var totalVolume = SplitAdjustment.AdjustShareCount(r.TotalVolume, shareFactor);
        return $"| {leadCell} | {McpFormat.WholeNumber(shortVolume)} | {McpFormat.WholeNumber(exemptVolume)} | {McpFormat.WholeNumber(totalVolume)} | {McpFormat.Invariant(shortPct, "F1")}% |";
    }

    // A reference line's issuer can be the trust of many funds, so only the product's own name stands for it.
    private static string ListingCompany(
        EquityListing listing,
        string listedTicker,
        IReadOnlyDictionary<Guid, string> productNames
    )
    {
        if (listing.IsReferenceListed)
        {
            var productName = productNames?.GetValueOrDefault(listing.Id);
            return string.IsNullOrWhiteSpace(productName)
                ? "-"
                : MarkdownTable.EscapeCell(productName);
        }
        return listing.Id == UsEquityDirectory.MainLine(listing.Security.Issuer)?.Id
            ? listing.Security.Issuer.Name
            : "-";
    }

    // Render with InvariantCulture so the MCP markdown does not fork the separators by host
    // locale (e.g. de-DE would render 1.234.567 / 12,3). `shareFactor` restates the share
    // counts onto today's split basis (1 = no adjustment, the single-date snapshot tools).
    // `changeOverride` replaces the default factor-scaled raw change with a value already
    // computed on a consistent basis (see GetShortInterest's split-boundary reconciliation).
    private static string RenderShortInterestRow(
        string leadCell,
        ShortInterest r,
        decimal shareFactor = 1m,
        long? changeOverride = null
    )
    {
        var row = ShortInterestCells(r, shareFactor, changeOverride);
        return $"| {leadCell} | {row.PositionText} | {row.ChangeText} | {row.AverageDailyVolumeText} | {row.DaysToCoverText} |";
    }

    private static ShortInterestRow ShortInterestCells(
        ShortInterest r,
        decimal shareFactor = 1m,
        long? changeOverride = null
    )
    {
        var position = SplitAdjustment.AdjustShareCount(r.CurrentShortPosition, shareFactor);
        var change =
            changeOverride
            ?? SplitAdjustment.AdjustShareCount(r.ChangeInShortPosition, shareFactor);
        // Average daily volume is a share count as-of the settlement; restate it too so the
        // row stays self-consistent (position ÷ ADV still reconciles to Days to Cover).
        var adv = r.AverageDailyVolume.HasValue
            ? SplitAdjustment.AdjustShareCount(r.AverageDailyVolume.Value, shareFactor)
            : (long?)null;
        // Days to cover is a same-settlement ratio — left as reported (split-invariant).
        // FINRA stores 999.99 as a cap sentinel meaning "999.99 or more"; render it
        // distinctly so an "F1" round-up never presents a fictitious "1000.0" as real data.
        var dtcStr =
            r.DaysToCover >= FinraDaysToCoverCap
                ? ">=999.99 (FINRA cap)"
                : McpFormat.OrDash(r.DaysToCover, "F1");
        return new ShortInterestRow(
            r.SettlementDate,
            position,
            McpFormat.WholeNumber(position),
            change,
            FormatSignedChange(change),
            adv,
            McpFormat.OrDash(adv, "N0"),
            r.DaysToCover,
            dtcStr
        );
    }

    // Squeeze-score days-to-cover: the manager already nulls FINRA's zero-volume 999.99
    // placeholder at build time, so any remaining at-or-above-cap value is a genuine
    // "999.99 or more" floor — spell it as the history rows do instead of letting an
    // "0.0" format round it to a fictitious "1000.0".
    private static string FormatSqueezeDaysToCover(decimal? daysToCover) =>
        daysToCover == null ? "-"
        : daysToCover >= FinraDaysToCoverCap ? ">=999.99 (FINRA cap)"
        : daysToCover.Value.ToString("0.0", CultureInfo.InvariantCulture);

    // Strict replacement for McpToolExecutor.ParseDateRange: a supplied date must be ISO
    // yyyy-MM-dd (no silent fallback onto the default window) and the range must not be
    // inverted — a caller typo must never silently answer for a window it did not ask about,
    // and an inverted range must never masquerade as a factual "no data" claim.
    private static (DateOnly Start, DateOnly End, string Error) ParseStrictDateRange(
        string startDate,
        string endDate,
        DateOnly defaultStart
    )
    {
        var start = defaultStart;
        if (!string.IsNullOrWhiteSpace(startDate))
        {
            if (!McpOutput.TryParseDate(startDate, out var parsedStart))
                return (
                    default,
                    default,
                    McpOutput.InvalidArgument("startDate", startDate, "yyyy-MM-dd")
                );
            start = DateOnly.FromDateTime(parsedStart);
        }

        var end = DateOnly.FromDateTime(DateTime.UtcNow);
        if (!string.IsNullOrWhiteSpace(endDate))
        {
            if (!McpOutput.TryParseDate(endDate, out var parsedEnd))
                return (
                    default,
                    default,
                    McpOutput.InvalidArgument("endDate", endDate, "yyyy-MM-dd")
                );
            end = DateOnly.FromDateTime(parsedEnd);
        }

        if (start > end)
            return (
                default,
                default,
                $"startDate {start:yyyy-MM-dd} is after endDate {end:yyyy-MM-dd} — startDate must be on or before endDate."
            );

        return (start, end, null);
    }

    // Sibling of McpOutput.TruncationNote for the history tools that KEEP the newest N rows
    // but DISPLAY them oldest-first: "first N" would read as the oldest N (the table appears
    // to start where the range starts), so the note names the kept end explicitly. Empty
    // when nothing was cut, so callers can append it unconditionally via AppendNote.
    private static string NewestKeptNote(int shown, int total, string unit) =>
        shown >= total ? string.Empty
        : shown >= McpLimit.MaxResults
            ? $"_Showing the newest {shown} of {total} {unit} in the range — narrow the date range to see earlier ones._"
        : $"_Showing the newest {shown} of {total} {unit} in the range — raise maxResults (max {McpLimit.MaxResults}) or narrow the date range to see earlier ones._";

    // Appends a note line under a rendered table (blank line first so strict CommonMark
    // renderers keep the table intact); a no-op for the empty note or an empty-state message.
    private static string AppendNote(string table, string note) =>
        note.Length == 0 ? table : $"{table}\n{note}\n";

    // The pending-settlement estimate answers "where is short interest NOW", so it belongs only
    // to a request whose window runs to the present. Appending it under a 2019 table would answer
    // a question the caller did not ask — and the default endDate already IS today, so this only
    // ever withholds it from someone who explicitly asked for a historical window.
    private static bool WindowReachesPresent(DateOnly end) =>
        end >= DateOnly.FromDateTime(DateTime.UtcNow);

    // Separated from the table by a BLANK line, never merged into it: the table is FINRA's
    // reported record, and a prediction sitting inside it would read as one. The blank line is
    // load-bearing — with a single newline the block becomes a lazy continuation of whatever
    // precedes it, which in the no-rows case fuses it into the "no data found" sentence.
    private static string AppendEstimate(string answer, string estimate) =>
        string.IsNullOrWhiteSpace(estimate) ? answer : $"{answer.TrimEnd('\n')}\n\n{estimate}\n";

    private static string FormatSignedChange(long change) =>
        change >= 0 ? $"+{McpFormat.WholeNumber(change)}" : McpFormat.WholeNumber(change);

    // Fractions rendered as explicit-sign percentages ("+3.1%"), dash when unknown.
    private static string FormatSignedPercent(decimal? fraction) =>
        fraction == null
            ? "-"
            : (fraction > 0 ? "+" : "")
                + fraction.Value.ToString("P1", CultureInfo.InvariantCulture);

    // EarningsSoon stays on for the days just after a call, while the reaction can still squeeze shorts.
    private static readonly string EarningsCatalystWindow =
        $"EarningsSoon, an earnings call from {ShortSqueezeScoreManager.EarningsProximityLeadWeekdays} weekdays ahead to {ShortSqueezeScoreManager.EarningsProximityTrailWeekdays} weekdays past";

    private static string FormatCatalysts(ShortSqueezeScore score)
    {
        var active = new List<string>(3);
        if (score.HasPriceSpikeCatalyst)
            active.Add("PriceSpike");
        if (score.HasVolumeSurgeCatalyst)
            active.Add("VolumeSurge");
        if (score.HasEarningsProximityCatalyst)
            active.Add("EarningsSoon");
        return active.Count == 0 ? "-" : string.Join("+", active);
    }

    // Thin forwarder so existing reflection-based normalization tests still find the method.
    private Task<(EquityIssuer Stock, string Error)> ResolveStockByTicker(string ticker) =>
        _commonStockRepository.ResolveByTicker(ticker);

    [McpServerTool(Name = "GetShortSqueezeScores", Title = "Short Squeeze Scores", ReadOnly = true)]
    [Description(
        "Rank primary operating-company stocks by a peer-relative 0-100 short-squeeze score using short interest, capped days to cover, price versus trailing VWAP, short-volume trend, short-interest change, fails-to-deliver pressure, and bounded price/volume/earnings catalyst boosts. Liquidity floors filter the board without changing scores. Pass ticker for one stock's factor breakdown and rank. ETFs and other exchange-traded products are excluded; use GetShortInterest for their FINRA series."
    )]
    public Task<string> GetShortSqueezeScores(
        [Description(
            "Minimum market cap in US dollars, e.g. 300000000 (default 0, no floor); when set, stocks with an unknown market cap are excluded"
        )]
            double minMarketCap = 0,
        [Description(
            "Minimum average daily dollar volume in US dollars, approximate, e.g. 5000000 (default 0, no floor); when set, stocks with unknown volume or market cap are excluded"
        )]
            double minDollarVolume = 0,
        [Description("Stocks to return, highest score first (default 25; clamped to 1-200)")]
            int maxResults = 25,
        [Description(
            "One stock (GME): its score, factor breakdown and rank instead of the board; the liquidity floors do not apply"
        )]
            string ticker = null,
        [Description(
            "Rows to skip, for paging (max 100000, then narrow the filters; ignored with ticker). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 200)"
        )]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                EquityIssuer requestedStock = null;
                if (!string.IsNullOrWhiteSpace(ticker))
                {
                    const string score = "short-squeeze score";
                    var line = await _retiredTickers.LineOf(_commonStockRepository, ticker);
                    if (line is not { Listing.Active: true } && UsListingId.TryParse(ticker, out _))
                        return await _retiredTickers.LiveOnlyMiss(
                            _commonStockRepository,
                            ticker,
                            score
                        );
                    // The score is the company's, measured on its main line.
                    if (
                        line != null
                        && UsEquityDirectory.MainLine(line.Stock).Id != line.Listing.Id
                    )
                        return $"{UsListingId.Describe(line.Stock.Name, line.Listing)}: a {score} is computed for a company's main listing only.";
                    var (stock, stockError) =
                        line != null
                            ? (line.Stock, null)
                            : await _commonStockRepository.ResolveByTicker(ticker);
                    if (stockError != null)
                        return WithListingPointer(ticker, stockError);
                    ticker = line?.Listing.Ticker ?? ticker;
                    var listingError = FinraTickerScope.IssuerDerivedModelUnavailable(
                        stock,
                        ticker,
                        score
                    );
                    if (listingError != null)
                        return listingError;
                    requestedStock = stock;
                }

                // The score is peer-relative, so it is always computed for the whole
                // universe at once — a per-call Compute() made every request pay that
                // multi-second build. Cached under the manager-owned shared key so a
                // host-side background refresh of the same entry serves this tool warm:
                // a refresher replaces the entry in place (the old value stays readable
                // throughout), so this tool only computes when the entry is genuinely
                // absent — process cold start, or a refresher that stopped. Its
                // single-flight is local to this extension's lock table, so that cold
                // window can at worst run one build alongside a host's own; accepted.
                // The factory takes no cancellation token: an abandoned request must
                // not kill a build every later caller would reuse.
                var scores = await _memoryCache.GetOrCreateSafeAsync(
                    ShortSqueezeScoreManager.UniverseCacheKey,
                    ShortSqueezeScoreManager.UniverseCacheDuration,
                    () => _shortSqueezeScoreManager.Compute()
                );
                if (scores.Count == 0)
                    return "No short-squeeze scores available — no short interest data on file.";

                var settlementDate = scores[0].SettlementDate;

                if (requestedStock != null)
                    return RenderSingleSqueezeScore(requestedStock, scores, settlementDate);

                // Liquidity gates are a view over the scored universe, applied after the
                // peer-relative percentiles so a stock's score never depends on the
                // caller's filter. Null (unknown) liquidity fails an active gate.
                var filtered = scores;
                if (minMarketCap > 0)
                    filtered = filtered.Where(s => s.MarketCapitalization >= minMarketCap).ToList();
                if (minDollarVolume > 0)
                    filtered = filtered
                        .Where(s => s.AverageDailyDollarVolume >= minDollarVolume)
                        .ToList();
                if (filtered.Count == 0)
                    return $"No scored stocks clear the requested liquidity floor (of {scores.Count} scored at settlement {settlementDate:yyyy-MM-dd}). Lower minMarketCap/minDollarVolume.";

                var take = Math.Clamp(maxResults, 1, 200);
                offset = McpLimit.ClampOffset(offset);
                if (offset >= filtered.Count)
                    return $"No results at offset {offset} - only {filtered.Count} scored stocks clear the filters; lower offset.";
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(
                    $"# Highest short-squeeze scores — settlement {settlementDate:yyyy-MM-dd}"
                );
                sb.AppendLine();
                sb.AppendLine(
                    $"Score = weighted mean of the available factor percentiles (0-100, peer-relative) plus catalyst boosts (price spike / volume surge / {EarningsCatalystWindow}; capped at +20). Avg $ Volume is approximate (FINRA share volume × market-cap-implied price)."
                );
                sb.AppendLine();
                sb.AppendLine(
                    "| # | Ticker | Score | Short % of Shares | Days to Cover | Short-Volume Trend | Δ Short Interest | Worst FTD % | Price vs VWAP | Catalysts | Market Cap | Avg $ Volume |"
                );
                sb.AppendLine(
                    "|---|--------|-------|-------------------|---------------|--------------------|------------------|-------------|---------------|-----------|------------|--------------|"
                );
                var shown = Math.Min(take, filtered.Count - offset);
                sb.AppendNumberedRows(
                    filtered.Skip(offset).Take(take).ToList(),
                    (rank, score) =>
                    {
                        // Rank is the ABSOLUTE position in the filtered board, so page two
                        // continues 26, 27, … instead of restarting at 1.
                        return $"| {offset + rank} | {score.Ticker} | {score.Score.ToString("0", CultureInfo.InvariantCulture)} | "
                            + $"{score.ShortInterestPercentOfShares.ToString("P1", CultureInfo.InvariantCulture)} | "
                            + $"{FormatSqueezeDaysToCover(score.DaysToCover)} | "
                            + $"{FormatSignedPercent(score.ShortVolumeShareTrend)} | "
                            + $"{FormatSignedPercent(score.ShortInterestChangePercent)} | "
                            + $"{McpFormat.OrDash(score.FailsToDeliverPercentOfShares, "P2")} | "
                            + $"{FormatSignedPercent(score.PriceAboveVwap)} | {FormatCatalysts(score)} | "
                            + $"{McpFormat.CompactUsd(score.MarketCapitalization)} | {McpFormat.CompactUsd(score.AverageDailyDollarVolume)} |";
                    }
                );

                var pagedNote = McpOutput.PagedTruncationNote(
                    shown,
                    filtered.Count,
                    offset,
                    cap: 200
                );
                if (pagedNote.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(pagedNote);
                }

                return sb.ToString();
            },
            "GetShortSqueezeScores",
            $"minMarketCap: {minMarketCap}, minDollarVolume: {minDollarVolume}, maxResults: {maxResults}, ticker: {ticker}, offset: {offset}"
        );
    }

    // One stock's score card: composite, rank in the score-descending universe, and the
    // factor breakdown (raw reading + universe percentile per factor). The board answers
    // "what looks squeeze-prone"; this answers "does MY stock look squeeze-prone".
    private static string RenderSingleSqueezeScore(
        EquityIssuer stock,
        IReadOnlyList<ShortSqueezeScore> scores,
        DateOnly settlementDate
    )
    {
        var index = -1;
        for (var i = 0; i < scores.Count; i++)
        {
            if (scores[i].CommonStockId == stock.Id)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return $"{UsEquityDirectory.MainLine(stock).Ticker} is not in the scored universe at settlement {settlementDate:yyyy-MM-dd} ({scores.Count} stocks scored) — it reported no FINRA short interest, has no usable share count, an implausible short-interest ratio, or a non-equity/trust listing. Use GetShortInterest for its raw series.";

        var score = scores[index];
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(
            $"# Short-squeeze score — {score.Ticker} ({stock.Name}) — settlement {settlementDate:yyyy-MM-dd}"
        );
        sb.AppendLine();
        sb.AppendLine(
            $"- Score: {score.Score.ToString("0", CultureInfo.InvariantCulture)} — rank {index + 1} of {scores.Count} scored stocks (base {score.BaseScore.ToString("0", CultureInfo.InvariantCulture)} + catalyst boost {score.CatalystBoost.ToString("0", CultureInfo.InvariantCulture)})"
        );
        sb.AppendLine(
            $"- Short interest: {score.ShortInterestPercentOfShares.ToString("P1", CultureInfo.InvariantCulture)} of shares outstanding{Percentile(score.ShortInterestPercentile)}"
        );
        sb.AppendLine(
            $"- Days to cover: {FormatSqueezeDaysToCover(score.DaysToCover)}{Percentile(score.DaysToCoverPercentile)}"
        );
        sb.AppendLine(
            $"- Short-volume trend: {FormatSignedPercent(score.ShortVolumeShareTrend)}{Percentile(score.ShortVolumeTrendPercentile)}"
        );
        sb.AppendLine(
            $"- Δ short interest vs prior report: {FormatSignedPercent(score.ShortInterestChangePercent)}{Percentile(score.ShortInterestChangePercentile)}"
        );
        sb.AppendLine(
            $"- Worst FTD % of shares: {McpFormat.OrDash(score.FailsToDeliverPercentOfShares, "P2")}{Percentile(score.FailsToDeliverPercentile)}"
        );
        sb.AppendLine(
            $"- Price vs trailing VWAP: {FormatSignedPercent(score.PriceAboveVwap)}{Percentile(score.PriceAboveVwapPercentile)}"
        );
        sb.AppendLine($"- Catalysts: {FormatCatalysts(score)}");
        sb.AppendLine(
            $"- Market cap: {McpFormat.CompactUsd(score.MarketCapitalization)}; avg $ volume ≈ {McpFormat.CompactUsd(score.AverageDailyDollarVolume)}/day"
        );
        sb.AppendLine();
        sb.AppendLine(
            $"Score = weighted mean of the available factor percentiles (0-100, peer-relative; a dash means the factor had no data and dropped out) plus catalyst boosts (price spike / volume surge / {EarningsCatalystWindow}; capped at +20). Use GetShortInterest for the underlying series."
        );
        return sb.ToString();
    }

    // A factor's universe percentile as a suffix; empty when the factor dropped out.
    private static string Percentile(double? percentile) =>
        percentile == null
            ? string.Empty
            : $" (percentile {percentile.Value.ToString("0", CultureInfo.InvariantCulture)})";
}
