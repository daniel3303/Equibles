using System.ComponentModel;
using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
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
public class CrowdfundingTools
{
    private const string ChainNote =
        "_Amendments (C/A) and progress updates (C-U) restate an offering's terms; market-wide lists show only the latest notice of each offering (by SEC file number), so amounts are never counted twice._";

    private readonly CrowdfundingOfferingRepository _offeringRepository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly McpToolRunner _runner;

    public CrowdfundingTools(
        CrowdfundingOfferingRepository offeringRepository,
        EquityIssuerRepository issuerRepository,
        ErrorManager errorManager,
        ILogger<CrowdfundingTools> logger
    )
    {
        _offeringRepository = offeringRepository;
        _issuerRepository = issuerRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetCrowdfundingOfferings",
        Title = "Crowdfunding Offerings (Regulation CF)",
        ReadOnly = true
    )]
    [Description(
        "Get Regulation Crowdfunding offerings from SEC Form C notices. With a cik or ticker, returns every notice that filer made — the offering statement (C), amendments (C/A), progress updates (C-U), annual reports (C-AR, C-AR/A), termination of reporting (C-TR) and withdrawals (C-W) — newest first. With neither, returns the newest crowdfunding offerings market-wide, one row per offering (its latest notice). Each row shows the issuer, funding portal, security offered, price, target and maximum amounts, deadline, the most recent fiscal year's revenue and net income, the SEC file number shared by every notice of one offering, and the accession number. Use SearchCrowdfundingOfferings to find offerings by name, funding portal, security type, state or amount."
    )]
    public Task<string> GetCrowdfundingOfferings(
        [Description("Optional SEC CIK of the issuer (e.g., 1846780)")] string cik = null,
        [Description(
            "Optional ticker of a listed company that raised money through Regulation Crowdfunding"
        )]
            string ticker = null,
        [Description(
            "Optional earliest filing date to include, ISO format yyyy-MM-dd (e.g., 2025-01-01)"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date to include, ISO format yyyy-MM-dd (e.g., 2025-12-31)"
        )]
            string toDate = null,
        [Description(
            "Maximum number of rows to return (default: 50, max: 500; values outside 1-500 are clamped)"
        )]
            int maxResults = 50,
        [Description("Number of matching rows to skip before returning rows (default: 0)")]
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

                IQueryable<CrowdfundingOffering> query;
                string subject;
                if (!string.IsNullOrWhiteSpace(cik))
                {
                    var filerCik = CikNormalizer.Canonicalize(cik);
                    if (filerCik == null)
                        return McpOutput.InvalidArgument("cik", cik, "a numeric SEC CIK");
                    query = _offeringRepository.GetByFilerCik(filerCik);
                    subject = $"CIK {filerCik}";
                }
                else if (!string.IsNullOrWhiteSpace(ticker))
                {
                    var (stock, stockError) =
                        await _issuerRepository.ResolveByTickerIncludingDelisted(ticker);
                    if (stockError != null)
                        return stockError;
                    query = _offeringRepository.GetByIssuerId(stock.Id);
                    subject = $"{stock.Name} ({ticker})";
                }
                else
                {
                    query = _offeringRepository.GetLatestNotices();
                    subject = null;
                }

                query = query.Matching(
                    new CrowdfundingOfferingFilter { FiledFrom = fromDay, FiledTo = toDay }
                );

                var totalCount = await query.CountAsync();
                if (totalCount == 0)
                {
                    var range =
                        fromDay.HasValue || toDay.HasValue
                            ? $" in the requested filing-date range ({FilingDateArguments.Describe(fromDay, toDay)})"
                            : "";
                    return subject == null
                        ? $"No crowdfunding offerings found{range}."
                        : $"No crowdfunding notices found for {subject}{range}.";
                }

                offset = McpLimit.ClampOffset(offset);
                var offerings = await query
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (offerings.Count == 0)
                    return $"No results at offset {offset} - only {totalCount} rows match; lower offset.";

                var title =
                    subject == null
                        ? $"Newest crowdfunding offerings (Regulation CF), latest notice of each — showing {offset + 1}-{offset + offerings.Count} of {totalCount}:"
                        : $"Crowdfunding notices (Regulation CF) filed by {subject} — showing {offset + 1}-{offset + offerings.Count} of {totalCount}, newest first:";
                return Render(title, offerings, totalCount, offset);
            },
            "GetCrowdfundingOfferings",
            $"cik: {cik}, ticker: {ticker}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    [McpServerTool(
        Name = "SearchCrowdfundingOfferings",
        Title = "Search Crowdfunding Offerings",
        ReadOnly = true
    )]
    [Description(
        "Search Regulation Crowdfunding offerings market-wide, one row per offering (the latest notice of each, so amendments and progress updates are never counted twice). Filter by issuer name or CIK, funding portal (name or CIK), security type, the issuer's state or country, target amount range and filing dates; every filter is optional and they combine. Returns the issuer, funding portal, security, price, target and maximum amounts, deadline, latest fiscal-year revenue and net income, SEC file number and accession number, newest first. Use GetCrowdfundingOfferings with a cik for one issuer's full notice history."
    )]
    public Task<string> SearchCrowdfundingOfferings(
        [Description(
            "Optional words of the issuer's name, or its CIK (e.g., \"brewing\" or 1846780)"
        )]
            string query = null,
        [Description(
            "Optional funding portal: words of its name or its CIK (e.g., \"Wefunder\", \"StartEngine\")"
        )]
            string fundingPortal = null,
        [Description(
            "Optional security type as filed (e.g., \"Common Stock\", \"Preferred Stock\", \"Debt\", \"Other\")"
        )]
            string securityType = null,
        [Description(
            "Optional state or country code of the issuer's address as filed (e.g., CA, NY, TX)"
        )]
            string state = null,
        [Description("Optional lowest target amount in US dollars")]
            decimal? minTargetAmount = null,
        [Description("Optional highest target amount in US dollars")]
            decimal? maxTargetAmount = null,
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
                if (minTargetAmount is { } min && maxTargetAmount is { } max && min > max)
                    return "minTargetAmount must be at most maxTargetAmount.";

                var filter = new CrowdfundingOfferingFilter
                {
                    Search = query,
                    FundingPortal = fundingPortal,
                    SecurityType = securityType,
                    State = state,
                    MinTargetAmount = minTargetAmount,
                    MaxTargetAmount = maxTargetAmount,
                    FiledFrom = fromDay,
                    FiledTo = toDay,
                };
                var matches = _offeringRepository.GetLatestNotices().Matching(filter);

                var totalCount = await matches.CountAsync();
                if (totalCount == 0)
                    return "No crowdfunding offerings match the search.";

                offset = McpLimit.ClampOffset(offset);
                var offerings = await matches
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (offerings.Count == 0)
                    return $"No results at offset {offset} - only {totalCount} offerings match; lower offset.";

                return Render(
                    $"Crowdfunding offerings matching the search, latest notice of each — showing {offset + 1}-{offset + offerings.Count} of {totalCount}, newest first:",
                    offerings,
                    totalCount,
                    offset
                );
            },
            "SearchCrowdfundingOfferings",
            $"query: {query}, fundingPortal: {fundingPortal}, securityType: {securityType}, state: {state}, minTargetAmount: {minTargetAmount}, maxTargetAmount: {maxTargetAmount}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    private static string Render(
        string title,
        IReadOnlyList<CrowdfundingOffering> offerings,
        int totalCount,
        int offset
    )
    {
        var result = MarkdownTable.Start(
            title,
            "| Filed | Form | Issuer | CIK | State | Funding Portal | Security | Price | Target | Maximum | Deadline | Revenue (latest FY) | Net Income (latest FY) | File No. | Accession |",
            "|-------|------|--------|-----|-------|----------------|----------|-------|--------|---------|----------|---------------------|------------------------|----------|-----------|"
        );

        result.AppendRows(
            offerings,
            o =>
                $"| {o.FilingDate:yyyy-MM-dd} | {FormLabel(o)} | {MarkdownTable.EscapeCell(o.IssuerName, "-")} | {o.FilerCik ?? "-"} | {MarkdownTable.EscapeCell(o.StateOrCountry, "-")} | {MarkdownTable.EscapeCell(o.IntermediaryName, "-")} | {MarkdownTable.EscapeCell(SecurityLabel(o), "-")} | {Usd(o.Price)} | {Usd(o.TargetAmount)} | {Usd(o.MaximumAmount)} | {Day(o.Deadline)} | {Usd(o.MostRecentFiscalYear.Revenue)} | {Usd(o.MostRecentFiscalYear.NetIncome)} | {o.FileNumber ?? "-"} | {o.AccessionNumber} |"
        );

        result.AppendLine();
        result.AppendLine(ChainNote);

        var pagingNote = McpOutput.PagedTruncationNote(offerings.Count, totalCount, offset);
        if (pagingNote.Length > 0)
        {
            result.AppendLine();
            result.AppendLine(pagingNote);
        }

        return result.ToString();
    }

    // A withdrawn offering's latest notice still states its terms, so the withdrawal rides on its form.
    private static string FormLabel(CrowdfundingOffering offering) =>
        offering.WithdrawnOn is { } withdrawnOn
            ? $"{offering.FormType.DisplayName} (withdrawn {withdrawnOn:yyyy-MM-dd})"
            : offering.FormType.DisplayName;

    private static string SecurityLabel(CrowdfundingOffering offering) =>
        string.IsNullOrWhiteSpace(offering.SecurityDescription)
            ? offering.SecurityType
            : $"{offering.SecurityType}: {offering.SecurityDescription}";

    private static string Usd(decimal? amount) =>
        amount is { } value
            ? (value < 0 ? "-$" : "$")
                + Math.Abs(value).ToString("#,0.##", CultureInfo.InvariantCulture)
            : "-";

    private static string Day(DateOnly? day) =>
        day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-";
}
