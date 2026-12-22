using System.ComponentModel;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Prices.Mcp.Tools;

[McpServerToolType]
public class DividendTools
{
    private readonly CashDividendRepository _cashDividendRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly McpToolRunner _runner;
    private readonly IFiledDividendEvidence _filedDividends;

    // Optional: a host that resolves a retired US ticker reads its retired line's dividends, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // The filed-dividend evidence comes from the financial-facts module; a host without it marks
    // every empty answer, as before.
    public DividendTools(
        CashDividendRepository cashDividendRepository,
        EquityIssuerRepository commonStockRepository,
        ErrorManager errorManager,
        ILogger<DividendTools> logger,
        IFiledDividendEvidence filedDividends = null,
        IRetiredTickerSource retiredTickers = null
    )
    {
        _retiredTickers = retiredTickers;
        _cashDividendRepository = cashDividendRepository;
        _commonStockRepository = commonStockRepository;
        _filedDividends = filedDividends;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetDividendHistory", Title = "Dividend History", ReadOnly = true)]
    [Description(
        "Get the stored cash dividends of an exact stock or ETF listing, newest first. Each row gives the ex-dividend date and cash amount per share: in USD for a US listing, and in the listing's trading currency for a listing on another exchange (MIC:TICKER). Amounts are as the data source states them today: a dividend paid before a later split is normally restated to the post-split share count, so it can differ from the amount declared at the time. Date filters apply to the ex-dividend date. Future ex-dates can appear after a dividend is declared. Where the exchange classifies its payments, a row also names its kinds (such as dividend, interest on equity, amortization or capital reduction) and the part that returns capital: cash paid but no income, so leave it out of a yield or a yearly total. Each listing reports its own payments: a share class (BRK-A beside BRK-B) or a fund series sharing its trust's filer (SCHD beside FNDA) never inherits another listing's dividends."
    )]
    public Task<string> GetDividendHistory(
        [Description(
            "Listed stock or ETF ticker (e.g., AAPL, BRK-A, SCHD); a listing on another exchange is MIC:TICKER (XPAR:AIR)."
        )]
            string ticker,
        [Description("Optional earliest ex-dividend date in YYYY-MM-DD format.")]
            DateTime? startDate = null,
        [Description("Optional latest ex-dividend date in YYYY-MM-DD format.")]
            DateTime? endDate = null,
        [Description("Maximum number of records to return (default: 20, max: 500).")]
            int maxResults = 20,
        [Description("Number of newest matching records to skip for pagination (default: 0).")]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (startDate.HasValue && endDate.HasValue && startDate.Value > endDate.Value)
                {
                    return $"startDate {McpFormat.Invariant(startDate.Value, "yyyy-MM-dd")} is after endDate {McpFormat.Invariant(endDate.Value, "yyyy-MM-dd")} — swap the values.";
                }

                var (issuer, listing, label, venue, error, retired) = await ResolveDividendListing(
                    ticker
                );
                if (listing == null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, error);

                var start = startDate.HasValue
                    ? DateOnly.FromDateTime(startDate.Value)
                    : (DateOnly?)null;
                var end = endDate.HasValue ? DateOnly.FromDateTime(endDate.Value) : (DateOnly?)null;
                maxResults = McpLimit.Clamp(maxResults);
                offset = McpLimit.ClampOffset(offset);

                // A venue declares in its own currency; a US listing keeps its USD-only contract.
                var query = _cashDividendRepository.GetHistoryByListing(listing.Id, start, end);
                if (!venue)
                    query = query.Where(dividend => dividend.Currency == "USD");
                var total = await query.CountAsync();
                var dividends = await query.Skip(offset).Take(maxResults).ToListAsync();

                if (dividends.Count == 0)
                {
                    if (total > 0)
                        return McpOutput.PagedTruncationNote(0, total, offset);

                    if (await IsDividendGap(issuer, listing, venue, start.HasValue || end.HasValue))
                        AnswerOutcome.Mark(
                            AnswerOutcome.NoData,
                            EquityListingSymbol.Display(listing)
                        );
                    return retired.Lead(
                        start.HasValue || end.HasValue
                            ? $"No stored cash-dividend records match the ex-date range for {EquityListingSymbol.Display(listing)}."
                            : $"No cash-dividend records are stored for {EquityListingSymbol.Display(listing)}."
                    );
                }

                // Record and payment dates are stated only where the capturing source declares them,
                // so the columns appear only when a shown row carries one.
                var dated = dividends.Any(dividend =>
                    dividend.RecordDate.HasValue || dividend.PaymentDate.HasValue
                );
                // What each payment is appears only where a shown row's source classifies it; a return of capital
                // is stated beside the amount it is part of, since it is cash paid but no income.
                var classified = dividends.Any(dividend =>
                    dividend.Kinds != CashDividendKinds.None
                );
                // A payment no source states in the listing's currency shows the declared amount it was converted
                // from, so a converted amount never reads as a stated one.
                var converted = dividends.Any(dividend => dividend.ConvertedFromCurrency != null);
                var result = MarkdownTable.Start(
                    $"Cash dividends for {label} by ex-dividend date, newest first:",
                    (
                        dated
                            ? "Ex-Date | Record Date | Payment Date | Amount Per Share"
                            : "Ex-Date | Amount Per Share"
                    )
                        + (classified ? " | Kind | Of Which Return Of Capital" : "")
                        + (converted ? " | Converted From" : ""),
                    (
                        dated
                            ? "--------|-------------|--------------|-----------------"
                            : "--------|-----------------"
                    )
                        + (classified ? "|------|---------------------------" : "")
                        + (converted ? "|----------------" : "")
                );
                result.AppendRows(
                    dividends,
                    dividend =>
                    {
                        string Amount(decimal value) =>
                            venue
                                ? $"{McpFormat.PerShareAmount(value)} {dividend.Currency}"
                                : $"${McpFormat.PerShareAmount(value)}";
                        var amount = Amount(dividend.AmountPerShare);
                        var exDate = McpFormat.Invariant(dividend.ExDate, "yyyy-MM-dd");
                        var row = dated
                            ? $"{exDate} | {Day(dividend.RecordDate)} | {Day(dividend.PaymentDate)} | {amount}"
                            : $"{exDate} | {amount}";
                        if (classified)
                        {
                            var kinds = string.Join(
                                ", ",
                                CashDividendKindNames.Labels(dividend.Kinds)
                            );
                            var capital = dividend.ReturnOfCapitalPerShare is > 0
                                ? Amount(dividend.ReturnOfCapitalPerShare.Value)
                                : "-";
                            row = $"{row} | {(kinds.Length == 0 ? "-" : kinds)} | {capital}";
                        }
                        return converted ? $"{row} | {ConvertedFrom(dividend)}" : row;
                    }
                );
                if (converted)
                {
                    result.AppendLine();
                    result.AppendLine(
                        "A converted amount is the declared amount at the official exchange rate of the date shown, since no source states the payment in this currency; what a broker credited can differ by its exchange spread."
                    );
                }
                if (dividends.Any(dividend => dividend.ReturnOfCapitalPerShare is > 0))
                {
                    result.AppendLine();
                    result.AppendLine(
                        "A return of capital is cash paid to holders that is no income: leave it out of a dividend yield or a yearly dividend total."
                    );
                }

                var pagingNote = McpOutput.PagedTruncationNote(dividends.Count, total, offset);
                if (!string.IsNullOrEmpty(pagingNote))
                {
                    result.AppendLine();
                    result.AppendLine(pagingNote);
                }

                return retired.Lead(result.ToString());
            },
            "GetDividendHistory",
            $"ticker: {ticker}"
        );
    }

    private static string ConvertedFrom(CashDividend dividend) =>
        dividend.ConvertedFromCurrency == null
            ? "-"
            : $"{McpFormat.PerShareAmount(dividend.ConvertedFromAmountPerShare ?? 0m)} {dividend.ConvertedFromCurrency} at {McpFormat.Invariant(dividend.ConversionRate ?? 0m, "0.######")} ({Day(dividend.ConversionRateDate)})";

    private static string Day(DateOnly? date) =>
        date.HasValue ? McpFormat.Invariant(date.Value, "yyyy-MM-dd") : "";

    // Only a plain US miss names venue spellings; an ambiguous US ticker, which GetUsByTicker also answers with null,
    // keeps the bare reply.
    private async Task<string> NotFoundNamingVenues(string ticker)
    {
        var reply = McpToolExecutor.StockNotFound(ticker);
        var (_, usError) = await _commonStockRepository.ResolveByTicker(ticker);
        return usError == CommonStockRepositoryExtensions.NotFound(ticker)
            ? await _commonStockRepository.NameVenueSpellingsAfterUsMiss(ticker, reply)
            : reply;
    }

    // A bare ticker is the exact US listing; MIC:TICKER, or a provider suffix once the US lookup
    // misses, is one venue listing.
    // An empty answer is a gap in our data unless it is a date range that missed the listing's stored
    // dividends, or the company's own recent statements report no dividend on the common shares the
    // line trades. A line not known to trade them (a preferred series, a unit, a fund), a company with
    // no operating report on record, or no evidence reader leaves it a gap.
    private async Task<bool> IsDividendGap(
        EquityIssuer issuer,
        EquityListing listing,
        bool venue,
        bool ranged
    )
    {
        if (ranged)
        {
            var stored = _cashDividendRepository.GetHistoryByListing(listing.Id, null, null);
            if (!venue)
                stored = stored.Where(dividend => dividend.Currency == "USD");
            if (await stored.AnyAsync())
                return false;
        }
        if (_filedDividends == null)
            return true;
        // A US line is judged only when its own 12(b) registration names its symbol as common shares,
        // whatever kind it carries (most carry none); a venue line only when its regulator's record
        // gives ordinary shares.
        var kind = listing.Security?.SecurityType ?? EquitySecurityKind.Unknown;
        string usSymbol = null;
        if (venue)
        {
            if (kind != EquitySecurityKind.OrdinaryShare)
                return true;
        }
        else if (kind is EquitySecurityKind.Unknown or EquitySecurityKind.OrdinaryShare)
            usSymbol = listing.Ticker;
        else
            return true;
        var filed = await _filedDividends.Read(
            issuer.Id,
            usSymbol,
            DateOnly.FromDateTime(DateTime.UtcNow)
        );
        return filed != FiledDividends.NoneFiled;
    }

    private async Task<(
        EquityIssuer Issuer,
        EquityListing Listing,
        string Label,
        bool Venue,
        string Error,
        RetiredTickerMatch Retired
    )> ResolveDividendListing(string ticker)
    {
        if (!ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
        {
            var normalizedTicker = TickerNormalizer.NormalizeDashListed(ticker);
            if (normalizedTicker != null)
            {
                EquityIssuer stock = await _commonStockRepository.GetUsByTicker(normalizedTicker);
                var usListing = SecondaryTickerPolicy.ResolveExactUsListing(
                    stock,
                    normalizedTicker
                );
                if (usListing != null)
                {
                    // The filer's name can describe a different fund series, so only its presentation listing carries it.
                    var usLabel =
                        usListing.Id == stock.Presentation?.EquityListingId
                            ? $"{MarkdownTable.EscapeCell(stock.Name)} ({MarkdownTable.EscapeCell(usListing.Ticker)})"
                            : MarkdownTable.EscapeCell(usListing.Ticker);
                    return (stock, usListing, usLabel, false, null, null);
                }
            }
            // After a plain US miss the retired US line is tried before a provider suffix, as prices are.
            var retired = await _retiredTickers.AfterMiss(ticker, RetiredTickerRead.PriceHistory);
            if (retired?.Refusal != null)
                return (null, null, null, false, retired.Refusal, null);
            if (retired?.Listing != null)
                return (
                    retired.Stock,
                    retired.Listing,
                    $"{MarkdownTable.EscapeCell(retired.Stock.Name)} ({MarkdownTable.EscapeCell(retired.Listing.Ticker)})",
                    false,
                    null,
                    retired
                );
            if (ticker == null || !ticker.Contains('.'))
                return (null, null, null, false, await NotFoundNamingVenues(ticker), null);
        }

        var (venueStock, venue, error) = await _commonStockRepository.ResolveListing(ticker);
        if (venue == null)
            return (
                null,
                null,
                null,
                false,
                ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _)
                    ? error
                    : await NotFoundNamingVenues(ticker),
                null
            );
        return (
            venueStock,
            venue,
            $"{MarkdownTable.EscapeCell(venueStock.Name)} ({MarkdownTable.EscapeCell(EquityListingSymbol.Display(venue))})",
            true,
            null,
            null
        );
    }
}
