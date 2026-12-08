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
using Equibles.Sec.Repositories.Extensions;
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

                var dateError = FilingDateArguments.TryParse(
                    fromDate,
                    toDate,
                    out var fromDay,
                    out var toDay
                );
                if (dateError != null)
                    return dateError;
                if (fromDay is { } earliestDay)
                    query = query.Where(f => f.FilingDate >= earliestDay);
                if (toDay is { } latestDay)
                    query = query.Where(f => f.FilingDate <= latestDay);

                var totalCount = await query.CountAsync();
                if (totalCount == 0)
                {
                    if (fromDay.HasValue || toDay.HasValue)
                        return $"No Form D exempt offerings match the requested filing-date range for {ticker} ({FilingDateArguments.Describe(fromDay, toDay)}).";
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
        "Search SEC Form D exempt offerings (private placements) market-wide, including private companies and funds with no listed stock, one row per offering: the latest notice of each chain, so D/A amendments are never counted twice. Filter by issuer name words or CIK, industry group (e.g., \"Pooled Investment Fund\", \"Biotechnology\") and filing dates; every filter is optional, and with none it lists the newest offerings. Returns the issuer, CIK, state of incorporation, industry, date of first sale, offering amount (a dollar figure or \"Indefinite\"), amounts sold and remaining, minimum investment, number of investors, exemptions, SEC file number and accession number, newest first. Use GetFormDOfferings for one listed company's full notice history by ticker."
    )]
    public Task<string> SearchFormDOfferings(
        [Description(
            "Optional words of the issuer's name, or its CIK (e.g., \"capital partners\" or 1601807)"
        )]
            string query = null,
        [Description(
            "Optional industry group as filed (e.g., \"Pooled Investment Fund\", \"Other Technology\", \"Real Estate\")"
        )]
            string industryGroup = null,
        [Description(
            "Optional earliest filing date of the latest notice, ISO format yyyy-MM-dd (e.g., 2025-01-01)"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date of the latest notice, ISO format yyyy-MM-dd (e.g., 2025-12-31)"
        )]
            string toDate = null,
        [Description(
            "Maximum number of offerings to return (default: 50, max: 500; values outside 1-500 are clamped)"
        )]
            int maxResults = 50,
        [Description("Number of matching offerings to skip before returning rows (default: 0)")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var dateError = FilingDateArguments.TryParse(
                    fromDate,
                    toDate,
                    out var fromDay,
                    out var toDay
                );
                if (dateError != null)
                    return dateError;

                var matches = _formDRepository
                    .GetLatestNotices()
                    .Matching(
                        new FormDOfferingFilter
                        {
                            Search = query,
                            IndustryGroup = industryGroup,
                            FiledFrom = fromDay,
                            FiledTo = toDay,
                        }
                    );

                var totalCount = await matches.CountAsync();
                if (totalCount == 0)
                    return "No Form D exempt offerings match the search.";

                offset = McpLimit.ClampOffset(offset);
                var filings = await matches
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (filings.Count == 0)
                    return $"No results at offset {offset} - only {totalCount} offerings match; lower offset.";

                var result = MarkdownTable.Start(
                    $"Exempt offerings (Form D) matching the search, latest notice of each — showing {offset + 1}-{offset + filings.Count} of {totalCount}, newest first:",
                    "| Filed | Form | Issuer | CIK | Incorporated In | Industry | First Sale | Offering Amount | Sold | Remaining | Min. Investment | Investors | Exemptions | File No. | Accession |",
                    "|-------|------|--------|-----|-----------------|----------|------------|-----------------|------|-----------|-----------------|-----------|------------|----------|-----------|"
                );

                result.AppendRows(
                    filings,
                    f =>
                        $"| {f.FilingDate:yyyy-MM-dd} | {(f.IsAmendment ? "D/A" : "D")} | {MarkdownTable.EscapeCell(f.EntityName, "-")} | {f.FilerCik ?? "-"} | {MarkdownTable.EscapeCell(f.JurisdictionOfInc, "-")} | {MarkdownTable.EscapeCell(f.IndustryGroup, "-")} | {(f.DateOfFirstSale.HasValue ? f.DateOfFirstSale.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "-")} | {FormatAmount(f.TotalOfferingAmount, f.IsOfferingAmountIndefinite)} | ${McpFormat.WholeNumber(f.TotalAmountSold)} | {FormatAmount(f.TotalRemaining, f.IsRemainingIndefinite)} | ${McpFormat.WholeNumber(f.MinimumInvestmentAccepted)} | {McpFormat.WholeNumber(f.TotalNumberAlreadyInvested)} | {MarkdownTable.EscapeCell(f.FederalExemptions, "-")} | {f.FileNumber ?? "-"} | {f.AccessionNumber ?? "-"} |"
                );

                var pagingNote = McpOutput.PagedTruncationNote(filings.Count, totalCount, offset);
                if (pagingNote.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(pagingNote);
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
