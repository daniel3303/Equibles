using System.ComponentModel;
using Equibles.Cboe.Data.Models;
using Equibles.Cboe.Mcp.Aggregation;
using Equibles.Cboe.Mcp.Captures;
using Equibles.Cboe.Repositories;
using Equibles.Cboe.Repositories.Extensions;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Cboe.Mcp.Tools;

[McpServerToolType]
public class CboeTools
{
    private readonly CboePutCallRatioRepository _putCallRepository;
    private readonly CboeVixDailyRepository _vixRepository;
    private readonly McpToolRunner _runner;

    public CboeTools(
        CboePutCallRatioRepository putCallRepository,
        CboeVixDailyRepository vixRepository,
        ErrorManager errorManager,
        ILogger<CboeTools> logger
    )
    {
        _putCallRepository = putCallRepository;
        _vixRepository = vixRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetPutCallRatios", Title = "CBOE Put/Call Ratios", ReadOnly = true)]
    [Description(
        "Get CBOE put/call ratio data showing market sentiment, by type: Total (all exchange), Equity, Index, Vix or Etp. High ratios (>1.0) indicate bearish sentiment, low ratios (<0.7) bullish. Volumes are contract counts. From November 2006 (Vix from October 2019); before 2013, sampled roughly weekly rather than daily."
    )]
    public Task<string> GetPutCallRatios(
        [Description("Total, Equity (default), Index, Vix or Etp")] string type = "Equity",
        [Description("First day, YYYY-MM-DD (default 3 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Days to return (default 60, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 60
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (!Enum.TryParse<CboePutCallRatioType>(type, true, out var ratioType))
                    return $"Invalid type '{type}'. Valid types: Total, Equity, Index, Vix, Etp";

                var rangeError = ParseRangeStrict(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcMonthsAgo(3),
                    out var start,
                    out var end
                );
                if (rangeError != null)
                    return rangeError;

                maxResults = McpLimit.Clamp(maxResults);

                var rangeQuery = _putCallRepository
                    .GetByType(ratioType, start, end)
                    .OnlyReconcilable();
                var total = await rangeQuery.CountAsync();

                var records = await rangeQuery
                    .OrderByDescending(r => r.Date)
                    .Take(maxResults)
                    .ToListAsync();

                var table = MarkdownTable.Render(
                    records.OrderBy(r => r.Date).ToList(),
                    $"No put/call ratio data found for {ratioType.NameForHumans()} in the specified date range.",
                    $"CBOE {ratioType.NameForHumans()} Put/Call Ratios:",
                    "| Date | Call Volume | Put Volume | Total | P/C Ratio |",
                    "|------|-----------|----------|-------|-----------|",
                    r =>
                    {
                        var callStr = McpFormat.OrDash(r.CallVolume, "N0");
                        var putStr = McpFormat.OrDash(r.PutVolume, "N0");
                        var totalStr = McpFormat.OrDash(r.TotalVolume, "N0");
                        var ratioStr = McpFormat.OrDash(r.PutCallRatio, "F2");
                        return $"| {r.Date:yyyy-MM-dd} | {callStr} | {putStr} | {totalStr} | {ratioStr} |";
                    }
                );

                return AppendNewestKeptTruncationNote(table, records.Count, total);
            },
            "GetPutCallRatios",
            $"type: {type}"
        );
    }

    [McpServerTool(Name = "GetVixHistory", Title = "VIX Volatility Index History", ReadOnly = true)]
    [Description(
        "Get CBOE Volatility Index (VIX) daily, weekly or monthly OHLC history, from 1990. VIX measures expected 30-day S&P 500 volatility: below 15 = low volatility/complacency, above 30 = high fear/uncertainty. Weekly (ISO week) and monthly bars roll up the daily rows, dated by their last session; one the date range cuts is marked partial."
    )]
    public Task<string> GetVixHistory(
        [Description("First day, YYYY-MM-DD (default 3 months ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Bars to return (default 60, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 60,
        [Description(
            "daily (default), weekly or monthly; weekly or monthly fits a long history in one call"
        )]
            string interval = "daily"
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (!VixBarAggregation.TryParse(interval, out var barInterval))
                    return $"Invalid interval '{interval}'. Use daily, weekly or monthly.";

                var rangeError = ParseRangeStrict(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcMonthsAgo(3),
                    out var start,
                    out var end
                );
                if (rangeError != null)
                    return rangeError;

                maxResults = McpLimit.Clamp(maxResults);

                var rangeQuery = _vixRepository.GetByDateRange(start, end);
                if (barInterval != VixBarInterval.Daily)
                    return await RenderAggregatedVix(
                        rangeQuery,
                        await _vixRepository.GetLatestDate().FirstOrDefaultAsync(),
                        barInterval,
                        start,
                        end,
                        maxResults
                    );

                var total = await rangeQuery.CountAsync();

                var records = await rangeQuery
                    .OrderByDescending(v => v.Date)
                    .Take(maxResults)
                    .ToListAsync();

                var shown = records.OrderBy(v => v.Date).ToList();
                if (shown.Count > 0)
                    McpResultCapture.Record(new VixHistoryCapture(shown, start, end, total));

                var table = MarkdownTable.Render(
                    shown,
                    "No VIX data found in the specified date range.",
                    "CBOE Volatility Index (VIX):",
                    "| Date | Open | High | Low | Close |",
                    "|------|------|------|-----|-------|",
                    v =>
                        $"| {v.Date:yyyy-MM-dd} | {McpFormat.Invariant(v.Open, "F2")} | {McpFormat.Invariant(v.High, "F2")} | {McpFormat.Invariant(v.Low, "F2")} | {McpFormat.Invariant(v.Close, "F2")} |"
                );

                return AppendNewestKeptTruncationNote(table, records.Count, total);
            },
            "GetVixHistory",
            $"startDate: {startDate}, interval: {interval}"
        );
    }

    // The window's daily rows are bounded by the date range (VIX has one row per session), so
    // they roll up in memory; the newest maxResults bars are kept, oldest first. The capture
    // stays daily-only: its rows are CboeVixDaily candles, which a rolled-up bar is not.
    // latestStored is the newest session of the whole series, not of the range, so a period
    // whose last session is not stored yet stays partial.
    private static async Task<string> RenderAggregatedVix(
        IQueryable<CboeVixDaily> rangeQuery,
        DateOnly latestStored,
        VixBarInterval interval,
        DateOnly start,
        DateOnly end,
        int maxResults
    )
    {
        var daily = await rangeQuery.OrderBy(v => v.Date).ToListAsync();
        var bars = VixBarAggregation.Aggregate(daily, interval, start, end, latestStored);

        var shown = bars.Skip(Math.Max(0, bars.Count - maxResults)).ToList();
        var label = interval == VixBarInterval.Weekly ? "weekly" : "monthly";
        var period = interval == VixBarInterval.Weekly ? "Week of" : "Month";

        var table = MarkdownTable.Render(
            shown,
            "No VIX data found in the specified date range.",
            $"CBOE Volatility Index (VIX), {label}:",
            $"| Date | {period} | Open | High | Low | Close |",
            "|------|------|------|------|-----|-------|",
            bar =>
            {
                var date = bar.Partial ? $"{bar.Date:yyyy-MM-dd}*" : $"{bar.Date:yyyy-MM-dd}";
                var periodLabel =
                    interval == VixBarInterval.Weekly
                        ? $"{bar.PeriodStart:yyyy-MM-dd}"
                        : $"{bar.PeriodStart:yyyy-MM}";
                return $"| {date} | {periodLabel} | {McpFormat.Invariant(bar.Open, "F2")} | {McpFormat.Invariant(bar.High, "F2")} | {McpFormat.Invariant(bar.Low, "F2")} | {McpFormat.Invariant(bar.Close, "F2")} |";
            }
        );
        if (shown.Count == 0)
            return table;

        table = AppendNewestKeptTruncationNote(table, shown.Count, bars.Count);
        if (shown.Any(bar => bar.Partial))
            table +=
                Environment.NewLine
                + "_* The date range covers only part of this period, or its last session is not stored yet, so the bar is not a complete week or month._";
        return table
            + Environment.NewLine
            + "_Each bar rolls up the stored daily candles (first open, highest high, lowest low, last close) and is dated by its last session._";
    }

    // Strict argument parsing shared by the date-ranged CBOE tools: a non-empty date must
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
    private static string AppendNewestKeptTruncationNote(string table, int shown, int total)
    {
        if (shown >= total)
            return table;
        var advice =
            shown >= McpLimit.MaxResults
                ? $"maxResults is at its cap of {McpLimit.MaxResults}; narrow the date range to see older rows"
                : "raise maxResults or narrow the date range to see older rows";
        return table
            + Environment.NewLine
            + $"_Showing the newest {shown} of {total} records in the range - {advice}._";
    }
}
