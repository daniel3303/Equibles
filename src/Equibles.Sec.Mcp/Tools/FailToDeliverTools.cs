using System.ComponentModel;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Extensions;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

[McpServerToolType]
public class FailToDeliverTools
{
    private readonly FailToDeliverRepository _ftdRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly IMemoryCache _memoryCache;
    private readonly McpToolRunner _runner;

    // Optional: a host that resolves a retired US ticker answers it after this tool's own miss, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    public FailToDeliverTools(
        FailToDeliverRepository ftdRepository,
        EquityIssuerRepository commonStockRepository,
        IMemoryCache memoryCache,
        ErrorManager errorManager,
        ILogger<FailToDeliverTools> logger,
        IRetiredTickerSource retiredTickers = null
    )
    {
        _retiredTickers = retiredTickers;
        _ftdRepository = ftdRepository;
        _commonStockRepository = commonStockRepository;
        _memoryCache = memoryCache;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetFailsToDeliver", Title = "Fails-to-Deliver Data", ReadOnly = true)]
    [Description(
        "Get fails-to-deliver (FTD) data for a listed stock or ETF from the SEC's twice-monthly files. Quantity is the aggregate net position OUTSTANDING on each settlement date, a balance, not that day's new fails, so never sum it across dates. Price is the previous trading day's close (SEC convention, not a settlement price); Value = Quantity × Price. Within the covered window (the output names its first date), dates absent from the table had no reported fails; earlier dates are only partly covered, so absence there is not evidence of no fails. The newest rows trail today by about two weeks. High or persistent balances may indicate naked short selling or settlement issues."
    )]
    public Task<string> GetFailsToDeliver(
        [Description("Stock or ETF ticker (AAPL, GME, SPY), or a US listing's ID")] string ticker,
        [Description("First day, YYYY-MM-DD (default 3 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Settlement dates to return (default 90, max 500); the newest are kept, listed oldest to newest"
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
                    return retired?.Refusal ?? stockError;
                stock = retired?.Stock ?? stock;
                var listedTicker =
                    retired?.ReadTicker ?? SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);
                if (listedTicker == null)
                    return $"Stock '{ticker}' not found.";

                var (start, end, rangeError) = ParseStrictDateRange(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcMonthsAgo(3)
                );
                if (rangeError != null)
                    return rangeError;

                maxResults = McpLimit.Clamp(maxResults);

                // One exact line is read by its own id: its company can have listed the ticker again.
                var history =
                    retired == null
                        ? _ftdRepository.GetByListing(stock, listedTicker)
                        : _ftdRepository.GetByListingId(retired.Listing.Id);
                if (retired?.Days is { } days)
                    history = days.Own(history, row => row.SettlementDate);
                var query = history.Where(f =>
                    f.SettlementDate >= start && f.SettlementDate <= end
                );

                var total = await query.CountAsync();

                // The dense-coverage floor: "absent = no reported fails" only holds
                // from the first full-universe settlement date onward — a raw earliest
                // date would let years of sparse pre-full-universe trickle masquerade
                // as covered, the exact defect #7045 names. Cached per process: the
                // grouping query scans the whole table.
                var coverageFloor = await _memoryCache.GetOrCreateSafeAsync(
                    FailToDeliverRepository.DenseCoverageFloorCacheKey,
                    FailToDeliverRepository.DenseCoverageFloorCacheDuration,
                    () =>
                        _ftdRepository
                            .GetDenseCoverageFloor()
                            .Select(d => (DateOnly?)d)
                            .FirstOrDefaultAsync()
                );
                var coverageNote =
                    coverageFloor == null
                        ? "No FTD data is covered yet."
                        : $"Full-universe coverage begins {coverageFloor:yyyy-MM-dd}: within the covered window, dates absent from the table had no reported fails; earlier dates are only partially covered, so absence before {coverageFloor:yyyy-MM-dd} is not evidence of no fails.";
                var footnote =
                    $"_Quantity is the outstanding FTD position on each settlement date (a balance — do not sum across dates); Prior Close is the previous trading day's closing price per SEC convention; Value = Quantity × Prior Close. {coverageNote} The SEC publishes in half-month batches with a ~2-week lag._";
                var records = await query
                    .OrderByDescending(f => f.SettlementDate)
                    .Take(maxResults)
                    .ToListAsync();

                var table = MarkdownTable.Render(
                    records.OrderBy(f => f.SettlementDate).ToList(),
                    $"No FTD data found for {listedTicker} in the specified date range.",
                    $"Fails-to-deliver for {listedTicker} ({(listedTicker == UsEquityDirectory.MainLine(stock).Ticker ? stock.Name : listedTicker)}):",
                    footnote,
                    "| Settlement Date | Quantity | Prior Close | Value |",
                    "|----------------|---------|-------------|-------|",
                    f =>
                    {
                        var value = f.Quantity * f.Price;
                        return $"| {f.SettlementDate:yyyy-MM-dd} | {McpFormat.WholeNumber(f.Quantity)} | ${McpFormat.Price(f.Price)} | ${McpFormat.WholeNumber(value)} |";
                    }
                );

                return retired.Lead(
                    AppendNote(table, NewestKeptNote(records.Count, total, "settlement dates"))
                );
            },
            "GetFailsToDeliver",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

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

    // Sibling of McpOutput.TruncationNote for a table that KEEPS the newest N rows but
    // DISPLAYS them oldest-first: "first N" would read as the oldest N (the table appears
    // to start where the range starts), so the note names the kept end explicitly. Empty
    // when nothing was cut.
    private static string NewestKeptNote(int shown, int total, string unit) =>
        shown >= total
            ? string.Empty
            : $"_Showing the newest {shown} of {total} {unit} in the range — raise maxResults (max {McpLimit.MaxResults}) or narrow the date range to see earlier ones._";

    // Appends a note line under a rendered table (blank line first so strict CommonMark
    // renderers keep the table intact); a no-op for the empty note or an empty-state message.
    private static string AppendNote(string table, string note) =>
        note.Length == 0 ? table : $"{table}\n{note}\n";
}
