using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.Repositories;
using Equibles.Web.Controllers.Abstract;
using Equibles.Web.Extensions;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Stocks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Web.Controllers;

public class StocksController : BaseController
{
    private const int FilingActivityDays = 30;

    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly InstitutionalHolderRepository _institutionalHolderRepository;
    private readonly InstitutionalHoldingRepository _institutionalHoldingRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly StockTabService _stockTabService;
    private readonly IFileManager _fileManager;

    public StocksController(
        EquityIssuerRepository commonStockRepository,
        InstitutionalHolderRepository institutionalHolderRepository,
        InstitutionalHoldingRepository institutionalHoldingRepository,
        DocumentRepository documentRepository,
        StockTabService stockTabService,
        IFileManager fileManager,
        ILogger<StocksController> logger
    )
        : base(logger)
    {
        _commonStockRepository = commonStockRepository;
        _institutionalHolderRepository = institutionalHolderRepository;
        _institutionalHoldingRepository = institutionalHoldingRepository;
        _documentRepository = documentRepository;
        _stockTabService = stockTabService;
        _fileManager = fileManager;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string search,
        StockSort sort = StockSort.Ticker,
        double? minMarketCap = null,
        int page = 1
    )
    {
        ViewData["Title"] = "Stocks";

        page = Pagination.ClampPage(page);

        const int pageSize = 50;
        var query = _commonStockRepository.Search(search);

        if (minMarketCap.HasValue)
            query = query.Where(s =>
                UsEquityDirectory.DollarMarketCapitalization(s) >= minMarketCap.Value
            );

        // The later OrderBy replaces the repository's default Ticker ordering;
        // Ticker is the tie-breaker so paging stays stable on equal market caps.
        query = sort switch
        {
            StockSort.Name => query
                .OrderBy(s => s.Name)
                .ThenBy(s => UsEquityDirectory.MainLine(s).Ticker),
            StockSort.MarketCapDescending => query
                .OrderByDescending(s => UsEquityDirectory.DollarMarketCapitalization(s))
                .ThenBy(s => UsEquityDirectory.MainLine(s).Ticker),
            StockSort.MarketCapAscending => query
                .OrderBy(s => UsEquityDirectory.DollarMarketCapitalization(s))
                .ThenBy(s => UsEquityDirectory.MainLine(s).Ticker),
            _ => query.OrderBy(s => UsEquityDirectory.MainLine(s).Ticker),
        };

        var totalCount = await query.CountAsync();

        var stocks = await query
            .Include(s => s.Industry)
            .Page(page, pageSize)
            .Select(s => new StockListItemViewModel
            {
                Ticker = UsEquityDirectory.MainLine(s).Ticker,
                Name = s.Name,
                Industry = s.Industry != null ? s.Industry.Name : null,
                MarketCapitalization = UsEquityDirectory.DollarMarketCapitalization(s),
                Cusip = UsEquityDirectory.MainLine(s).Security.Cusip,
            })
            .ToListAsync();

        var viewModel = new StockBrowserViewModel
        {
            Stocks = stocks,
            Search = search,
            Sort = sort,
            MinMarketCap = minMarketCap,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
        };

        return View(viewModel);
    }

    // Default stock page — redirects to Price tab
    [HttpGet("~/stocks/{ticker}")]
    public IActionResult Show(string ticker)
    {
        return RedirectToAction(nameof(Price), new { ticker });
    }

    [HttpGet("~/stocks/{ticker}/price")]
    public Task<IActionResult> Price(string ticker) =>
        ShowStockTab(
            ticker,
            "price",
            async s =>
                await _stockTabService.LoadPriceTab(
                    s,
                    SecondaryTickerPolicy.ResolveListedTicker(s, ticker)
                )
        );

    [HttpGet("~/stocks/{ticker}/holdings")]
    public Task<IActionResult> Holdings(
        string ticker,
        DateOnly? date,
        bool? combined = null,
        [FromQuery(Name = "types")] string types = null
    ) =>
        ShowStockTab(
            ticker,
            "holdings",
            async s =>
            {
                // No explicit choice → open in the combined view while the newest quarter's
                // filing window is open, so the tab never presents a half-filed quarter's
                // early filers as the whole institutional picture.
                var useCombined =
                    combined ?? (date == null && await _stockTabService.ShouldDefaultToCombined(s));
                var vm = useCombined
                    ? await _stockTabService.LoadHoldingsCombinedTab(s)
                    : await _stockTabService.LoadHoldingsTab(s, date);
                vm.ActiveTypes = ParsePositionTypes(types);
                return vm;
            }
        );

    [HttpGet("~/stocks/{ticker}/short-volume")]
    public Task<IActionResult> ShortVolume(string ticker) =>
        ShowStockTab(
            ticker,
            "short-volume",
            async s => await _stockTabService.LoadShortVolumeTab(s)
        );

    [HttpGet("~/stocks/{ticker}/short-interest")]
    public Task<IActionResult> ShortInterest(string ticker) =>
        ShowStockTab(
            ticker,
            "short-interest",
            async s => await _stockTabService.LoadShortInterestTab(s)
        );

    [HttpGet("~/stocks/{ticker}/ftd")]
    public Task<IActionResult> Ftd(string ticker) =>
        ShowStockTab(ticker, "ftd", async s => await _stockTabService.LoadFtdTab(s));

    [HttpGet("~/stocks/{ticker}/financials")]
    public Task<IActionResult> Financials(
        string ticker,
        FinancialStatementType statement = FinancialStatementType.IncomeStatement,
        int? year = null,
        SecFiscalPeriod? period = null
    ) =>
        ShowStockTab(
            ticker,
            "financials",
            async s => await _stockTabService.LoadFinancialsTab(s, statement, year, period)
        );

    [HttpGet("~/stocks/{ticker}/documents")]
    public Task<IActionResult> Documents(string ticker) =>
        ShowStockTab(ticker, "documents", async s => await _stockTabService.LoadDocumentsTab(s));

    [HttpGet("~/stocks/{ticker}/insider-trading")]
    public Task<IActionResult> InsiderTrading(string ticker) =>
        ShowStockTab(
            ticker,
            "insider-trading",
            async s => await _stockTabService.LoadInsiderTradingTab(s)
        );

    [HttpGet("~/stocks/{ticker}/proposed-sales")]
    public Task<IActionResult> ProposedSales(string ticker) =>
        ShowStockTab(
            ticker,
            "proposed-sales",
            async s => await _stockTabService.LoadProposedSalesTab(s)
        );

    [HttpGet("~/stocks/{ticker}/exempt-offerings")]
    public Task<IActionResult> ExemptOfferings(string ticker) =>
        ShowStockTab(
            ticker,
            "exempt-offerings",
            async s => await _stockTabService.LoadExemptOfferingsTab(s)
        );

    [HttpGet("~/stocks/{ticker}/fund-operations")]
    public Task<IActionResult> FundOperations(string ticker) =>
        ShowStockTab(
            ticker,
            "fund-operations",
            async s => await _stockTabService.LoadFundOperationsTab(s)
        );

    [HttpGet("~/stocks/{ticker}/fund-holdings")]
    public Task<IActionResult> FundHoldings(string ticker) =>
        ShowStockTab(
            ticker,
            "fund-holdings",
            async s => await _stockTabService.LoadFundHoldingsTab(s)
        );

    [HttpGet("~/stocks/{ticker}/congressional-trades")]
    public Task<IActionResult> CongressionalTrades(string ticker) =>
        ShowStockTab(
            ticker,
            "congressional-trades",
            async s => await _stockTabService.LoadCongressionalTradesTab(s)
        );

    private async Task<IActionResult> ShowStockTab(
        string ticker,
        string activeTab,
        Func<Equibles.CommonStocks.Data.Models.EquityIssuer, Task<object>> loadTab
    )
    {
        EquityIssuer stock = await LoadStock(ticker);
        if (stock == null)
            return NotFound();

        var listedTicker =
            SecondaryTickerPolicy.ResolveListedTicker(stock, ticker)
            ?? UsEquityDirectory.MainLine(stock).Ticker;
        var viewModel = BuildStockViewModel(stock, activeTab, listedTicker);

        var since = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-FilingActivityDays);
        var filingActivity = await _institutionalHoldingRepository
            .GetFilingActivitySummary(stock, since)
            .FirstOrDefaultAsync();
        viewModel.RecentFilingCount = filingActivity?.FilingCount ?? 0;
        viewModel.RecentFilerCount = filingActivity?.FilerCount ?? 0;
        viewModel.FilingActivityDays = FilingActivityDays;
        viewModel.KeyMetrics = await _stockTabService.LoadKeyMetrics(stock, listedTicker);

        var (hasFundHoldings, hasFundOperations) = await _stockTabService.LoadFundTabAvailability(
            stock
        );
        viewModel.HasFundHoldings = hasFundHoldings;
        viewModel.HasFundOperations = hasFundOperations;

        ViewData["TabViewModel"] = await loadTab(stock);
        return View("Show", viewModel);
    }

    private static HashSet<PositionChangeType> ParsePositionTypes(string types)
    {
        if (string.IsNullOrWhiteSpace(types))
            return null;

        var result = new HashSet<PositionChangeType>();
        foreach (var part in types.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (
                Enum.TryParse<PositionChangeType>(part.Trim(), true, out var parsed)
                && Enum.IsDefined(parsed)
            )
                result.Add(parsed);
        }

        return result.Count > 0 ? result : null;
    }

    private async Task<Equibles.CommonStocks.Data.Models.EquityIssuer> LoadStock(string ticker)
    {
        var normalizedTicker = TickerNormalizer.Normalize(ticker);
        if (normalizedTicker == null)
            return null;

        EquityIssuer stock = await _commonStockRepository.GetUsByTicker(normalizedTicker);
        if (stock != null || !normalizedTicker.Contains('.'))
            return stock;

        // U.S. class-share symbols are commonly entered with dot notation while the
        // authoritative stored spelling uses a dash (BRK.A -> BRK-A).
        return await _commonStockRepository.GetUsByTicker(normalizedTicker.Replace('.', '-'));
    }

    private StockDetailViewModel BuildStockViewModel(
        Equibles.CommonStocks.Data.Models.EquityIssuer stock,
        string activeTab,
        string listedTicker
    )
    {
        var viewModel = new StockDetailViewModel
        {
            Stock = stock,
            ActiveTab = activeTab,
            ListingTicker = listedTicker,
        };

        ViewData["Title"] = $"{listedTicker} - {stock.Name}";
        ViewData["Description"] =
            $"{listedTicker} - {stock.Name}. View institutional holdings, short volume, short interest, and SEC filings for {listedTicker}.";
        return viewModel;
    }

    [HttpGet("~/stocks/{ticker}/documents/{id:guid}")]
    public async Task<IActionResult> ShowDocument(string ticker, Guid id)
    {
        var normalizedTicker = TickerNormalizer.NormalizeDashListed(ticker);
        if (normalizedTicker == null)
            return NotFound();

        var document = await _documentRepository.GetVisibleWithContent(id);
        if (document == null)
            return NotFound();

        var canonicalTicker = UsEquityDirectory.MainLine(document.Issuer)?.Ticker;
        if (string.IsNullOrEmpty(canonicalTicker))
            return NotFound();

        if (!string.Equals(canonicalTicker, normalizedTicker, StringComparison.Ordinal))
        {
            // The GUID identifies one public filing globally. Stock ownership can move when
            // duplicate companies are reconciled, so an old ticker prefix must converge on the
            // filing's current canonical owner instead of stranding the still-valid document URL.
            return RedirectToActionPermanent(
                nameof(ShowDocument),
                new { ticker = canonicalTicker, id }
            );
        }

        var content = string.Empty;
        if (document.Content != null)
        {
            var bytes = await _fileManager.GetContent(document.Content);
            if (bytes != null)
                content = Encoding.UTF8.GetString(bytes);
        }

        var viewModel = new DocumentViewModel
        {
            Document = document,
            Content = content,
            Ticker = normalizedTicker,
        };

        ViewData["Title"] = $"{document.DocumentType.DisplayName} - {normalizedTicker}";
        return View(viewModel);
    }

    [HttpGet("~/stocks/{ticker}/holders/{cik}")]
    public async Task<IActionResult> ShowHolder(string ticker, string cik)
    {
        var normalizedTicker = TickerNormalizer.NormalizeDashListed(ticker);
        var validatedCik = CikNormalizer.Validate(cik);
        if (normalizedTicker == null || validatedCik == null)
            return NotFound();

        EquityIssuer stock = await _commonStockRepository.GetUsByTicker(normalizedTicker);
        if (stock == null)
            return NotFound();

        var holder = await _institutionalHolderRepository.GetByCik(validatedCik);
        if (holder == null)
            return NotFound();

        var viewModel = await _stockTabService.LoadHolderDetail(stock, holder);

        ViewData["Title"] = $"{holder.Name} - {normalizedTicker}";
        return View(viewModel);
    }
}
