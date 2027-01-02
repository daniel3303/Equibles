using System.ComponentModel;
using System.Globalization;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Captures;
using Equibles.InsiderTrading.Mcp.Contracts;
using Equibles.InsiderTrading.Mcp.Models;
using Equibles.InsiderTrading.Mcp.Paging;
using Equibles.InsiderTrading.Mcp.Totals;
using Equibles.InsiderTrading.Repositories;
using Equibles.InsiderTrading.Repositories.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.InsiderTrading.Mcp.Tools;

[McpServerToolType]
public class InsiderTradingTools
{
    private readonly InsiderTransactionRepository _transactionRepository;
    private readonly InsiderOwnerRepository _ownerRepository;
    private readonly Form144FilingRepository _form144Repository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly IListingInsiderSource _listingSource;
    private readonly IDisplayNameSource _displayNameSource;
    private readonly McpToolRunner _runner;

    public InsiderTradingTools(
        InsiderTransactionRepository transactionRepository,
        InsiderOwnerRepository ownerRepository,
        Form144FilingRepository form144Repository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<InsiderTradingTools> logger,
        IListingInsiderSource listingSource = null,
        IDisplayNameSource displayNameSource = null
    )
    {
        _transactionRepository = transactionRepository;
        _ownerRepository = ownerRepository;
        _form144Repository = form144Repository;
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
        _listingSource = listingSource;
        _displayNameSource = displayNameSource;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    // User-facing labels accepted by the transactionType argument. Buy/Sell alias the
    // Purchase/Sale codes because those are the labels the table renders; Holding is
    // deliberately absent — position snapshots are excluded from transaction lists
    // (see ExcludeHoldings).
    private static readonly Dictionary<string, TransactionCode> TransactionTypeAliases = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["Buy"] = TransactionCode.Purchase,
        ["Purchase"] = TransactionCode.Purchase,
        ["Sell"] = TransactionCode.Sale,
        ["Sale"] = TransactionCode.Sale,
        ["Award"] = TransactionCode.Award,
        ["Conversion"] = TransactionCode.Conversion,
        ["Exercise"] = TransactionCode.Exercise,
        ["TaxPayment"] = TransactionCode.TaxPayment,
        ["Tax Payment"] = TransactionCode.TaxPayment,
        ["Expiration"] = TransactionCode.Expiration,
        ["Gift"] = TransactionCode.Gift,
        ["Inheritance"] = TransactionCode.Inheritance,
        ["Discretionary"] = TransactionCode.Discretionary,
        ["Other"] = TransactionCode.Other,
    };

    private const string AcceptedTransactionTypes =
        "Buy, Sell, Award, Conversion, Exercise, TaxPayment, Expiration, Gift, Inheritance, Discretionary, Other";

    [McpServerTool(
        Name = "GetInsiderTransactions",
        Title = "Insider Transactions (Forms 4/5)",
        ReadOnly = true
    )]
    [Description(
        "Get a stock's insider transactions, newest first. A US ticker reads SEC Forms 4 and 5 (Form 3 supplies initial ownership, not a transaction); MIC:TICKER outside the US reads the insider regimes covered for that listing, and says so where none is. SEC Type is the transaction code: 'Buy'/'Sell' are open-market purchases/sales only, while Award, Exercise/Conversion (code M, mostly option exercises; filter value Conversion), Exercise (code X), Tax Payment, Expiration, Gift, Inheritance, Discretionary and Other are pay or derivative mechanics, not conviction trades. 10b5-1 is the filing's one plan checkbox, not a mark on a trade ('-' = predates the 2023 box). Filed is the day the form reached the SEC. Shares/Price/Value are as filed; Owned After is the balance after the trade on today's split basis, per security, ownership form and Holding (the trust, LLC or fund an indirect row is held through). Totals by type of all matches stand above the rows. Continue at the offset each answer states."
    )]
    public Task<string> GetInsiderTransactions(
        [Description(
            "Stock ticker, e.g. AAPL, MIC:TICKER for a non-US listing (XTSE:RY), or a US listing's ID"
        )]
            string ticker,
        [Description(
            "Transactions per page (default 50; clamped to 1-500). A page ends on a whole trade day, so it can run up to 200 rows over"
        )]
            int maxResults = 50,
        [Description("First transaction date, YYYY-MM-DD")] string fromDate = null,
        [Description("Last transaction date, YYYY-MM-DD")] string toDate = null,
        [Description(
            "One type: Buy, Sell, Award, Conversion (SEC code M, option exercises included), Exercise (code X), TaxPayment, Expiration, Gift, Inheritance, Discretionary or Other; omit for all"
        )]
            string transactionType = null,
        [Description(
            "Only insiders whose SEC-filed name contains every word given, any case ('Huang')"
        )]
            string insiderName = null,
        [Description(
            "Transactions to skip; pass the offset the previous answer states. A page asked inside a trade day already finished starts after that day"
        )]
            int offset = 0,
        [Description(
            "Outside the US: read the regime's monthly totals per reporting body instead of transactions, paged by maxResults and offset (default false)"
        )]
            bool monthlyTotals = false
    )
    {
        return _runner.Execute(
            async () =>
            {
                // A listing outside the US files no Form 4: MIC:TICKER, or a provider suffix after a plain US miss,
                // reads the insider regimes the host covers for that listing.
                if (ListingSymbolResolutionExtensions.TryParseCallerVenue(ticker, out _, out _))
                {
                    var (issuer, venue, venueError) = await _commonStockRepository.ResolveListing(
                        ticker
                    );
                    if (venue == null)
                    {
                        // The miss is this call's final answer, so its outcome is marked here.
                        return McpToolExecutor.MarkTickerResolutionError(ticker, venueError);
                    }
                    return await ReadListing(
                        issuer,
                        venue,
                        maxResults,
                        fromDate,
                        toDate,
                        transactionType,
                        insiderName,
                        offset,
                        monthlyTotals
                    );
                }

                var (stock, stockError) =
                    await _commonStockRepository.ResolveCompanyHistoryIncludingDelisted(ticker);
                if (stockError != null)
                {
                    var suffixed = await _commonStockRepository.ResolveSuffixAfterUsMiss(
                        ticker,
                        stockError
                    );
                    return suffixed.Venue == null
                        ? McpToolExecutor.MarkTickerResolutionError(ticker, stockError)
                        : await ReadListing(
                            suffixed.Stock,
                            suffixed.Venue,
                            maxResults,
                            fromDate,
                            toDate,
                            transactionType,
                            insiderName,
                            offset,
                            monthlyTotals
                        );
                }
                if (monthlyTotals)
                    return MonthlyTotalsOutsideUsOnly;

                maxResults = McpLimit.Clamp(maxResults);
                offset = McpLimit.ClampOffset(offset);

                var query = _transactionRepository
                    .GetByIssuerIdWithOwner((stock).Id)
                    .ExcludeHoldings()
                    .ExcludeRepeatedReports()
                    // Degenerate rows (zero shares AND zero resulting balance — e.g. a Form 3
                    // filed by an insider owning nothing) carry no information and would burn
                    // maxResults slots.
                    .Where(t => t.Shares != 0 || t.SharesOwnedAfter != 0);

                var filtered = false;
                DateOnly? fromDay = null;
                DateOnly? toDay = null;
                if (!string.IsNullOrWhiteSpace(fromDate))
                {
                    if (!McpOutput.TryParseDate(fromDate, out var from))
                        return McpOutput.InvalidArgument("fromDate", fromDate, "yyyy-MM-dd");
                    fromDay = DateOnly.FromDateTime(from);
                    filtered = true;
                }

                if (!string.IsNullOrWhiteSpace(toDate))
                {
                    if (!McpOutput.TryParseDate(toDate, out var to))
                        return McpOutput.InvalidArgument("toDate", toDate, "yyyy-MM-dd");
                    toDay = DateOnly.FromDateTime(to);
                    filtered = true;
                }

                if (fromDay is { } parsedFrom && toDay is { } parsedTo && parsedFrom > parsedTo)
                    return "fromDate must be on or before toDate.";
                if (fromDay is { } earliestDay)
                    query = query.Where(t => t.TransactionDate >= earliestDay);
                if (toDay is { } latestDay)
                    query = query.Where(t => t.TransactionDate <= latestDay);

                if (!string.IsNullOrWhiteSpace(transactionType))
                {
                    if (!TransactionTypeAliases.TryGetValue(transactionType.Trim(), out var code))
                        return McpOutput.InvalidArgument(
                            "transactionType",
                            transactionType,
                            AcceptedTransactionTypes
                        );
                    query = query.Where(t => t.TransactionCode == code);
                    filtered = true;
                }

                if (!string.IsNullOrWhiteSpace(insiderName))
                {
                    // This transaction-filter parameter deliberately keeps partial-name
                    // contains semantics; SearchInsiders is the stricter whole-word discovery
                    // surface and returns the filed name callers can pass here.
                    foreach (
                        var token in insiderName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    )
                    {
                        var pattern = LikePattern.Contains(token);
                        query = query.Where(t =>
                            EF.Functions.ILike(t.InsiderOwner.Name, pattern, LikePattern.EscapeChar)
                        );
                    }
                    filtered = true;
                }

                // A fund and its general partner each report one open-market trade; it is listed
                // once. Grants and other codes keep every row, since separate insiders' equal awards
                // match on every field. The filters come first, so asking for the fund by name still
                // finds its report.
                query = query.ExcludeRelatedOwnerOpenMarketDuplicates();

                // One snapshot, so a price corrected between two reads cannot leave the totals
                // disagreeing with the rows; untracked, so no row comes from an earlier read.
                var matching = query.AsNoTracking();
                var (totals, page, holdings) = await _transactionRepository.ReadInOneSnapshot(
                    async _ =>
                    {
                        var sums = await InsiderTransactionTotals.Read(matching);
                        var rowsRead = await InsiderTransactionPages.Read(
                            matching,
                            offset,
                            maxResults
                        );
                        return (sums, rowsRead, await Holdings(stock.Id, rowsRead.Rows));
                    }
                );
                var total = totals.Matching;
                var transactions = page.Rows;

                // An offset inside a day an earlier page finished owns no day of its own; the
                // next page starts after that day, never at a lower offset.
                if (transactions.Count == 0 && page.FinishedDay is { } passedDay)
                {
                    var company = CompanyNameOf(stock);
                    var names = await McpDisplayNames.Resolve(_displayNameSource, [company]);
                    return $"Recent insider transactions for {names.Name(company)} ({UsEquityDirectory.MainLine(stock).Ticker}):\n"
                        + $"_Rows {offset + 1}-{Math.Min(offset + maxResults, total)} fall inside {passedDay:yyyy-MM-dd}, a trade day an earlier page shows whole; "
                        + (
                            page.Start < total
                                ? $"pass offset={page.Start} to continue._"
                                : "no later transactions match._"
                        );
                }
                if (transactions.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {total} insider transactions match; lower offset.";
                if (transactions.Count == 0)
                {
                    var none = filtered
                        ? $"No insider transactions found for {UsEquityDirectory.MainLine(stock).Ticker} matching the given filters."
                        : $"No insider transactions found for {UsEquityDirectory.MainLine(stock).Ticker}.";
                    // A company listed outside the US too may report its insiders only there: point to those listings.
                    var elsewhere =
                        _listingSource == null
                            ? null
                            : await _listingSource.ListingsElsewhere(stock);
                    return string.IsNullOrWhiteSpace(elsewhere) ? none : $"{none} {elsewhere}";
                }

                // Each row is an as-filed record: the per-row Shares, Price, and Value stay
                // exactly as reported so Shares × Price = Value holds within the row (the total
                // value is split-invariant, and a filed quantity is only ever read next to its
                // own price/value — never compared across dates). Only the running
                // post-transaction balance (Owned After) is compared across dates and insiders,
                // so it alone is restated onto today's split basis.
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                splits = ShareCountSplitScope.ForListedSeries(
                    splits,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    UsEquityDirectory.MainLine(stock).Ticker
                );

                var companyName = CompanyNameOf(stock);
                var displayNames = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    transactions.Select(t => OwnerNameOf(t.InsiderOwner)).Append(companyName)
                );
                var sb = new StringBuilder();
                sb.AppendLine(
                    $"Recent insider transactions for {displayNames.Name(companyName)} ({UsEquityDirectory.MainLine(stock).Ticker}):"
                );
                sb.AppendLine(
                    $"Showing transactions {page.Start + 1}-{page.Start + transactions.Count} of {total}"
                );
                sb.AppendLine(
                    "_Shares/Price/Value are as filed; Owned After is the post-transaction balance restated onto today's split basis. Security is the filed security title (kind when the filing names none) — balances are tracked per security, ownership form and holding (see Security/Ownership/Holding), not as one running total per insider, so an issuer with several listed securities (e.g. ordinary shares and ADS) shows separate balances. Holding is the vehicle an indirect row is held through as filed, such as a trust, with the footnotes or place telling apart balances filed under one name; '-' when none is named. 10b5-1 '-' means the filing predates the 2023 checkbox. A page holds whole trade days._"
                );
                if (page.FinishedDay is { } finishedDay)
                    sb.AppendLine(
                        $"_Rows {offset + 1}-{page.Start} finish {finishedDay:yyyy-MM-dd}, a trade day an earlier page shows whole._"
                    );
                var running = new List<string>();
                if (page.StartsMidDay)
                    running.Add(
                        $"{transactions[0].TransactionDate:yyyy-MM-dd} began on an earlier page"
                    );
                if (page.EndsMidDay)
                    running.Add(
                        $"{transactions[^1].TransactionDate:yyyy-MM-dd} continues on the next"
                    );
                if (running.Count > 0)
                    sb.AppendLine(
                        $"_{string.Join(" and ", running)}: a trade day longer than {InsiderTransactionPages.WholeDayRows} rows runs across pages._"
                    );
                totals.AppendTo(sb);
                sb.AppendLine();
                sb.AppendLine(
                    "| Date | Filed | Insider | Role | Type | Shares | Price | Value | Owned After | Security | Ownership | Holding | 10b5-1 |"
                );
                sb.AppendLine(
                    "|------|-------|---------|------|------|--------|-------|-------|-------------|----------|-----------|---------|--------|"
                );
                var rows = transactions
                    .Select(t => Row(t, splits, holdings.GetValueOrDefault(t.Id), displayNames))
                    .ToList();
                for (var index = 0; index < rows.Count; index++)
                {
                    var row = rows[index];
                    var t = transactions[index];
                    var security = MarkdownTable.EscapeCell(
                        t.SecurityTitle,
                        t.SecurityKind.NameForHumans()
                    );
                    var holding = MarkdownTable.EscapeCell(row.Holding, "-");
                    var insider =
                        row.Insider == row.FiledInsiderName
                            ? row.Insider
                            : MarkdownTable.EscapeCell(row.Insider);
                    sb.AppendLine(
                        $"| {row.Date:yyyy-MM-dd} | {row.Filed:yyyy-MM-dd} | {insider} | {row.Role} | {row.Type} | {row.SharesText} | {row.PriceText} | {row.ValueText} | {row.OwnedAfterText} | {security} | {row.Ownership} | {holding} | {row.Plan} |"
                    );
                }

                // The next offset is the row after this page's last whole day, which a fixed step
                // would cut through.
                var truncation = McpOutput.PagedTruncationNote(
                    transactions.Count,
                    total,
                    page.Start
                );
                if (truncation.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(truncation);
                }

                McpResultCapture.Record(
                    new InsiderTransactionsCapture(
                        displayNames.Name(companyName),
                        UsEquityDirectory.MainLine(stock).Ticker,
                        rows,
                        page.Start,
                        total,
                        page.StartsMidDay,
                        page.EndsMidDay
                    )
                    {
                        FiledCompanyName = stock.Name,
                    }
                );
                return sb.ToString();
            },
            "GetInsiderTransactions",
            $"ticker: {ticker}, fromDate: {fromDate}, toDate: {toDate}, transactionType: {transactionType}, insiderName: {insiderName}, offset: {offset}, monthlyTotals: {monthlyTotals}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // SEC Forms 4 and 5 report transactions; monthly totals per reporting body are a statement only some regimes
    // outside the US make.
    private const string MonthlyTotalsOutsideUsOnly =
        "monthlyTotals reads the monthly totals a regime outside the US states for a listing written MIC:TICKER; SEC "
        + "Forms 4 and 5 report transactions, which this call reads without it.";

    // The host's source picks the regimes a listing reads and answers a listing none of them covers; without one, only
    // US listings are covered, which is said plainly rather than answered with an empty list that would read as no
    // dealings. Arguments are checked as the US read checks them.
    private async Task<string> ReadListing(
        EquityIssuer issuer,
        EquityListing listing,
        int maxResults,
        string fromDate,
        string toDate,
        string transactionType,
        string insiderName,
        int offset,
        bool monthlyTotals
    )
    {
        var symbol = EquityListingSymbol.Display(listing);
        if (_listingSource == null)
            return NotCovered(symbol, issuer.Name, listing.MarketCountryCode);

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
        if (fromDay > toDay)
            return "fromDate must be on or before toDate.";

        return await _listingSource.Read(
            new ListingInsiderQuery(
                issuer,
                listing,
                symbol,
                McpLimit.Clamp(maxResults),
                McpLimit.ClampOffset(offset),
                fromDay,
                toDay,
                string.IsNullOrWhiteSpace(transactionType) ? null : transactionType.Trim(),
                string.IsNullOrWhiteSpace(insiderName) ? null : insiderName.Trim(),
                monthlyTotals
            )
        );
    }

    internal static string NotCovered(string symbol, string companyName, string countryCode) =>
        $"No insider regime is covered for {symbol} ({companyName}), a listing in {CountryName(countryCode)}, so "
        + "nothing here says whether its insiders traded. Insider transactions cover US listings (SEC Forms 4 and 5).";

    private static string CountryName(string countryCode)
    {
        try
        {
            return new RegionInfo(countryCode).EnglishName;
        }
        catch (ArgumentException)
        {
            return countryCode;
        }
    }

    [McpServerTool(
        Name = "GetInsiderOwnership",
        Title = "Insider Ownership Summary",
        ReadOnly = true
    )]
    [Description(
        "Get a summary of insider ownership for a stock, ranked by total shares held, from each insider's most recent SEC Form 3/4/5: closing balances summed into Direct and Indirect columns (each trust, partnership or LLC the filing names), actual shares only (options and other derivatives excluded), on today's split basis, so they can differ from older filings' raw figures. A vehicle the newest filing does not list is not counted. Last Transaction is the newest trade that filing reports, or Holding when it reports positions only. Former insiders may linger with stale dates or zero shares. For the underlying trades use GetInsiderTransactions."
    )]
    public Task<string> GetInsiderOwnership(
        [Description("Stock ticker, e.g. AAPL, or a US listing's ID")] string ticker,
        [Description("Insiders to return (default 30; clamped to 1-500)")] int maxResults = 30,
        [Description(
            "Insiders to skip, for paging (max 100000). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 500)"
        )]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (stock, stockError) =
                    await _commonStockRepository.ResolveCompanyHistoryIncludingDelisted(ticker);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                maxResults = McpLimit.Clamp(maxResults);

                // Each insider's newest filing, restated onto today's basis, then ranked and cut
                // on the adjusted total so the ordering and the top-N cut compare like with like.
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                splits = ShareCountSplitScope.ForListedSeries(
                    splits,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    UsEquityDirectory.MainLine(stock).Ticker
                );
                var positions = await new InsiderOwnershipPositionCalculator(
                    _transactionRepository
                ).GetCurrentPositions(stock, splits);
                offset = McpLimit.ClampOffset(offset);
                // Adjusted holdings tie constantly (zero-share former insiders), so the
                // ordering ends on stable keys — an offset over a partial order would
                // silently repeat or skip insiders between pages.
                var ranked = positions
                    .OrderByDescending(p => p.DirectShares + p.IndirectShares)
                    .ThenBy(p => p.Anchor.InsiderOwner.Name)
                    .ThenBy(p => p.Anchor.InsiderOwnerId)
                    .Skip(offset)
                    .Take(maxResults)
                    .ToList();

                if (ranked.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {positions.Count} insiders on file; lower offset.";
                if (ranked.Count == 0)
                    return $"No insider ownership data found for {UsEquityDirectory.MainLine(stock).Ticker}.";

                var company = CompanyNameOf(stock);
                var names = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    ranked.Select(p => OwnerNameOf(p.Anchor.InsiderOwner)).Append(company)
                );
                var sb = new StringBuilder();
                sb.AppendLine(
                    $"Insider ownership summary for {names.Name(company)} ({UsEquityDirectory.MainLine(stock).Ticker}):"
                );
                sb.AppendLine($"Showing {ranked.Count} insiders with most recent data");
                sb.AppendLine(
                    "_Each row is as-of that insider's most recent filing: the filing's closing balance per security, held directly or through each indirect vehicle it names (actual shares only), summed into Direct and Indirect and restated onto today's split basis. A vehicle the newest filing does not list is not counted. Last Transaction is the newest trade that filing reports, or Holding when it reports positions only. Former insiders may linger with stale dates or zero shares._"
                );
                sb.AppendLine();
                sb.AppendLine(
                    "| Insider | Role | Direct Shares | Indirect Shares | Total | Last Transaction | Last Date |"
                );
                sb.AppendLine(
                    "|---------|------|--------------|-----------------|-------|-----------------|-----------|"
                );
                sb.AppendRows(
                    ranked,
                    p =>
                    {
                        var role = InsiderRoleLabel.Of(
                            p.Anchor.InsiderOwner,
                            p.Anchor.OwnerRelationship
                        );
                        var latest = p.LatestActivity;
                        var lastType = InsiderTransactionTypeLabel.Of(latest.TransactionCode);
                        var total = McpFormat.WholeNumber(p.DirectShares + p.IndirectShares);
                        var owner = p.Anchor.InsiderOwner;
                        var name = names.Name(OwnerNameOf(owner));
                        if (name != owner.Name)
                            name = MarkdownTable.EscapeCell(name);
                        return $"| {name} | {role} | {McpFormat.WholeNumber(p.DirectShares)} | {McpFormat.WholeNumber(p.IndirectShares)} | {total} | {lastType} | {latest.TransactionDate:yyyy-MM-dd} |";
                    }
                );

                var truncation = McpOutput.PagedTruncationNote(
                    ranked.Count,
                    positions.Count,
                    offset
                );
                if (truncation.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(truncation);
                }

                return sb.ToString();
            },
            "GetInsiderOwnership",
            $"ticker: {ticker}, offset: {offset}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    [McpServerTool(
        Name = "GetForm144ProposedSales",
        Title = "Proposed Insider Sales (Form 144)",
        ReadOnly = true
    )]
    [Description(
        "Get recent proposed insider sales for a stock from SEC Form 144 notices, newest first: an affiliate's declared intent to sell restricted or control securities, with the seller, relationship to the company, shares and aggregate market value to be sold, the sale as a share of current shares outstanding, approximate sale date, broker, and remarks (including any stated 10b5-1 plan). Use fromDate/toDate to scope a period: heavy 10b5-1 filers can crowd the newest rows with small daily notices. A proposal may never execute; a completed sale may later appear on Form 4 or 5 only when it is reportable there."
    )]
    public Task<string> GetForm144ProposedSales(
        [Description("Stock ticker, e.g. AAPL, or a US listing's ID")] string ticker,
        [Description("Notices to return (default 50; clamped to 1-500)")] int maxResults = 50,
        [Description("Earliest filing date, YYYY-MM-DD")] string fromDate = null,
        [Description("Latest filing date, YYYY-MM-DD")] string toDate = null,
        [Description("Notices to skip, for paging")] int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (stock, stockError) =
                    await _commonStockRepository.ResolveCompanyHistoryIncludingDelisted(ticker);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                var query = _form144Repository.GetByIssuerId((stock).Id);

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
                        return $"No Form 144 proposed sales match the requested filing-date range for {UsEquityDirectory.MainLine(stock).Ticker} (fromDate={fromDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unbounded"}, toDate={toDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unbounded"}).";
                    return $"No Form 144 proposed sales found for {UsEquityDirectory.MainLine(stock).Ticker}.";
                }

                offset = McpLimit.ClampOffset(offset);
                var filings = await query
                    .OrderNewestFirst()
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();
                if (filings.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {totalCount} Form 144 notices match; lower offset.";

                var company = CompanyNameOf(stock);
                var sellerNames = await NoticeSellerNames(filings);
                var names = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    sellerNames.Values.Append(company)
                );

                // Each Form 144 is an as-filed notice: the proposed Shares pair with the
                // notice's own Aggregate Market Value, so both stay exactly as reported. The
                // list is ordered by filing date, not by an adjusted quantity, so a filed share
                // count is never compared across a split here. % Outstanding divides by the
                // ISSUER record's share count, not the notice's own field — filers sometimes
                // type their sale count into noOfUnitsOutstanding, which rendered absurd
                // "100% of outstanding" figures (#7164, EquiblesCommercial). The filed share
                // count is restated onto today's split basis first so the ratio compares like
                // with like against the current issuer count.
                var splits = await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync();
                var allSplits = splits;
                splits = ShareCountSplitScope.ForListedSeries(
                    allSplits,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    UsEquityDirectory.MainLine(stock).Ticker
                );
                var result = MarkdownTable.Start(
                    $"Recent proposed sales (Form 144) for {names.Name(company)} ({UsEquityDirectory.MainLine(stock).Ticker}):",
                    $"Showing notices {offset + 1}-{offset + filings.Count} of {totalCount}, newest first",
                    "| Filed | Seller | Relationship | Shares | Market Value | % Outstanding | Approx. Sale Date | Broker | Remarks |",
                    "|-------|--------|--------------|--------|--------------|---------------|-------------------|--------|---------|"
                );

                result.AppendRows(
                    filings,
                    f =>
                    {
                        var approxSaleDate =
                            f.ApproxSaleDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                            ?? "-";
                        // Remarks is where a filer states the sale runs under a 10b5-1 plan, which
                        // is the difference between pre-scheduled and discretionary selling. Keep
                        // the complete filed text — a plan disclosure can occur at the end.
                        var percentOfOutstanding = PriceSeriesSplitScope.HasUnresolvedBasis(
                            allSplits,
                            UsEquityDirectory.MainLine(stock).Ticker,
                            f.FilingDate
                        )
                            ? "-"
                            : FormatPercentOfOutstanding(
                                SplitAdjustment.AdjustShareCount(
                                    f.SharesToBeSold,
                                    f.FilingDate,
                                    splits
                                ),
                                UsEquityDirectory.MainLine(stock).Security.SharesOutstanding
                            );
                        var seller = sellerNames.TryGetValue(f.Id, out var request)
                            ? names.Name(request)
                            : f.SellerName;
                        if (seller != f.SellerName)
                            seller = $"{seller} (filed as {f.SellerName})";
                        return $"| {f.FilingDate:yyyy-MM-dd} | {MarkdownTable.EscapeCell(seller, "-")} | {MarkdownTable.EscapeCell(f.RelationshipToIssuer, "-")} | {McpFormat.WholeNumber(f.SharesToBeSold)} | ${McpFormat.WholeNumber(f.AggregateMarketValue)} | {percentOfOutstanding} | {approxSaleDate} | {MarkdownTable.EscapeCell(f.BrokerName, "-")} | {MarkdownTable.EscapeCell(f.Remarks, "-")} |";
                    }
                );

                if (
                    filings.Any(f =>
                        PriceSeriesSplitScope.HasUnresolvedBasis(
                            allSplits,
                            UsEquityDirectory.MainLine(stock).Ticker,
                            f.FilingDate
                        )
                    )
                )
                {
                    result.AppendLine();
                    result.AppendLine(
                        "Unresolved split attribution prevents a current-basis percentage; proposed shares and market values remain as filed."
                    );
                }

                var note = McpOutput.PagedTruncationNote(filings.Count, totalCount, offset);
                if (note.Length > 0)
                {
                    result.AppendLine();
                    result.AppendLine(note);
                }

                return result.ToString();
            },
            "GetForm144ProposedSales",
            $"ticker: {ticker}, fromDate: {fromDate}, toDate: {toDate}, offset: {offset}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // The standard Form 144 materiality signal: the proposed sale as a share of the ISSUER
    // record's shares outstanding (the notice's own noOfUnitsOutstanding field is not trusted —
    // filers sometimes type their sale count there). "-" when the issuer share count is unknown.
    // One transaction as the answer prints it. Shares, Price and Value stay as filed so Shares × Price = Value holds
    // within the row; only Owned After, compared across dates and insiders, is restated onto today's split basis.
    // The holding of each page row, resolved over its insider's whole filing: rows the page or its
    // filters leave out, holding lines among them, still chain a vehicle's balances.
    private async Task<Dictionary<Guid, string>> Holdings(Guid stock, List<InsiderTransaction> page)
    {
        var accessions = page.Select(t => t.AccessionNumber)
            .Where(accession => accession != null)
            .Distinct()
            .ToList();
        if (accessions.Count == 0)
            return [];
        var filings = await _transactionRepository
            .GetByIssuerId(stock)
            .AsNoTracking()
            .Where(t => t.AccessionNumber != null && accessions.Contains(t.AccessionNumber))
            .ToListAsync();
        return filings
            .GroupBy(t => (t.InsiderOwnerId, t.AccessionNumber, t.SecurityKind))
            .SelectMany(filing => InsiderPositionBalances.Holdings(filing))
            .ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    private async Task<Dictionary<Guid, DisplayNameRequest>> NoticeSellerNames(
        IReadOnlyList<Form144Filing> filings
    )
    {
        if (_displayNameSource == null)
            return [];
        var notices = filings
            .Select(filing =>
                (Filing: filing, Cik: McpDisplayNames.PaddedOwnerCik(filing.FilerCik))
            )
            .Where(notice =>
                notice.Cik != null && !string.IsNullOrWhiteSpace(notice.Filing.SellerName)
            )
            .ToList();
        if (notices.Count == 0)
            return [];
        var ownerNames = await _ownerRepository
            .GetByOwnerCiks(notices.Select(notice => notice.Cik).Distinct())
            .Select(owner => new { owner.OwnerCik, owner.Name })
            .ToDictionaryAsync(owner => owner.OwnerCik, owner => owner.Name);
        return notices.ToDictionary(
            notice => notice.Filing.Id,
            notice =>
                (DisplayNameRequest)
                    new DisplayNameRequest.InsiderOwner(
                        notice.Cik,
                        ownerNames.GetValueOrDefault(notice.Cik),
                        notice.Filing.SellerName
                    )
        );
    }

    private static DisplayNameRequest CompanyNameOf(EquityIssuer issuer) =>
        new DisplayNameRequest.Company(issuer.Id, issuer.Name);

    private static DisplayNameRequest OwnerNameOf(InsiderOwner owner) =>
        new DisplayNameRequest.InsiderOwner(
            McpDisplayNames.PaddedOwnerCik(owner.OwnerCik),
            owner.Name
        );

    private static InsiderTransactionRow Row(
        InsiderTransaction t,
        IReadOnlyList<StockSplit> splits,
        string holding,
        McpDisplayNames names
    )
    {
        var role = InsiderRoleLabel.Of(t.InsiderOwner, t.OwnerRelationship);
        var type = InsiderTransactionTypeLabel.InList(t.TransactionCode);
        var value = t.Shares * t.PricePerShare;
        var ownedAfter = SplitAdjustment.AdjustShareCount(
            t.SharesOwnedAfter,
            t.TransactionDate,
            splits
        );
        // A filing older than the 2023 checkbox states no plan either way.
        var plan = t.IsRule10b5One is { } planned
            ? planned
                ? "Yes"
                : "No"
            : "-";
        // The filed security title distinguishes several securities of the same kind (e.g. TSM common shares vs
        // ADS); the kind is the fallback when a filing names no title.
        var security = string.IsNullOrEmpty(t.SecurityTitle)
            ? t.SecurityKind.NameForHumans()
            : t.SecurityTitle;
        return new InsiderTransactionRow(
            t.TransactionDate,
            t.FilingDate,
            names.Name(OwnerNameOf(t.InsiderOwner)),
            role,
            type,
            t.TransactionCode is TransactionCode.Purchase or TransactionCode.Sale,
            t.TransactionCode == TransactionCode.Purchase,
            t.Shares,
            McpFormat.WholeNumber(t.Shares),
            t.PricePerShare,
            $"${McpFormat.Invariant(t.PricePerShare, "N2")}",
            value,
            $"${McpFormat.WholeNumber(value)}",
            ownedAfter,
            McpFormat.WholeNumber(ownedAfter),
            security,
            t.OwnershipNature.NameForHumans(),
            plan,
            holding,
            t.SecurityKind
        )
        {
            FiledInsiderName = t.InsiderOwner.Name,
        };
    }

    private static string FormatPercentOfOutstanding(long sharesToBeSold, long sharesOutstanding)
    {
        if (sharesOutstanding <= 0)
            return "-";
        var percent = sharesToBeSold / (decimal)sharesOutstanding * 100m;
        return McpFormat.Invariant(percent, "0.####") + "%";
    }

    [McpServerTool(Name = "SearchInsiders", Title = "Search Corporate Insiders", ReadOnly = true)]
    [Description(
        "Search SEC corporate insiders (directors, officers, 10% owners) by name; public-name aliases such as Jensen Huang resolve. Every whole word must match the filed legal name, or any word when none does. Returns CIK, role, latest filing company and location, most recent filers first."
    )]
    public Task<string> SearchInsiders(
        [Description("Insider name")] string query,
        [Description("Insiders to return (default 10; clamped to 1-500)")] int maxResults = 10,
        [Description(
            "Matches to skip, for paging (max 100000, then narrow the query). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 500)"
        )]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                maxResults = McpLimit.Clamp(maxResults);
                offset = McpLimit.ClampOffset(offset);

                var matches = _ownerRepository.Search(query);
                var total = await matches.CountAsync();

                var insiders = await matches
                    .OrderDiscoveryMatches()
                    .Skip(offset)
                    .Take(maxResults)
                    .ToListAsync();

                if (insiders.Count == 0 && offset > 0)
                    return $"No results at offset {offset} - only {total} insiders match; lower offset.";
                if (insiders.Count == 0)
                    return $"No match for '{query}' in the tracked SEC insider set. This result describes only tracked filers; try fewer name words or the filed surname.";

                // The issuer of each owner's most recent transaction — the affiliation that
                // disambiguates common surnames and gives the caller the ticker the sibling
                // tools are keyed on.
                var ownerIds = insiders.Select(i => i.Id).ToList();
                var byOwners = _transactionRepository.GetByOwnerIds(ownerIds);
                var newestByOwners = byOwners.OrderCurrentPositionFirst();
                var latestByOwner = (
                    await byOwners
                        .Where(t =>
                            t.Id
                            == newestByOwners
                                .Where(t2 => t2.InsiderOwnerId == t.InsiderOwnerId)
                                .Select(t2 => t2.Id)
                                .First()
                        )
                        .Include(t => t.Issuer)
                        .ToListAsync()
                ).ToDictionary(t => t.InsiderOwnerId);

                var names = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    insiders
                        .Select(OwnerNameOf)
                        .Concat(
                            latestByOwner
                                .Values.Select(t => t.Issuer)
                                .OfType<EquityIssuer>()
                                .Select(CompanyNameOf)
                        )
                );
                var sb = new StringBuilder();
                sb.AppendLine($"Insiders matching '{query}':");
                sb.AppendLine();
                sb.AppendLine("| Name | CIK | Role | Company (latest filing) | Location |");
                sb.AppendLine("|------|-----|------|-------------------------|----------|");
                sb.AppendRows(
                    insiders,
                    insider =>
                    {
                        // The role shown is the one filed at the company on the same row.
                        var role = InsiderRoleLabel.Of(
                            insider,
                            latestByOwner.GetValueOrDefault(insider.Id)?.OwnerRelationship
                        );
                        var company = "-";
                        if (
                            latestByOwner.TryGetValue(insider.Id, out var transaction)
                            && transaction.Issuer is { } issuer
                        )
                        {
                            var issuerName = names.Name(CompanyNameOf(issuer));
                            if (issuerName != issuer.Name)
                                issuerName = MarkdownTable.EscapeCell(issuerName);
                            company =
                                $"{issuerName} ({UsEquityDirectory.MainLine(issuer)?.Ticker})";
                        }
                        var location = string.Join(
                            ", ",
                            new[] { insider.City, insider.StateOrCountry }.Where(s =>
                                !string.IsNullOrEmpty(s)
                            )
                        );
                        var name = names.Name(OwnerNameOf(insider));
                        if (name != insider.Name)
                            name = MarkdownTable.EscapeCell(name);
                        return $"| {name} | {insider.OwnerCik} | {role} | {company} | {location} |";
                    }
                );

                var truncation = McpOutput.PagedTruncationNote(insiders.Count, total, offset);
                if (truncation.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(truncation);
                }

                return sb.ToString();
            },
            "SearchInsiders",
            $"query: {query}, offset: {offset}"
        );
    }

    // Thin forwarder so existing reflection-based normalization tests still find the method.
    private Task<(EquityIssuer Stock, string Error)> ResolveStockByTicker(string ticker) =>
        _commonStockRepository.ResolveByTicker(ticker);
}
