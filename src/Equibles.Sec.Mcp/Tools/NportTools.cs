using System.ComponentModel;
using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Contracts;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

[McpServerToolType]
public class NportTools
{
    private readonly NportFilingRepository _nportRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly McpToolRunner _runner;

    // Optional: a deployment holding other countries' fund portfolios reads a listing outside the US through it.
    private readonly IListingFundOwnerSource _listingSource;

    public NportTools(
        NportFilingRepository nportRepository,
        EquityIssuerRepository commonStockRepository,
        ErrorManager errorManager,
        ILogger<NportTools> logger,
        IListingFundOwnerSource listingSource = null
    )
    {
        _listingSource = listingSource;
        _nportRepository = nportRepository;
        _commonStockRepository = commonStockRepository;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    // A series whose most recent NPORT-P is older than this has stopped filing (liquidated or
    // merged — the form is due 60 days after each fiscal quarter, so 18 months is generous
    // even across staggered fiscal calendars) and must not count as a CURRENT holder.
    private static readonly TimeSpan CurrentHolderRecencyFloor = TimeSpan.FromDays(548);

    [McpServerTool(Name = "GetFundsHoldingStock", Title = "Funds Holding a Stock", ReadOnly = true)]
    [Description(
        "Get the funds holding an exact stock or ETF listing, largest positions first. A US ticker reads SEC Form NPORT-P: the listed security's authoritative CUSIP is matched against the holding rows on each registered fund series' (mutual funds and ETFs) most recent report (series that stopped filing more than 18 months ago are excluded), so an exited position never shows as current; each row gives the registrant and series, the reporting period, the position size, its U.S.-dollar value, its share of the fund's net assets and the payoff profile (Long/Short). MIC:TICKER outside the US reads the fund regimes the server covers for that listing, US funds' NPORT-P positions in its shares matched by ISIN among them, each in its own section with its own currency and date, never added together, and says so where none is. Report dates differ per fund (each files on its own calendar), so values are as of each row's date and cross-row totals mix as-of dates."
    )]
    public Task<string> GetFundsHoldingStock(
        [Description(
            "Listed security ticker (e.g., AAPL, VOO), or MIC:TICKER (e.g., XTSE:RY, XSTO:VOLV-B) for a listing outside the US"
        )]
            string ticker,
        [Description(
            "Maximum number of fund positions to return, largest first (default: 20, clamped to 1-500)"
        )]
            int maxResults = 20,
        [Description(
            "Optional registrant or series name filter (case-insensitive contains, e.g. 'Vanguard') — reaches positions beyond the largest 500"
        )]
            string registrantOrSeries = null,
        [Description(
            "Number of matching fund positions to skip before returning rows (default: 0)"
        )]
            int offset = 0,
        [Description(
            "Outside the US only: quarter end in YYYY-MM-DD (e.g. 2026-06-30) of a fund regime read one quarter at a time, leaving out the regimes that read each fund's newest report; omit for each fund's newest report"
        )]
            string periodEnd = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                DateOnly? quarter = null;
                if (!string.IsNullOrWhiteSpace(periodEnd))
                {
                    if (
                        !DateOnly.TryParseExact(
                            periodEnd.Trim(),
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out var parsed
                        )
                        || parsed.Month % 3 != 0
                        || parsed.Day != DateTime.DaysInMonth(parsed.Year, parsed.Month)
                    )
                        return McpOutput.InvalidArgument(
                            "periodEnd",
                            periodEnd,
                            "a calendar quarter end in YYYY-MM-DD, such as 2026-06-30"
                        );
                    quarter = parsed;
                }

                IQueryable<NportHolding> holdings = null;
                string safeTicker = null;
                EquityIssuer stock = null;
                EquityListing venue = null;
                if (EquityListingSymbol.TryParse(ticker, out _, out _))
                {
                    (stock, venue, var venueError) = await _commonStockRepository.ResolveListing(
                        ticker
                    );
                    if (venue == null)
                        return MarkdownText(venueError);
                }

                if (venue == null)
                {
                    string stockError;
                    (stock, stockError) = await _commonStockRepository.ResolveByTicker(ticker);
                    if (stockError != null)
                    {
                        (stock, venue, _) = await _commonStockRepository.ResolveSuffixAfterUsMiss(
                            ticker,
                            stockError
                        );
                        if (venue == null)
                            return MarkdownText(stockError);
                    }
                    else
                    {
                        if (quarter != null)
                            return "periodEnd reads a fund regime read one quarter at a time, which covers listings outside the US; a US listing reads each fund series' most recent Form NPORT-P, so leave periodEnd out.";
                        var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);
                        safeTicker = MarkdownText(listedTicker);

                        if (!await _nportRepository.HasCusipIdentity(stock, listedTicker))
                            return await WithListingsElsewhere(
                                stock,
                                $"No CUSIP is on record for {safeTicker}, so its fund ownership cannot be resolved from Form NPORT-P reports."
                            );
                        holdings = _nportRepository.GetHoldingsByListingCusip(stock, listedTicker);
                    }
                }

                // A listing outside the US reads the host's fund regimes when it registers a source; without one, US funds'
                // Form NPORT-P positions in its shares, matched by the ISIN they report.
                if (venue != null)
                {
                    safeTicker = MarkdownText(EquityListingSymbol.Display(venue));
                    if (_listingSource != null)
                        return await _listingSource.Read(
                            new ListingFundOwnerQuery(
                                stock,
                                venue,
                                EquityListingSymbol.Display(venue),
                                McpLimit.Clamp(maxResults),
                                McpLimit.ClampOffset(offset),
                                string.IsNullOrWhiteSpace(registrantOrSeries)
                                    ? null
                                    : registrantOrSeries.Trim(),
                                quarter
                            )
                        );
                    if (quarter != null)
                        return $"periodEnd reads a fund regime read one quarter at a time, and this server holds none for {safeTicker}; leave periodEnd out to read Form NPORT-P.";
                    if (string.IsNullOrWhiteSpace(venue.Security.Isin))
                        return $"No ISIN is on record for {safeTicker}, so its fund ownership cannot be resolved from Form NPORT-P reports.";
                    holdings = _nportRepository.GetHoldingsByIsin(venue.Security.Isin);
                }

                var recencyFloor = DateOnly.FromDateTime(
                    DateTime.UtcNow - CurrentHolderRecencyFloor
                );
                var currentPositions = holdings.Join(
                    _nportRepository.GetLatestPerSeries(recencyFloor),
                    h => h.NportFilingId,
                    f => f.Id,
                    (h, f) =>
                        new
                        {
                            h.Id,
                            f.RegistrantName,
                            f.SeriesName,
                            f.ReportPeriodDate,
                            h.Balance,
                            h.Units,
                            h.ValueUsd,
                            h.PercentValue,
                            h.PayoffProfile,
                        }
                );

                if (!string.IsNullOrWhiteSpace(registrantOrSeries))
                {
                    var pattern = LikePattern.Contains(registrantOrSeries.Trim());
                    currentPositions = currentPositions.Where(p =>
                        (
                            p.RegistrantName != null
                            && EF.Functions.ILike(p.RegistrantName, pattern, LikePattern.EscapeChar)
                        )
                        || (
                            p.SeriesName != null
                            && EF.Functions.ILike(p.SeriesName, pattern, LikePattern.EscapeChar)
                        )
                    );
                }

                var totalCount = await currentPositions.CountAsync();
                if (totalCount == 0)
                {
                    if (!string.IsNullOrWhiteSpace(registrantOrSeries))
                        return $"No current position in {safeTicker} for a fund matching '{MarkdownText(registrantOrSeries)}' matched the ingested latest Form NPORT-P reports. This is a dataset coverage result, not evidence that no fund reports one.";
                    var none =
                        $"No current position in {safeTicker} matched the ingested latest Form NPORT-P reports. This is a dataset coverage result, not evidence that no fund reports one.";
                    return venue == null ? await WithListingsElsewhere(stock, none) : none;
                }

                offset = McpLimit.ClampOffset(offset);
                var positions = await currentPositions
                    .OrderByDescending(p => p.ValueUsd)
                    .ThenBy(p => p.Id)
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (positions.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {totalCount} current fund positions match; lower offset.";

                var filterLabel = string.IsNullOrWhiteSpace(registrantOrSeries)
                    ? ""
                    : $" matching '{MarkdownText(registrantOrSeries)}'";
                var result = MarkdownTable.Start(
                    $"Funds holding {safeTicker} on each series' most recent Form NPORT-P — "
                        + $"{totalCount} current fund positions{filterLabel}, showing rows "
                        + $"{offset + 1}-{offset + positions.Count} by value. "
                        + "Report dates differ per series (each fund's own fiscal quarter):",
                    "| Registrant | Series | Report Date | Balance | Units | Value (USD) | % Net Assets | Long/Short |",
                    "|------------|--------|-------------|---------|-------|-------------|--------------|------------|"
                );

                result.AppendRows(
                    positions,
                    p =>
                        $"| {MarkdownText(p.RegistrantName) ?? "-"} | {MarkdownText(p.SeriesName) ?? "-"} | {p.ReportPeriodDate:yyyy-MM-dd} | {FormatAmount(p.Balance)} | {MarkdownText(NportCodes.Unit(p.Units))} | ${FormatAmount(p.ValueUsd)} | {FormatPercent(p.PercentValue)} | {MarkdownText(p.PayoffProfile) ?? "-"} |"
                );

                var pagingNote = McpOutput.PagedTruncationNote(positions.Count, totalCount, offset);
                if (pagingNote.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(pagingNote);
                }

                return result.ToString();
            },
            "GetFundsHoldingStock",
            $"ticker: {ticker}, registrantOrSeries: {registrantOrSeries}, offset: {offset}, periodEnd: {periodEnd}"
        );
    }

    // A company listed outside the US too may have funds report holding it only there: a US read with no positions ends
    // with the host's sentence naming those listings, from the listing registry.
    private async Task<string> WithListingsElsewhere(EquityIssuer stock, string answer)
    {
        if (_listingSource == null || stock == null)
            return answer;
        var elsewhere = await _listingSource.ListingsElsewhere(stock);
        return string.IsNullOrWhiteSpace(elsewhere) ? answer : $"{answer} {elsewhere}";
    }

    private static string FormatAmount(decimal value) => McpFormat.Invariant(value, "N2");

    private static string FormatPercent(decimal value) => McpFormat.Invariant(value, "N2") + "%";

    private static string MarkdownText(string value) =>
        value == null ? null : MarkdownTable.EscapeCell(value).Trim();
}
