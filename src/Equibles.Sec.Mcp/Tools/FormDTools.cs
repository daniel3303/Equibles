using System.ComponentModel;
using System.Globalization;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Data.Extensions;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

[McpServerToolType]
public class FormDTools
{
    private readonly FormDFilingRepository _formDRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly McpToolRunner _runner;

    public FormDTools(
        FormDFilingRepository formDRepository,
        EquityIssuerRepository commonStockRepository,
        ErrorManager errorManager,
        ILogger<FormDTools> logger
    )
    {
        _formDRepository = formDRepository;
        _commonStockRepository = commonStockRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetFormDOfferings",
        Title = "Exempt Offerings (Form D)",
        ReadOnly = true
    )]
    [Description(
        "Get recent exempt securities offerings (private placements) for a company from SEC Form D notices. Each Form D reports a Regulation D offering, showing the issuer, the date of first sale, the total offering amount (a dollar figure or \"Indefinite\"), the amounts sold and remaining, the minimum investment, the number of investors, the claimed exemptions, whether the notice is an amendment (D/A), and its SEC accession number. Ongoing offerings are re-noticed through D/A amendments that RESTATE the same offering — group rows by first-sale date and offering amount and use only the latest notice of each chain, or capital raised will be counted several times over. Use this to track how a company is raising private capital alongside its public filings."
    )]
    public Task<string> GetFormDOfferings(
        [Description("Company ticker symbol (e.g., AAPL, MSFT)")] string ticker,
        [Description(
            "Maximum number of notices to return (default: 50, max: 500; values outside 1-500 are clamped)"
        )]
            int maxResults = 50,
        [Description(
            "Optional earliest filing date to include, ISO format yyyy-MM-dd (e.g., 2024-01-01)"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date to include, ISO format yyyy-MM-dd (e.g., 2024-12-31)"
        )]
            string toDate = null,
        [Description("Number of matching notices to skip before returning rows (default: 0)")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (stock, stockError) =
                    await _commonStockRepository.ResolveByTickerIncludingDelisted(ticker);
                if (stockError != null)
                    return stockError;

                var query = _formDRepository.GetByIssuerId((stock).Id);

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
                    query = query.Where(f => f.FilingDate >= earliestDay);
                if (toDay is { } latestDay)
                    query = query.Where(f => f.FilingDate <= latestDay);

                var totalCount = await query.CountAsync();
                if (totalCount == 0)
                {
                    if (fromDay.HasValue || toDay.HasValue)
                        return $"No Form D exempt offerings match the requested filing-date range for {ticker} (fromDate={fromDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unbounded"}, toDate={toDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unbounded"}).";
                    return $"No Form D exempt offerings found for {ticker}.";
                }

                offset = McpLimit.ClampOffset(offset);
                var filings = await query
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (filings.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {totalCount} Form D notices match; lower offset.";

                var result = MarkdownTable.Start(
                    $"Recent exempt offerings (Form D) for {stock.Name} ({ticker}) — showing notices {offset + 1}-{offset + filings.Count} of {totalCount}, newest first:",
                    "| Filed | Amendment | First Sale | Industry | Offering Amount | Sold | Remaining | Min. Investment | Investors | Exemptions | Accession |",
                    "|-------|-----------|------------|----------|-----------------|------|-----------|-----------------|-----------|------------|-----------|"
                );

                result.AppendRows(
                    filings,
                    f =>
                        $"| {f.FilingDate:yyyy-MM-dd} | {(f.IsAmendment ? "Yes" : "No")} | {(f.DateOfFirstSale.HasValue ? f.DateOfFirstSale.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-")} | {f.IndustryGroup ?? "-"} | {FormatAmount(f.TotalOfferingAmount, f.IsOfferingAmountIndefinite)} | ${McpFormat.WholeNumber(f.TotalAmountSold)} | {FormatAmount(f.TotalRemaining, f.IsRemainingIndefinite)} | ${McpFormat.WholeNumber(f.MinimumInvestmentAccepted)} | {McpFormat.WholeNumber(f.TotalNumberAlreadyInvested)} | {f.FederalExemptions ?? "-"} | {f.AccessionNumber ?? "-"} |"
                );

                if (filings.Any(f => f.IsAmendment))
                {
                    result.AppendLine();
                    result.AppendLine(
                        "_D/A amendments restate a prior notice for the same offering — group rows by first-sale date and offering amount; the latest notice of a chain supersedes the earlier ones, so do not sum Sold across a chain._"
                    );
                }

                var pagingNote = McpOutput.PagedTruncationNote(filings.Count, totalCount, offset);
                if (pagingNote.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(pagingNote);
                }

                return result.ToString();
            },
            "GetFormDOfferings",
            $"ticker: {ticker}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    [McpServerTool(
        Name = "SearchFormDOfferings",
        Title = "Search Exempt Offerings (Form D)",
        ReadOnly = true
    )]
    [Description(
        "Search SEC Form D exempt offerings (Regulation D private placements) across every filer, listed or private: funds, startups, real estate vehicles and operating companies. Each row is one offering, identified by its SEC file number, showing its latest notice (the original D or its newest D/A amendment, so an amended offering is never counted twice): issuer, filer CIK, industry group, date of first sale, offering amount (a dollar figure or \"Indefinite\"), amount sold and remaining, investors, claimed exemptions and filing date, newest first. Filter by issuer name or CIK, industry group and filing dates. For one listed company's notices use GetFormDOfferings with its ticker."
    )]
    public Task<string> SearchFormDOfferings(
        [Description(
            "Optional issuer name words, or an issuer CIK (e.g., \"Berkshire Lending\" or 2166715)"
        )]
            string query = null,
        [Description(
            "Optional industry group exactly as filed (e.g., \"Pooled Investment Fund\", \"Other Technology\", \"Biotechnology\")"
        )]
            string industryGroup = null,
        [Description(
            "Optional earliest filing date of the offering's latest notice, ISO format yyyy-MM-dd"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date of the offering's latest notice, ISO format yyyy-MM-dd"
        )]
            string toDate = null,
        [Description("Maximum number of offerings to return (default: 50, clamped to 1-500)")]
            int maxResults = 50,
        [Description("Number of matching offerings to skip before returning rows (default: 0)")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var range = McpDateRange.Parse(fromDate, toDate);
                if (range.Error != null)
                    return range.Error;

                var matches = _formDRepository.SearchLatestNotices(
                    new FormDOfferingFilter
                    {
                        Search = query,
                        IndustryGroup = industryGroup,
                        FromDate = range.From,
                        ToDate = range.To,
                    }
                );

                var total = await matches.CountAsync();
                if (total == 0)
                    return "No Form D offerings match these filters.";

                offset = McpLimit.ClampOffset(offset);
                var filings = await matches
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (filings.Count == 0)
                    return McpOutput.PagedTruncationNote(0, total, offset);

                var result = MarkdownTable.Start(
                    $"Exempt offerings (Form D), latest notice of each offering, newest first ({total} {(total == 1 ? "match" : "matches")}):",
                    "| Filed | Form | Issuer | CIK | File No. | Industry | First Sale | Offering Amount | Sold | Remaining | Investors | Exemptions | Accession |",
                    "|-------|------|--------|-----|----------|----------|------------|-----------------|------|-----------|-----------|------------|-----------|"
                );
                result.AppendRows(
                    filings,
                    f =>
                        $"| {f.FilingDate:yyyy-MM-dd} | {(f.IsAmendment ? "D/A" : "D")} | {MarkdownTable.EscapeCell(f.EntityName, "-")} | {f.FilerCik?.TrimStart('0') ?? "-"} | {f.FileNumber ?? "-"} | {f.IndustryGroup ?? "-"} | {(f.DateOfFirstSale.HasValue ? f.DateOfFirstSale.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-")} | {FormatAmount(f.TotalOfferingAmount, f.IsOfferingAmountIndefinite)} | ${McpFormat.WholeNumber(f.TotalAmountSold)} | {FormatAmount(f.TotalRemaining, f.IsRemainingIndefinite)} | {McpFormat.WholeNumber(f.TotalNumberAlreadyInvested)} | {f.FederalExemptions ?? "-"} | {f.AccessionNumber} |"
                );

                var paging = McpOutput.PagedTruncationNote(filings.Count, total, offset);
                if (paging.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(paging);
                }

                return result.ToString();
            },
            "SearchFormDOfferings",
            $"query: {query}, industryGroup: {industryGroup}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    private static string FormatAmount(long? amount, bool isIndefinite)
    {
        if (isIndefinite)
            return "Indefinite";
        return amount.HasValue ? $"${McpFormat.WholeNumber(amount.Value)}" : "-";
    }
}
