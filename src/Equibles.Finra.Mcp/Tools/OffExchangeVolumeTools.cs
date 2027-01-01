using System.ComponentModel;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Finra.Mcp.Tools;

[McpServerToolType]
public class OffExchangeVolumeTools
{
    private readonly OffExchangeVolumeRepository _offExchangeVolumeRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly McpToolRunner _runner;

    // Optional: a host that resolves a retired US ticker answers it after this tool's own miss, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    public OffExchangeVolumeTools(
        OffExchangeVolumeRepository offExchangeVolumeRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<OffExchangeVolumeTools> logger,
        IRetiredTickerSource retiredTickers = null
    )
    {
        _retiredTickers = retiredTickers;
        _offExchangeVolumeRepository = offExchangeVolumeRepository;
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetOffExchangeVolume",
        Title = "Off-Exchange (Dark Pool) Volume",
        ReadOnly = true
    )]
    [Description(
        "Get weekly off-exchange (dark pool / OTC) trading volume for a stock or ETF listing from the FINRA OTC/ATS Transparency data: "
            + "ATS (alternative trading system / dark pool) volume and trade count, non-ATS OTC volume and trade count, and their total. "
            + "FINRA gives no consolidated volume, so the off-exchange share of total market volume is not reported; compute it against a "
            + "consolidated-volume source. Weeks before "
            + OffExchangeVolumeCoverage.CorrectedSymbolResolutionStartWeekIso
            + " may include volume from a security whose symbol differs only by case. A week appears about four weeks after it ends, "
            + "once FINRA has published all of its tiers."
    )]
    public Task<string> GetOffExchangeVolume(
        [Description("Stock or ETF ticker (AAPL, VOO, GME), or a US listing's ID")] string ticker,
        [Description("First day, YYYY-MM-DD (default 6 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Weeks to return (default 26, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 26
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
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                stock = retired?.Stock ?? stock;
                var listedTicker =
                    retired?.ReadTicker ?? SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);

                var (startWeek, endWeek, rangeError) = ParseStrictDateRange(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcMonthsAgo(6)
                );
                if (rangeError != null)
                    return rangeError;

                maxResults = McpLimit.Clamp(maxResults);

                // One exact line is read by its own id: its company can have listed the ticker again.
                var history =
                    retired == null
                        ? _offExchangeVolumeRepository.GetHistoryByListing(stock, listedTicker)
                        : _offExchangeVolumeRepository.GetHistoryByListingId(retired.Listing.Id);
                // A week is stored by its Monday, which can come before the line's first day in it.
                if (retired?.Days is { } days)
                    history = (days with { From = days.From?.AddDays(-6) }).Own(
                        history,
                        row => row.WeekStartDate
                    );
                var query = history.Where(d =>
                    d.WeekStartDate >= startWeek && d.WeekStartDate <= endWeek
                );

                var total = await query.CountAsync();
                var records = await query
                    .OrderByDescending(d => d.WeekStartDate)
                    .Take(maxResults)
                    .ToListAsync();
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                if (retired?.Days != null)
                    splits = PriceSeriesSplitScope.OfLine(splits, retired.Listing, retired.Days);
                var unresolvedBasis = records.Any(row =>
                    PriceSeriesSplitScope.HasUnresolvedBasis(
                        splits,
                        listedTicker,
                        row.WeekStartDate
                    )
                );
                splits = unresolvedBasis
                    ? []
                    : ShareCountSplitScope.ForListedSeries(
                        splits,
                        UsEquityDirectory.MainLine(stock).Ticker,
                        listedTicker
                    );

                var table = MarkdownTable.Render(
                    records.OrderBy(r => r.WeekStartDate).ToList(),
                    $"No off-exchange volume data found for {listedTicker} in the specified date range.",
                    $"Weekly off-exchange (dark pool / OTC) volume for {listedTicker}{ListingName(stock, listedTicker)}:",
                    "| Week Start | ATS Volume | ATS Trades | Non-ATS OTC Volume | Non-ATS OTC Trades | Total Off-Exchange Volume |",
                    "|------------|-----------|-----------|-------------------|-------------------|--------------------------|",
                    r =>
                        RenderOffExchangeRow(
                            $"{r.WeekStartDate:yyyy-MM-dd}",
                            r,
                            SplitAdjustment.ShareCountFactor(r.WeekStartDate, splits)
                        )
                );

                var notes = new[]
                {
                    unresolvedBasis
                        ? "Volumes are as reported each week; unresolved split attribution prevents comparison on one share basis."
                        : null,
                    HistoricalCoverageNote(records),
                    NewestKeptNote(records.Count, total, "weeks"),
                    records.Count > 0 ? PublicationDelayNote : null,
                };
                return retired.Lead(AppendNotes(table, notes));
            },
            "GetOffExchangeVolume",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    private static string ListingName(EquityIssuer stock, string listedTicker) =>
        !SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker)
            ? $" ({stock.Name})"
            : string.Empty;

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

    // Sibling of McpOutput.TruncationNote for a table that KEEPS the newest N weeks but
    // DISPLAYS them oldest-first: "first N" would read as the oldest N, so the note names
    // the kept end explicitly. Empty when nothing was cut.
    // A week is stored only when all of FINRA's tiers are out, so the newest row trails today by
    // about a month; without the note that reads as a feed that stopped.
    private const string PublicationDelayNote =
        "_FINRA publishes a week in full about four weeks after it ends; newer weeks are not out yet._";

    private static string NewestKeptNote(int shown, int total, string unit) =>
        shown >= total ? string.Empty
        : shown >= McpLimit.MaxResults
            ? $"_Showing the newest {shown} of {total} {unit} in the range — narrow the date range to see earlier ones._"
        : $"_Showing the newest {shown} of {total} {unit} in the range — raise maxResults (max {McpLimit.MaxResults}) or narrow the date range to see earlier ones._";

    private static string HistoricalCoverageNote(IReadOnlyCollection<OffExchangeVolume> records) =>
        records.Any(record =>
            OffExchangeVolumeCoverage.MayIncludeCaseFoldedSiblingVolume(record.WeekStartDate)
        )
            ? $"_Historical data caveat: {OffExchangeVolumeCoverage.HistoricalCaseFoldCaveat}_"
            : string.Empty;

    // Appends note lines under a rendered table (blank line first so strict CommonMark
    // renderers keep the table intact); a no-op when every note is empty.
    private static string AppendNotes(string table, IEnumerable<string> notes)
    {
        var renderedNotes = notes.Where(note => !string.IsNullOrEmpty(note)).ToList();
        return renderedNotes.Count == 0 ? table : $"{table}\n{string.Join("\n", renderedNotes)}\n";
    }

    // Render with InvariantCulture so the MCP markdown does not fork the separators by host
    // locale (e.g. de-DE would render 5.000.000 instead of 5,000,000). Total off-exchange
    // volume is the sum of ATS and non-ATS OTC volume; the share of consolidated tape volume
    // is intentionally omitted because the FINRA file carries no consolidated total.
    private static string RenderOffExchangeRow(
        string leadCell,
        OffExchangeVolume r,
        decimal shareFactor = 1m
    )
    {
        var ats = SplitAdjustment.AdjustShareCount(r.AtsVolume, shareFactor);
        var nonAts = SplitAdjustment.AdjustShareCount(r.NonAtsOtcVolume, shareFactor);
        return $"| {leadCell} | {McpFormat.WholeNumber(ats)} | {McpFormat.WholeNumber(r.AtsTradeCount)} | {McpFormat.WholeNumber(nonAts)} | {McpFormat.WholeNumber(r.NonAtsOtcTradeCount)} | {McpFormat.WholeNumber(ats + nonAts)} |";
    }
}
