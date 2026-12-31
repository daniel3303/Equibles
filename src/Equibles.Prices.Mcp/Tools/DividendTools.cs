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
using Equibles.Prices.Mcp.Captures;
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

    // Optional: a host that knows which payments are regular or special gets both columns, always.
    private readonly IDividendTypeReader _dividendTypes;

    // The filed-dividend evidence comes from the financial-facts module; a host without it marks
    // every empty answer, as before.
    public DividendTools(
        CashDividendRepository cashDividendRepository,
        EquityIssuerRepository commonStockRepository,
        ErrorManager errorManager,
        ILogger<DividendTools> logger,
        IFiledDividendEvidence filedDividends = null,
        IRetiredTickerSource retiredTickers = null,
        IDividendTypeReader dividendTypes = null
    )
    {
        _dividendTypes = dividendTypes;
        _retiredTickers = retiredTickers;
        _cashDividendRepository = cashDividendRepository;
        _commonStockRepository = commonStockRepository;
        _filedDividends = filedDividends;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetDividendHistory", Title = "Dividend History", ReadOnly = true)]
    [Description(
        "Get the stored cash dividends of a stock or ETF listing, newest first: ex-date and amount per share, in USD for US listings or the local trading currency for MIC:TICKER. Known distributions in shares appear separately at their reported value and are excluded from cash. Amounts with payment form unconfirmed remain as reported. Exclude both shares and any return of capital from dividend income and yield. Earlier payments are normally restated for later splits and can differ from the original declaration. Future ex-dates can appear. Each listing reports only its own payments, even for share classes or funds sharing a filer."
    )]
    public Task<string> GetDividendHistory(
        [Description(
            "Stock or ETF ticker (AAPL, BRK-A, SCHD), MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID"
        )]
            string ticker,
        [Description("Earliest ex-dividend date, YYYY-MM-DD")] DateTime? startDate = null,
        [Description("Latest ex-dividend date, YYYY-MM-DD")] DateTime? endDate = null,
        [Description("Dividends to return (default 20, max 500)")] int maxResults = 20,
        [Description("Dividends to skip, for paging")] int offset = 0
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
                if (retired?.Days is { } days)
                    query = days.Own(query, dividend => dividend.ExDate);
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
                var shares = dividends.Any(dividend => dividend.InKindPerShare > 0m);
                var unconfirmed = dividends.Any(dividend => dividend.InKindPerShare == null);
                var types = await ReadTypes(listing.Id, dividends);
                var amountHeader = unconfirmed ? "Amount Per Share" : "Cash Per Share";
                var result = MarkdownTable.Start(
                    $"Dividend history for {label} by ex-dividend date, newest first:",
                    (dated ? "Ex-Date | Record Date | Payment Date | " : "Ex-Date | ")
                        + amountHeader
                        + (shares ? " | Value In Shares Per Share" : "")
                        + (types != null ? " | Type | Of Which Special" : "")
                        + (classified ? " | Kind | Of Which Return Of Capital" : "")
                        + (converted ? " | Converted From" : ""),
                    (
                        dated
                            ? "--------|-------------|--------------|-----------------"
                            : "--------|-----------------"
                    )
                        + (shares ? "|---------------------------" : "")
                        + (types != null ? "|------|-----------------" : "")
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
                        var amount = Amount(
                            dividend.AmountPerShare - (dividend.InKindPerShare ?? 0m)
                        );
                        if (shares)
                            amount +=
                                " | "
                                + (
                                    dividend.InKindPerShare is { } value
                                        ? Amount(value)
                                        : "unconfirmed"
                                );
                        else if (unconfirmed && dividend.InKindPerShare != null)
                            amount += " (cash)";
                        var exDate = McpFormat.Invariant(dividend.ExDate, "yyyy-MM-dd");
                        var row = dated
                            ? $"{exDate} | {Day(dividend.RecordDate)} | {Day(dividend.PaymentDate)} | {amount}"
                            : $"{exDate} | {amount}";
                        if (types != null)
                        {
                            var stated = types[dividend.Id];
                            var special = stated.SpecialAmountPerShare is { } part
                                ? Amount(part)
                                : "-";
                            row = $"{row} | {stated.Type} | {special}";
                        }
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
                if (types != null)
                    result.AppendLine(
                        "\nRegular is part of the payer's normal schedule and its amount can vary. Mixed is a regular and a special payment on one ex-date. Unknown means no source settles it: never read it as regular."
                    );
                if (shares)
                    result.AppendLine(
                        "\nThe first amount is cash where the payment form is known. The value in shares is separate and does not count as dividend income."
                    );
                if (unconfirmed)
                    result.AppendLine(
                        shares
                            ? "\nAmounts with payment form unconfirmed are shown as reported."
                            : "\nAmounts are shown as reported, with payment form unconfirmed unless marked as cash."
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

                McpResultCapture.Record(
                    new DividendHistoryCapture(
                        listing.Id,
                        EquityListingSymbol.Display(listing),
                        label,
                        venue,
                        dividends,
                        total,
                        offset,
                        start,
                        end,
                        retired?.Note,
                        types
                    )
                );

                return retired.Lead(result.ToString());
            },
            "GetDividendHistory",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // The type of every payment shown, unknown where the reader leaves one out; null without a reader.
    private async Task<IReadOnlyDictionary<Guid, StatedDividendType>> ReadTypes(
        Guid listingId,
        List<CashDividend> dividends
    )
    {
        if (_dividendTypes == null)
            return null;
        var stated = await _dividendTypes.Read(
            listingId,
            [
                .. dividends.Select(dividend => new DividendTypePayment(
                    dividend.Id,
                    dividend.ExDate,
                    dividend.Currency,
                    dividend.AmountPerShare
                )),
            ]
        );
        return dividends.ToDictionary(
            dividend => dividend.Id,
            dividend => stated.GetValueOrDefault(dividend.Id, StatedDividendType.Unknown)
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
                        usListing.Id == UsEquityDirectory.MainLine(stock)?.Id
                            ? $"{MarkdownTable.EscapeCell(stock.Name)} ({MarkdownTable.EscapeCell(usListing.Ticker)})"
                            : MarkdownTable.EscapeCell(usListing.Ticker);
                    return (stock, usListing, usLabel, false, null, null);
                }
            }
            // After a plain US miss the retired US line is tried before a provider suffix, as prices are.
            var retired = await _retiredTickers.AfterMiss(
                _commonStockRepository,
                ticker,
                RetiredTickerRead.PriceHistory
            );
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
