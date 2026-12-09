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
public class CrowdfundingTools
{
    private readonly CrowdfundingOfferingRepository _repository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly McpToolRunner _runner;

    public CrowdfundingTools(
        CrowdfundingOfferingRepository repository,
        EquityIssuerRepository issuerRepository,
        ErrorManager errorManager,
        ILogger<CrowdfundingTools> logger
    )
    {
        _repository = repository;
        _issuerRepository = issuerRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "SearchCrowdfundingOfferings",
        Title = "Search Crowdfunding Offerings (Form C)",
        ReadOnly = true
    )]
    [Description(
        "Search every SEC Regulation Crowdfunding offering (Form C, from May 2016) across all issuers, almost all of them private companies. Each row is one offering, identified by its SEC file number, showing its latest terms (the original Form C or its newest C/A amendment, so an amended offering is never counted twice): issuer, filer CIK, funding portal, security offered, price, target and maximum amounts, deadline (with the withdrawal day when the issuer withdrew it on Form C-W), state and filing date, newest first. Filter by issuer name or CIK, funding portal name or CIK, security type, issuer state, target amount range and filing dates. Use GetCrowdfundingOfferings with a CIK or file number for an offering's full history (progress updates, annual reports with financials, termination)."
    )]
    public Task<string> SearchCrowdfundingOfferings(
        [Description("Optional issuer name words, or an issuer CIK (e.g., \"Eliaz\" or 2042609)")]
            string query = null,
        [Description(
            "Optional funding portal (intermediary) name words or CIK (e.g., \"Wefunder\", \"StartEngine\", \"DealMaker\")"
        )]
            string fundingPortal = null,
        [Description(
            "Optional security type exactly as filed (e.g., \"Common Stock\", \"Preferred Stock\", \"Debt\", \"Other\")"
        )]
            string securityType = null,
        [Description("Optional issuer state or country code as EDGAR writes it (e.g., CA, NY, DE)")]
            string state = null,
        [Description("Optional minimum target offering amount in US dollars")]
            decimal? minTargetAmount = null,
        [Description("Optional maximum target offering amount in US dollars")]
            decimal? maxTargetAmount = null,
        [Description(
            "Optional earliest filing date of the offering's latest terms, ISO format yyyy-MM-dd"
        )]
            string fromDate = null,
        [Description(
            "Optional latest filing date of the offering's latest terms, ISO format yyyy-MM-dd"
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
                if (minTargetAmount > maxTargetAmount)
                    return "minTargetAmount must be at most maxTargetAmount.";

                var matches = _repository.SearchLatestOfferings(
                    new CrowdfundingOfferingFilter
                    {
                        Search = query,
                        FundingPortal = fundingPortal,
                        SecurityType = securityType,
                        State = state,
                        MinTargetAmount = minTargetAmount,
                        MaxTargetAmount = maxTargetAmount,
                        FromDate = range.From,
                        ToDate = range.To,
                    }
                );

                var total = await matches.CountAsync();
                if (total == 0)
                    return "No crowdfunding offerings match these filters.";

                offset = McpLimit.ClampOffset(offset);
                var offerings = await matches
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (offerings.Count == 0)
                    return McpOutput.PagedTruncationNote(0, total, offset);

                var result = MarkdownTable.Start(
                    $"Crowdfunding offerings (Regulation CF), latest terms of each offering, newest first ({total} {(total == 1 ? "match" : "matches")}):",
                    "| Filed | Form | Issuer | CIK | File No. | Funding Portal | Security | Price | Target | Maximum | Deadline | State |",
                    "|-------|------|--------|-----|----------|----------------|----------|-------|--------|---------|----------|-------|"
                );
                result.AppendRows(
                    offerings,
                    o =>
                        $"| {o.FilingDate:yyyy-MM-dd} | {o.FormType.DisplayName} | {Cell(o.IssuerName)} | {Cik(o.FilerCik)} | {Cell(o.FileNumber)} | {Cell(o.IntermediaryName)} | {Security(o)} | {Money(o.Price)} | {Money(o.TargetAmount)} | {Money(o.MaximumAmount)} | {Deadline(o)} | {Cell(o.StateOrCountry)} |"
                );

                var paging = McpOutput.PagedTruncationNote(offerings.Count, total, offset);
                if (paging.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(paging);
                }

                return result.ToString();
            },
            "SearchCrowdfundingOfferings",
            $"query: {query}, fundingPortal: {fundingPortal}, securityType: {securityType}, state: {state}, minTargetAmount: {minTargetAmount}, maxTargetAmount: {maxTargetAmount}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}"
        );
    }

    [McpServerTool(
        Name = "GetCrowdfundingOfferings",
        Title = "Crowdfunding Offering History (Form C)",
        ReadOnly = true
    )]
    [Description(
        "Get every SEC Regulation Crowdfunding notice of one issuer (by CIK or, for a listed company, its ticker) or of one offering (by its SEC file number, e.g. 020-37169), newest first: offering statements (C) and amendments (C/A) with their terms, progress updates (C-U) with the issuer's own update text, annual reports (C-AR) and the two fiscal years of financials each notice reports (total assets, cash, revenue, net income, employees), terminations of reporting (C-TR) and withdrawals (C-W). Amendments restate an offering, so take an offering's terms from its newest C or C/A and never sum amounts across its notices. Find CIKs and file numbers with SearchCrowdfundingOfferings."
    )]
    public Task<string> GetCrowdfundingOfferings(
        [Description("Issuer CIK, with or without leading zeros (e.g., 2042609)")]
            string cik = null,
        [Description("Ticker of a listed company that raised through crowdfunding")]
            string ticker = null,
        [Description("SEC file number of one offering (e.g., 020-37169)")] string fileNumber = null,
        [Description("Maximum number of notices to return (default: 50, clamped to 1-500)")]
            int maxResults = 50,
        [Description("Number of notices to skip before returning rows (default: 0)")] int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var selectors = new[] { cik, ticker, fileNumber }.Count(value =>
                    !string.IsNullOrWhiteSpace(value)
                );
                if (selectors != 1)
                    return "Pass exactly one of cik, ticker or fileNumber.";

                IQueryable<CrowdfundingOffering> query;
                string subject;
                if (!string.IsNullOrWhiteSpace(ticker))
                {
                    var (issuer, error) = await _issuerRepository.ResolveByTickerIncludingDelisted(
                        ticker
                    );
                    if (error != null)
                        return error;
                    query = _repository.GetByIssuerId(issuer.Id);
                    subject = $"{issuer.Name} ({ticker})";
                }
                else if (!string.IsNullOrWhiteSpace(cik))
                {
                    if (CrowdfundingOfferingRepository.PaddedCik(cik) == null)
                        return McpOutput.InvalidArgument("cik", cik, "a numeric SEC CIK");
                    query = _repository.GetByFilerCik(cik);
                    subject = $"CIK {cik.Trim()}";
                }
                else
                {
                    query = _repository.GetByFileNumber(fileNumber.Trim());
                    subject = $"offering {fileNumber.Trim()}";
                }

                var total = await query.CountAsync();
                if (total == 0)
                    return $"No crowdfunding notices found for {subject}.";

                offset = McpLimit.ClampOffset(offset);
                var notices = await query
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (notices.Count == 0)
                    return McpOutput.PagedTruncationNote(0, total, offset);

                var latest = notices[0];
                var result = MarkdownTable.Start(
                    $"Crowdfunding notices (Regulation CF) for {subject}, newest first:",
                    $"Issuer: {latest.IssuerName ?? "-"} (CIK {Cik(latest.FilerCik)}) — {Organization(latest)}",
                    "| Filed | Form | File No. | Funding Portal | Security | Price | Target | Maximum | Deadline | Employees | Total Assets | Revenue | Net Income | Note | Accession |",
                    "|-------|------|----------|----------------|----------|-------|--------|---------|----------|-----------|--------------|---------|------------|------|-----------|"
                );
                result.AppendRows(
                    notices,
                    n =>
                        $"| {n.FilingDate:yyyy-MM-dd} | {n.FormType.DisplayName} | {Cell(n.FileNumber)} | {Cell(n.IntermediaryName)} | {Security(n)} | {Money(n.Price)} | {Money(n.TargetAmount)} | {Money(n.MaximumAmount)} | {Deadline(n)} | {McpFormat.OrDash(n.EmployeeCount, "N0")} | {Money(n.TotalAssets)} | {Money(n.Revenue)} | {Money(n.NetIncome)} | {Note(n)} | {n.AccessionNumber} |"
                );
                result.AppendLine();
                result.AppendLine(
                    "_Financials are the most recent fiscal year each notice reports. A C/A restates its offering: an offering's terms are those of its newest C or C/A._"
                );

                var paging = McpOutput.PagedTruncationNote(notices.Count, total, offset);
                if (paging.Length > 0)
                    result.AppendLine(paging);

                return result.ToString();
            },
            "GetCrowdfundingOfferings",
            $"cik: {cik}, ticker: {ticker}, fileNumber: {fileNumber}, offset: {offset}"
        );
    }

    private static string Organization(CrowdfundingOffering notice)
    {
        var parts = new[]
        {
            notice.LegalForm,
            notice.Jurisdiction == null ? null : $"organized in {notice.Jurisdiction}",
            notice.DateOrganized?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) is { } date
                ? $"on {date}"
                : null,
            notice.City == null ? null : $"based in {notice.City}, {notice.StateOrCountry}",
            notice.Website,
        }.Where(part => !string.IsNullOrWhiteSpace(part));
        return string.Join(", ", parts);
    }

    private static string Note(CrowdfundingOffering notice)
    {
        var text =
            notice.ProgressUpdate
            ?? notice.AmendmentDescription
            ?? (
                notice.ReportPeriod is { } period
                    ? $"Annual report for the year ended {period:yyyy-MM-dd}"
                    : null
            );
        if (text == null)
            return "-";
        return Cell(text.Length > 200 ? text[..200] + "…" : text);
    }

    private static string Security(CrowdfundingOffering offering) =>
        Cell(
            offering.SecurityDescription == null
                ? offering.SecurityType
                : $"{offering.SecurityType}: {offering.SecurityDescription}"
        );

    internal static string Money(decimal? amount) =>
        amount is { } value
            ? (value < 0 ? "-$" : "$")
                + Math.Abs(value).ToString("#,0.##", CultureInfo.InvariantCulture)
            : "-";

    // A withdrawn offering keeps its deadline beside the day it was withdrawn, so it never reads as open.
    private static string Deadline(CrowdfundingOffering offering) =>
        offering.WithdrawalDate is { } withdrawn
            ? $"{Date(offering.Deadline)} (withdrawn {Date(withdrawn)})"
            : Date(offering.Deadline);

    private static string Date(DateOnly? date) =>
        date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-";

    internal static string Cik(string paddedCik) => paddedCik?.TrimStart('0') ?? "-";

    internal static string Cell(string value) => MarkdownTable.EscapeCell(value, "-");
}
