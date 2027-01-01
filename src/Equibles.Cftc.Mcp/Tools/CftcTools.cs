using System.ComponentModel;
using Equibles.Cftc.Data.Models;
using Equibles.Cftc.Mcp.Models;
using Equibles.Cftc.Repositories;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Cftc.Mcp.Tools;

[McpServerToolType]
public class CftcTools
{
    private const string AcceptedCategories =
        "Agriculture, Energy, Metals, EquityIndices, InterestRates, Currencies, Crypto";

    private readonly CftcContractRepository _contractRepository;
    private readonly CftcPositionReportRepository _reportRepository;
    private readonly McpToolRunner _runner;

    public CftcTools(
        CftcContractRepository contractRepository,
        CftcPositionReportRepository reportRepository,
        ErrorManager errorManager,
        ILogger<CftcTools> logger
    )
    {
        _contractRepository = contractRepository;
        _reportRepository = reportRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetCftcPositioning",
        Title = "CFTC Futures Positioning (COT)",
        ReadOnly = true
    )]
    [Description(
        "Get Commitments of Traders (COT) positioning over time for one futures contract: commercial and non-commercial positions, in contract counts, from the legacy futures-only report (positions as of each Tuesday, published Friday). Standard and micro contracts differ in size, so do not add their contract counts together. SearchCftcMarkets finds market codes."
    )]
    public Task<string> GetCftcPositioning(
        [Description(
            "CFTC market code, common contract name or futures symbol (067651, WTI, ES, Gold futures, Micro Bitcoin)"
        )]
            string marketCode,
        [Description("First day, YYYY-MM-DD (default 1 year ago)")] string startDate = null,
        [Description("Last day, YYYY-MM-DD (default latest)")] string endDate = null,
        [Description(
            "Reports to return (default 52, max 500); the newest are kept, listed oldest to newest"
        )]
            int maxResults = 52
    )
    {
        return _runner.Execute(
            async () =>
            {
                var contract = await _contractRepository
                    .GetByMarketCode(marketCode.Trim())
                    .FirstOrDefaultAsync();

                if (contract == null)
                {
                    AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, marketCode);
                    return $"No match for '{marketCode}' in the tracked CFTC contract set. Use SearchCftcMarkets to list that curated set.";
                }

                var rangeError = ParseRangeStrict(
                    startDate,
                    endDate,
                    McpToolExecutor.UtcYearsAgo(1),
                    out var start,
                    out var end
                );
                if (rangeError != null)
                {
                    AnswerOutcome.Mark(AnswerOutcome.InvalidInput, marketCode);
                    return rangeError;
                }

                maxResults = McpLimit.Clamp(maxResults);

                var rangeQuery = _reportRepository.GetByContract(contract, start, end);
                var total = await rangeQuery.CountAsync();

                var reports = await rangeQuery
                    .OrderByDescending(r => r.ReportDate)
                    .Take(maxResults)
                    .ToListAsync();

                if (reports.Count == 0)
                    AnswerOutcome.Mark(AnswerOutcome.NoData, contract.MarketCode);

                var rows = reports
                    .OrderBy(r => r.ReportDate)
                    .Select(r => new CftcReportRow(
                        r.ReportDate,
                        r.OpenInterest,
                        McpFormat.WholeNumber(r.OpenInterest),
                        r.CommLong,
                        McpFormat.WholeNumber(r.CommLong),
                        r.CommShort,
                        McpFormat.WholeNumber(r.CommShort),
                        r.NonCommLong,
                        McpFormat.WholeNumber(r.NonCommLong),
                        r.NonCommShort,
                        McpFormat.WholeNumber(r.NonCommShort),
                        r.NonCommSpreads,
                        McpFormat.WholeNumber(r.NonCommSpreads)
                    ))
                    .ToList();
                var table = MarkdownTable.Render(
                    rows,
                    $"No COT reports found for {contract.MarketName} ({contract.MarketCode}) in the specified date range.",
                    $"{contract.MarketName} ({contract.MarketCode}) — {contract.Category.NameForHumans()}",
                    "| Date | Open Interest | Comm Long | Comm Short | Non-Comm Long | Non-Comm Short | Non-Comm Spread |",
                    "|------|--------------|-----------|------------|---------------|----------------|-----------------|",
                    r =>
                        $"| {r.ReportDate:yyyy-MM-dd} | {r.OpenInterestText} | {r.CommercialLongText} | {r.CommercialShortText} | {r.NonCommercialLongText} | {r.NonCommercialShortText} | {r.NonCommercialSpreadsText} |"
                );
                if (reports.Count < total)
                    table +=
                        Environment.NewLine
                        + $"_Showing the newest {reports.Count} of {total} reports in the range - raise maxResults or narrow the date range to see older reports._";

                return table;
            },
            "GetCftcPositioning",
            $"marketCode: {marketCode}"
        );
    }

    [McpServerTool(
        Name = "GetLatestCftcPositioning",
        Title = "Latest CFTC Positioning Snapshot",
        ReadOnly = true
    )]
    [Description(
        "Get the latest COT positioning snapshot across all tracked futures contracts, grouped by category (Agriculture, Energy, Metals, Equity Indices, Interest Rates, Currencies, Crypto): commercial and non-commercial net positions, in contract counts, from the legacy futures-only report (positions as of each Tuesday, published Friday). Each row carries the market code GetCftcPositioning takes."
    )]
    public Task<string> GetLatestCftcPositioning(
        [Description(
            "Agriculture, Energy, Metals, EquityIndices, InterestRates, Currencies or Crypto; omit for all"
        )]
            string category = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                IQueryable<CftcContract> contractQuery;
                CftcContractCategory? parsedCategory = null;

                if (!string.IsNullOrWhiteSpace(category))
                {
                    parsedCategory = ParseCategory(category);
                    if (parsedCategory == null)
                    {
                        AnswerOutcome.Mark(AnswerOutcome.InvalidInput, category);
                        return McpOutput.InvalidArgument("category", category, AcceptedCategories);
                    }
                    contractQuery = _contractRepository.GetByCategory(parsedCategory.Value);
                }
                else
                {
                    contractQuery = _contractRepository.GetAll();
                }

                var contracts = await contractQuery
                    .OrderBy(c => c.Category)
                    .ThenBy(c => c.MarketName)
                    .ToListAsync();

                if (contracts.Count == 0)
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, parsedCategory?.ToString() ?? "cftc");
                    return parsedCategory != null
                        ? $"No tracked contracts in the {parsedCategory.Value.NameForHumans()} category."
                        : "No CFTC contracts found in the database.";
                }

                var latestReports = await _reportRepository
                    .GetLatestPerContract()
                    .ToDictionaryAsync(r => r.CftcContractId);

                var result = MarkdownTable.Start(
                    "Latest COT Positioning:",
                    "| Market | Code | Date | Open Interest | Comm Net | Non-Comm Net |",
                    "|--------|------|------|--------------|----------|--------------|"
                );

                CftcContractCategory? currentCategory = null;

                foreach (var contract in contracts)
                {
                    if (currentCategory != contract.Category)
                    {
                        currentCategory = contract.Category;
                        result.AppendLine($"| **{contract.Category.NameForHumans()}** | | | | | |");
                    }

                    latestReports.TryGetValue(contract.Id, out var report);

                    var dateStr = McpFormat.OrDash(report?.ReportDate, "yyyy-MM-dd");
                    var oiStr = McpFormat.OrDash(report?.OpenInterest, "N0");
                    var commNet =
                        report != null
                            ? McpFormat.WholeNumber(report.CommLong - report.CommShort)
                            : "—";
                    var nonCommNet =
                        report != null
                            ? McpFormat.WholeNumber(report.NonCommLong - report.NonCommShort)
                            : "—";

                    result.AppendLine(
                        $"| {contract.MarketName} | {contract.MarketCode} | {dateStr} | {oiStr} | {commNet} | {nonCommNet} |"
                    );
                }

                result.AppendLine();
                result.AppendLine(
                    "_Values are contract counts. Standard and micro contracts differ in size, so do not add their counts together. Use GetCftcPositioning(marketCode) for a contract's positioning history._"
                );

                return result.ToString();
            },
            "GetLatestCftcPositioning",
            $"category: {category}"
        );
    }

    [McpServerTool(
        Name = "SearchCftcMarkets",
        Title = "Search CFTC Futures Contracts",
        ReadOnly = true
    )]
    [Description(
        "Search the tracked CFTC futures contracts by name, market code or futures symbol, or list them all, with codes and categories for GetCftcPositioning. Covers about 39 major contracts across Agriculture, Energy, Metals, Equity Indices, Interest Rates, Currencies and Crypto; other markets have no COT data here."
    )]
    public Task<string> SearchCftcMarkets(
        [Description(
            "Market code, name words, common name or futures symbol ('gold futures', 'WTI', 'ES', 'S&P 500', 'bitcoin', '088691'). Every word must match; any word when none does. Omit to list all"
        )]
            string query = null,
        [Description("Contracts to return (default 50, max 500)")] int maxResults = 50
    )
    {
        return _runner.Execute(
            async () =>
            {
                maxResults = McpLimit.Clamp(maxResults);

                var matchQuery = string.IsNullOrWhiteSpace(query)
                    ? _contractRepository.GetAll()
                    : _contractRepository.Search(query.Trim());

                var total = await matchQuery.CountAsync();

                var contracts = await matchQuery
                    .OrderBy(c => c.Category)
                    .ThenBy(c => c.MarketName)
                    .Take(maxResults)
                    .ToListAsync();

                if (contracts.Count == 0 && !string.IsNullOrWhiteSpace(query))
                {
                    AnswerOutcome.Mark(AnswerOutcome.OutsideCoverage, query);
                    AnswerOutcome.MarkQuery(query);
                }

                var table = MarkdownTable.Render(
                    contracts,
                    string.IsNullOrWhiteSpace(query)
                        ? "No CFTC contracts found in the database."
                        : $"No match for '{query}' in the tracked, curated set of ~39 contracts. This does not assert that the futures market does not exist; omit the query to list every tracked contract.",
                    string.IsNullOrWhiteSpace(query)
                        ? "Tracked CFTC contracts:"
                        : $"CFTC contracts matching '{query}':",
                    "| Market Code | Name | Category |",
                    "|-------------|------|----------|",
                    c =>
                        $"| {MarkdownTable.EscapeCell(c.MarketCode, "-")} | {MarkdownTable.EscapeCell(c.MarketName, "-")} | {MarkdownTable.EscapeCell(c.Category.NameForHumans(), "-")} |"
                );

                var note = McpOutput.TruncationNote(contracts.Count, total);
                if (note.Length > 0)
                    table += Environment.NewLine + note;

                return table;
            },
            "SearchCftcMarkets",
            $"query: {query}"
        );
    }

    // Maps the caller's category to the enum, accepting both the enum spelling
    // (InterestRates) and the display spelling the tool's own output prints
    // ("Interest Rates"). Matches by name so numeric strings never slip through
    // Enum.TryParse into an unfiltered or undefined query.
    private static CftcContractCategory? ParseCategory(string category)
    {
        var normalized = category.Replace(" ", "").Trim();
        foreach (var candidate in Enum.GetValues<CftcContractCategory>())
        {
            if (string.Equals(candidate.ToString(), normalized, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return null;
    }

    // Strict argument parsing shared by the date-ranged CFTC tools: a non-empty date must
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
}
