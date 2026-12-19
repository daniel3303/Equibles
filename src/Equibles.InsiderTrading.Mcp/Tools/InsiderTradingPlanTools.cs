using System.ComponentModel;
using System.Globalization;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.InsiderTrading.Mcp.Tools;

[McpServerToolType]
public class InsiderTradingPlanTools
{
    private readonly InsiderTradingPlanRepository _planRepository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly McpToolRunner _runner;

    public InsiderTradingPlanTools(
        InsiderTradingPlanRepository planRepository,
        EquityIssuerRepository issuerRepository,
        ErrorManager errorManager,
        ILogger<InsiderTradingPlanTools> logger,
        DocumentRepository documentRepository = null
    )
    {
        _planRepository = planRepository;
        _issuerRepository = issuerRepository;
        _documentRepository = documentRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetInsiderTradingPlans",
        Title = "Insider Trading Plans (Rule 10b5-1)",
        ReadOnly = true
    )]
    [Description(
        "Get the trading plans a company's directors and officers adopted or terminated, as the company discloses them each quarter in its 10-Q and 10-K (Regulation S-K Item 408(a), periods ending on or after April 1, 2023). Each row is one plan and one action: the insider and title as the report states them, adopted or terminated, Rule 10b5-1 plan or another written arrangement, the adoption, termination and expiration dates, the plan's length in days, the shares it covers, and the report's description of its terms (which says whether it sells or buys). A plan is disclosed once, in the quarter it changed; it is the pre-arranged schedule, not the trades made under it (GetInsiderTransactions has those). A value the report does not tag shows as '-'. When available, documentId identifies the source filing. Most recently filed first; a note flags when more exist than were returned."
    )]
    public Task<string> GetInsiderTradingPlans(
        [Description("Company ticker symbol (e.g., AAPL, MSFT)")] string ticker,
        [Description(
            "Maximum number of plan rows to return (default: 50, max: 500; values outside 1-500 are clamped)"
        )]
            int maxResults = 50,
        [Description(
            "Optional earliest filing date to include, ISO format yyyy-MM-dd (e.g., 2025-01-01)"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date to include, ISO format yyyy-MM-dd (e.g., 2025-12-31)"
        )]
            string toDate = null,
        [Description("Number of matching plan rows to skip before returning rows (default: 0)")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (stock, stockError) = await _issuerRepository.ResolveByTickerIncludingDelisted(
                    ticker
                );
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                var query = _planRepository.GetByIssuerId(stock.Id);

                DateOnly? fromDay = null;
                DateOnly? toDay = null;
                if (!string.IsNullOrWhiteSpace(fromDate))
                {
                    if (!McpOutput.TryParseDate(fromDate, out var from))
                        return McpOutput.InvalidArgument("fromDate", fromDate, "yyyy-MM-dd");
                    fromDay = DateOnly.FromDateTime(from);
                }
                if (!string.IsNullOrWhiteSpace(toDate))
                {
                    if (!McpOutput.TryParseDate(toDate, out var to))
                        return McpOutput.InvalidArgument("toDate", toDate, "yyyy-MM-dd");
                    toDay = DateOnly.FromDateTime(to);
                }
                if (fromDay is { } parsedFrom && toDay is { } parsedTo && parsedFrom > parsedTo)
                    return "fromDate must be on or before toDate.";
                if (fromDay is { } earliestDay)
                    query = query.Where(p => p.FilingDate >= earliestDay);
                if (toDay is { } latestDay)
                    query = query.Where(p => p.FilingDate <= latestDay);

                var symbol = stock.Presentation.Listing.Ticker;
                var totalCount = await query.CountAsync();
                if (totalCount == 0)
                {
                    if (fromDay.HasValue || toDay.HasValue)
                        return $"No insider trading plans match the requested filing-date range for {symbol} (fromDate={Day(fromDay, "unbounded")}, toDate={Day(toDay, "unbounded")}).";
                    return $"No insider trading plans found for {symbol}. Companies disclose them in 10-Q and 10-K reports for periods ending on or after April 1, 2023, and only in a quarter where a director or officer adopted or terminated one.";
                }

                offset = McpLimit.ClampOffset(offset);
                var plans = await query
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (plans.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {totalCount} plan rows match; lower offset.";

                var sources = await SourceDocuments(stock.Id, plans);
                var showDocuments = sources.Count > 0;
                var result = MarkdownTable.Start(
                    $"Insider trading plans disclosed by {stock.Name} ({symbol}):",
                    $"Showing rows {offset + 1}-{offset + plans.Count} of {totalCount}, most recently filed first",
                    "| Filed | Period End | Insider | Title | Action | Plan Type | Adopted | Terminated | Expires | Length (days) | Shares | Terms |"
                        + (showDocuments ? " documentId |" : ""),
                    "|-------|------------|---------|-------|--------|-----------|---------|------------|---------|---------------|--------|-------|"
                        + (showDocuments ? "------------|" : "")
                );
                result.AppendRows(
                    plans,
                    p =>
                        $"| {Day(p.FilingDate)} | {Day(p.PeriodEnd)} | {MarkdownTable.EscapeCell(p.InsiderName, "-")} | {MarkdownTable.EscapeCell(p.InsiderTitle, "-")} | {p.Action} | {PlanType(p)} | {Day(p.AdoptionDate)} | {Day(p.TerminationDate)} | {Day(p.ExpirationDate)} | {(p.DurationDays.HasValue ? McpFormat.WholeNumber(p.DurationDays.Value) : "-")} | {(p.Shares.HasValue ? McpFormat.WholeNumber(p.Shares.Value) : "-")} | {MarkdownTable.EscapeCell(p.Terms, "-")} |"
                        + (
                            showDocuments
                                ? $" {sources.GetValueOrDefault(p.AccessionNumber)} |"
                                : ""
                        )
                );
                if (showDocuments)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "_Pass documentId to ReadDocumentLines or SearchDocument to read the source filing._"
                    );
                }

                var note = McpOutput.PagedTruncationNote(plans.Count, totalCount, offset);
                if (note.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(note);
                }
                return result.ToString();
            },
            "GetInsiderTradingPlans",
            $"ticker: {ticker}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    private async Task<Dictionary<string, Guid?>> SourceDocuments(
        Guid issuerId,
        IEnumerable<InsiderTradingPlan> plans
    )
    {
        if (_documentRepository == null)
            return [];

        var accessions = plans
            .Select(p => p.AccessionNumber)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct()
            .ToArray();
        var readable = await _documentRepository
            .GetByIssuerId(issuerId)
            .Where(d => accessions.Contains(d.AccessionNumber) && d.LineCount > 0)
            .Where(d =>
                d.Content.StorageProvider == StorageProvider.Database
                    ? d.Content.FileContent.Bytes.Length > 0
                    : d.Content.Size > 0 && !string.IsNullOrEmpty(d.Content.RelativePath)
            )
            .Select(d => new { d.AccessionNumber, d.Id })
            .ToListAsync();

        // Even within one issuer the accession index is non-unique. Never guess between readable copies.
        return readable
            .GroupBy(d => d.AccessionNumber)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => (Guid?)group.Single().Id);
    }

    internal static string PlanType(InsiderTradingPlan plan) =>
        plan.IsRule10b5One ? "Rule 10b5-1" : "Non-Rule 10b5-1";

    private static string Day(DateOnly? day, string missing = "-") =>
        day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? missing;
}
