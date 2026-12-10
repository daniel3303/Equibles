using System.ComponentModel;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Data.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Contracts;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

/// <summary>
/// Browse the registered-fund directory built from SEC Form NPORT-P reports. Search and profile
/// lookup cover every ingested series, including multi-series trusts without a stored ticker,
/// through profile IDs, SEC series IDs, stored tickers, and verified aliases.
/// </summary>
[McpServerToolType]
public class FundDirectoryTools
{
    private readonly FundSeriesRepository _fundSeriesRepository;
    private readonly NportFilingRepository _nportRepository;
    private readonly McpToolRunner _runner;

    // Optional: a deployment holding other countries' fund registers searches and profiles their funds through it.
    private readonly IFundDirectorySource _otherDirectories;

    public FundDirectoryTools(
        FundSeriesRepository fundSeriesRepository,
        NportFilingRepository nportRepository,
        ErrorManager errorManager,
        ILogger<FundDirectoryTools> logger,
        IFundDirectorySource otherDirectories = null
    )
    {
        _otherDirectories = otherDirectories;
        _fundSeriesRepository = fundSeriesRepository;
        _nportRepository = nportRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "SearchFunds", Title = "Search Funds and ETFs", ReadOnly = true)]
    [Description(
        "Search the tracked SEC Form NPORT-P fund directory by fund name, ticker, SEC series ID, or registrant. Returns one canonical profile per series with ticker, registration type, latest report date, assets, and reported-versus-stored holding counts. Exact stored tickers outrank verified share-class aliases. Use the profile ID with GetFundProfile. The directory covers NPORT-P filers; a miss is a dataset-coverage result, not proof that a fund does not exist. Where funds registered outside the US are covered, their matches follow in a section of their own naming the regime, never ranked or totalled with US funds; pass the id that section gives to GetFundProfile."
    )]
    public Task<string> SearchFunds(
        [Description(
            "Fund name, ticker, registrant, or verified share-class alias (e.g., 'Russell 2000', 'iShares', 'IWM', 'VOO')."
        )]
            string query,
        [Description(
            "Maximum number of funds to return, largest by net assets first (default: 20, max: 500)"
        )]
            int maxResults = 20
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(query))
                    return "Provide a fund name, ticker or registrant to search for.";

                var safeQuery = MarkdownText(query);
                var allMatches = _fundSeriesRepository.Search(query);

                var totalCount = await allMatches.CountAsync();
                var elsewhere =
                    _otherDirectories == null
                        ? null
                        : await _otherDirectories.Search(query, McpLimit.Clamp(maxResults));
                if (totalCount == 0 && elsewhere != null)
                    return $"No match for '{safeQuery}' in the tracked Form NPORT-P fund directory.\n\n{elsewhere}";
                if (totalCount == 0)
                    return $"No match for '{safeQuery}' in the tracked Form NPORT-P fund directory. Form NPORT-P covers registered management investment companies and ETFs organized as unit investment trusts; money market funds and small business investment companies do not file it. Operating companies, BDCs, unregistered private funds, and other filers outside that form are also out of scope; registered private-credit funds can be in scope. Fixed-income-only series can be absent because trust reports enter this directory after a tracked-stock match. This is a coverage result, not evidence that the fund does not exist; try fewer words or another identifier.";

                var matches = await allMatches
                    .OrderByDescending(f => f.NetAssets)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();

                var result = MarkdownTable.Start(
                    $"Registered funds matching '{safeQuery}', largest by net assets first (showing {matches.Count} of {totalCount}):",
                    "_Stored = holding rows retained by this platform; some trust reports retain only positions whose CUSIPs match tracked stocks. Reported = the full investment-row count in the fund's filing (`—` means unavailable). Equal counts prove complete coverage; fewer stored rows indicate partial coverage; missing or inconsistent counts leave coverage unknown. Net Assets is always the fund's reported total._",
                    "| Fund | Profile id | Ticker | Type | Net Assets (USD) | Stored | Reported | Latest Report |",
                    "|------|-----------|--------|------|------------------|--------|----------|---------------|"
                );

                result.AppendRows(
                    matches,
                    f =>
                        $"| {MarkdownTable.EscapeCell(f.SeriesName ?? f.RegistrantName, "-")} | {MarkdownTable.EscapeCell(f.Slug, "-")} | {MarkdownTable.EscapeCell(f.Ticker, "-")} | {MarkdownTable.EscapeCell(FundCodes.RegistrationType(f.FundType), "-")} | ${FormatAmount(f.NetAssets)} | {f.PositionCount} | {FormatCount(f.ReportedHoldingCount)} | {f.LatestReportPeriodDate:yyyy-MM-dd} |"
                );

                TruncationNotes.Append(result, matches.Count, totalCount);
                // Other regimes keep their own section: their assets are in their own currency, never ranked with these.
                if (elsewhere != null)
                    result.AppendLine().AppendLine(elsewhere);

                return result.ToString();
            },
            "SearchFunds",
            $"query: {query}"
        );
    }

    [McpServerTool(
        Name = "GetFundProfile",
        Title = "Fund Profile and Top Holdings",
        ReadOnly = true
    )]
    [Description(
        "Get a registered fund's profile and largest stored holdings from its latest SEC Form NPORT-P report. Accepts a profile ID, SEC series ID, stored ticker, or verified alias from SearchFunds. Returns registrant, series, assets, reported and stored holding counts, and the largest stored positions. Some multi-series trusts store only tracked-stock positions; reported counts and asset totals still describe the full filing. A row the report marks as securities-lending cash collateral is labelled in its category, and one line totals those rows. Use GetFundsHoldingStock for the inverse lookup. Where funds registered outside the US are covered, an id SearchFunds gives for one reads that fund's profile and holdings, naming its regime."
    )]
    public Task<string> GetFundProfile(
        [Description(
            "Fund profile id, SEC series id, stored series ticker, or verified share-class alias from SearchFunds (e.g., 'ishares-russell-2000-etf-s000004344', 'S000004344', 'IWM', or 'VOO')."
        )]
            string fund,
        [Description("Maximum number of holdings to return, largest first (default: 20, max: 500)")]
            int maxResults = 20,
        [Description("Number of ranked holdings to skip before returning rows (default: 0)")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(fund))
                    return "Provide a fund profile id or ticker.";

                var safeFund = MarkdownText(fund);
                var series = await _fundSeriesRepository
                    .ResolveIdentifier(fund)
                    .OrderByDescending(f => f.NetAssets)
                    .FirstOrDefaultAsync();

                if (series == null && _otherDirectories != null)
                {
                    var profile = await _otherDirectories.Profile(
                        fund,
                        McpLimit.Clamp(maxResults),
                        McpLimit.ClampOffset(offset)
                    );
                    if (profile != null)
                        return profile;
                }

                if (series == null)
                    return $"No registered fund found for '{safeFund}' in the tracked Form NPORT-P directory. Use SearchFunds to find a profile id. Form NPORT-P covers registered management investment companies and ETFs organized as unit investment trusts; money market funds and small business investment companies do not file it. Fixed-income-only series and vehicles outside that filing regime may be absent. This is a coverage result, not evidence that the fund does not exist.";

                offset = McpLimit.ClampOffset(offset);
                var latest = await _nportRepository.GetPortfolioSnapshot(
                    series.LatestNportFilingId,
                    offset,
                    McpLimit.Clamp(maxResults)
                );

                if (latest == null)
                    return $"No stored Form NPORT-P report is on record for {MarkdownText(series.SeriesName ?? series.RegistrantName)}. This is a dataset coverage result, not evidence that no SEC filing exists; the report may be outside the filing scope or absent from this ingestion, fetch, or replay state.";

                var totalHoldings = latest.TotalHoldings;
                if (totalHoldings == 0)
                    return $"{MarkdownText(series.SeriesName ?? series.RegistrantName)} has a stored Form NPORT-P report for {latest.ReportPeriodDate:yyyy-MM-dd} with {FormatCount(latest.ReportedHoldingCount)} holdings reported, but no holding rows are stored for that report. Coverage: {Coverage(latest.HoldingsCoverage)}.";

                var holdings = latest.Holdings;
                if (holdings.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {totalHoldings} stored holdings exist; lower offset.";

                var first = offset + 1;
                var last = offset + holdings.Count;

                var header =
                    $"{MarkdownText(series.SeriesName ?? series.RegistrantName)}"
                    + (series.Ticker != null ? $" ({MarkdownText(series.Ticker)})" : "")
                    + $" — registrant {MarkdownText(series.RegistrantName) ?? "-"}, "
                    + $"reported {latest.ReportPeriodDate:yyyy-MM-dd}, "
                    + $"net assets ${FormatAmount(latest.NetAssets)}, total assets ${FormatAmount(latest.TotalAssets)}, "
                    + $"{FormatCount(latest.ReportedHoldingCount)} holdings reported, {totalHoldings} stored holdings, "
                    + $"coverage: {Coverage(latest.HoldingsCoverage)}, showing stored rows {first}-{last} by value:";

                var result = MarkdownTable.Start(
                    header,
                    "| Holding | CUSIP | Balance | Units | Value (USD) | % Net Assets | Category | Country |",
                    "|---------|-------|---------|-------|-------------|--------------|----------|---------|"
                );

                result.AppendRows(
                    holdings,
                    h =>
                        $"| {MarkdownText(h.Name) ?? "-"} | {MarkdownText(h.Cusip) ?? "-"} | {FundCodes.Balance(h.Balance)} | {MarkdownText(NportCodes.Unit(h.Units))} | ${FormatAmount(h.ValueUsd)} | {FormatPercent(h.PercentValue)} | {MarkdownText(NportCodes.AssetCategory(h.AssetCategory))}{(h.IsLendingCollateral ? NportLendingCollateralLabels.CategorySuffix : "")} | {MarkdownText(h.InvestmentCountry) ?? "-"} |"
                );

                if (latest.LendingCollateralCount > 0)
                {
                    result.AppendLine();
                    result.AppendLine(
                        NportLendingCollateralLabels.Total(
                            latest.LendingCollateralCount,
                            latest.LendingCollateralValueUsd,
                            latest.LendingCollateralPercent
                        )
                    );
                }

                var pagingNote = McpOutput.PagedTruncationNote(
                    holdings.Count,
                    totalHoldings,
                    offset
                );
                if (pagingNote.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(pagingNote);
                }

                return result.ToString();
            },
            "GetFundProfile",
            $"fund: {fund}, offset: {offset}"
        );
    }

    private static string FormatAmount(decimal value) => McpFormat.Invariant(value, "N2");

    private static string Coverage(string value) =>
        value switch
        {
            FundHoldingsCoverage.FullPortfolio => "full reported portfolio",
            FundHoldingsCoverage.TrackedEquitiesOnly => "partial portfolio",
            _ => "unknown",
        };

    private static string FormatPercent(decimal value) => McpFormat.Invariant(value, "N2") + "%";

    private static string FormatCount(int? value) => McpFormat.OrDash(value, "N0");

    private static string MarkdownText(string value) =>
        value == null ? null : MarkdownTable.EscapeCell(value).Trim();
}
