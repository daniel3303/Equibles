using Equibles.Data;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Messaging.Contracts.Activity;
using Equibles.Web.Controllers.Abstract;
using Equibles.Web.FlashMessage.Contracts;
using Equibles.Web.Models;
using Equibles.Web.Services;
using Equibles.Web.Services.Activity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Web.Controllers;

public class StatusController : BaseController
{
    private readonly ErrorRepository _errorRepository;
    private readonly ErrorManager _errorManager;
    private readonly IFlashMessage _flashMessage;
    private readonly IConfiguration _configuration;
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly StatusCountService _statusCountService;
    private readonly ActivityFeedBroadcaster _activityFeed;
    private readonly EquiblesApiOptions _equiblesApiOptions;
    private readonly EquiblesAccountConnectionManager _equiblesAccountConnectionManager;

    public StatusController(
        ErrorRepository errorRepository,
        ErrorManager errorManager,
        IFlashMessage flashMessage,
        IConfiguration configuration,
        EquiblesFinancialDbContext dbContext,
        StatusCountService statusCountService,
        ActivityFeedBroadcaster activityFeed,
        IOptions<EquiblesApiOptions> equiblesApiOptions,
        EquiblesAccountConnectionManager equiblesAccountConnectionManager,
        ILogger<StatusController> logger
    )
        : base(logger)
    {
        _errorRepository = errorRepository;
        _errorManager = errorManager;
        _flashMessage = flashMessage;
        _configuration = configuration;
        _dbContext = dbContext;
        _statusCountService = statusCountService;
        _activityFeed = activityFeed;
        _equiblesApiOptions = equiblesApiOptions.Value;
        _equiblesAccountConnectionManager = equiblesAccountConnectionManager;
    }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        base.OnActionExecuting(context);
        ViewData["Menu"] = "Status";
        ViewData["Title"] = "Status";
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string search,
        string source,
        CancellationToken cancellationToken = default
    )
    {
        var status = await BuildStatus(cancellationToken);

        // MCP API key
        status.McpApiKeyConfigured = !string.IsNullOrEmpty(_configuration["McpApiKey"]);

        var recentErrors = status.DatabaseConnected
            ? await Read(
                "recent errors",
                token => ReadRecentErrors(search, source, token),
                cancellationToken
            )
            : null;
        status.RecentErrorsUnavailable = recentErrors == null;
        status.RecentErrors = recentErrors ?? [];

        ViewData["Search"] = search;
        ViewData["SourceFilter"] = source;
        return View(status);
    }

    private Task<List<Error>> ReadRecentErrors(
        string search,
        string source,
        CancellationToken cancellationToken
    )
    {
        var query = _errorRepository.Search(search);
        if (!string.IsNullOrEmpty(source))
        {
            var errorSource = new ErrorSource(source);
            query = query.Where(e => e.Source == errorSource);
        }

        return query
            .OrderByDescending(e => e.CreationTime)
            .Take(100)
            .ToListAsync(cancellationToken);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Show(Guid id)
    {
        var error = await LoadErrorOrFlashNotFound(id);
        if (error == null)
            return RedirectToAction(nameof(Index));

        return View(error);
    }

    [HttpPost("{id:guid}/markasseen")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAsSeen(Guid id)
    {
        var error = await LoadErrorOrFlashNotFound(id);
        if (error == null)
            return RedirectToAction(nameof(Index));

        await _errorManager.MarkAsSeen(error);

        _flashMessage.Success("Error marked as seen.");
        return RedirectToAction(nameof(Show), new { id });
    }

    [HttpPost("{id:guid}/delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id)
    {
        var error = await LoadErrorOrFlashNotFound(id);
        if (error == null)
            return RedirectToAction(nameof(Index));

        await _errorManager.Delete(error);

        _flashMessage.Success("Error deleted.");
        return RedirectToAction(nameof(Index));
    }

    private async Task<Error> LoadErrorOrFlashNotFound(Guid id)
    {
        var error = await _errorRepository.Get(id);
        if (error == null)
            _flashMessage.Error("Error not found.");
        return error;
    }

    [HttpGet]
    public async Task<IActionResult> Data(CancellationToken cancellationToken = default)
    {
        var status = await BuildStatus(cancellationToken);
        var workers = status.Workers;

        return Json(
            new
            {
                status.DatabaseConnected,
                DataCounts = new Dictionary<string, long?>
                {
                    ["StockCount"] = status.StockCount,
                    ["DocumentCount"] = status.DocumentCount,
                    ["InsiderTransactionCount"] = status.InsiderTransactionCount,
                    ["CongressionalTradeCount"] = status.CongressionalTradeCount,
                    ["InstitutionalHoldingCount"] = status.InstitutionalHoldingCount,
                    ["FailToDeliverCount"] = status.FailToDeliverCount,
                    ["FredObservationCount"] = status.FredObservationCount,
                    ["DailyStockPriceCount"] = status.DailyStockPriceCount,
                    ["CftcPositionReportCount"] = status.CftcPositionReportCount,
                    ["CboePutCallRatioCount"] = status.CboePutCallRatioCount,
                    ["CboeVixDailyCount"] = status.CboeVixDailyCount,
                },
                Workers = workers.Select(w => new
                {
                    w.Name,
                    w.Active,
                    w.Reason,
                }),
                status.TotalErrorCount,
                status.UnseenErrorCount,
                ActiveWorkerCount = workers.Count(w => w.Active),
                TotalWorkerCount = workers.Count,
            }
        );
    }

    [HttpGet("~/status/activity")]
    public IActionResult Activity()
    {
        ViewData["Title"] = "Live activity";
        return View();
    }

    [HttpGet("~/status/activity/stream")]
    public async Task ActivityStream(CancellationToken cancellationToken)
    {
        InitSseStream();

        // Hint to load balancers / browsers that the stream is live.
        Response.Headers["X-Activity-Stream"] = "scraper";

        // Flush the response headers immediately. Without this the headers
        // sit in the buffer until the first SSE frame is written; that's
        // fine for a noisy feed but a quiet one leaves the browser waiting
        // forever for the connection to "open".
        await Response.Body.FlushAsync(cancellationToken);

        using var subscription = _activityFeed.Subscribe();

        // Replay the small ring buffer so a freshly-opened tab has context,
        // then forward live events until the client disconnects.
        foreach (var activity in subscription.Backlog)
        {
            await WriteActivityEvent(activity);
        }

        try
        {
            await foreach (var activity in subscription.Reader.ReadAllAsync(cancellationToken))
            {
                await WriteActivityEvent(activity);
            }
        }
        catch (OperationCanceledException)
        {
            // Browser closed the tab — clean disconnect.
        }
    }

    private Task WriteActivityEvent(ScraperActivity activity) =>
        WriteSseEvent(
            "activity",
            new
            {
                activity.Source,
                Severity = activity.Severity.ToString(),
                activity.Message,
                activity.Timestamp,
                activity.CorrelationId,
            }
        );

    [HttpPost("deleteall")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAll()
    {
        await _errorManager.DeleteAll();

        _flashMessage.Success("All errors deleted.");
        return RedirectToAction(nameof(Index));
    }

    private Task<T> Read<T>(
        string name,
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    ) => BoundedRead.OrDefault(name, read, BoundedRead.DefaultTimeout, Logger, cancellationToken);

    private async Task<SystemStatusViewModel> BuildStatus(CancellationToken cancellationToken)
    {
        var status = new SystemStatusViewModel();

        status.DatabaseConnected = await Read(
            "database connection",
            token => _dbContext.Database.CanConnectAsync(token),
            cancellationToken
        );

        if (status.DatabaseConnected)
            await _statusCountService.ReadInto(status, cancellationToken);

        status.Workers = await BuildWorkerStatuses(status.DatabaseConnected, cancellationToken);

        return status;
    }

    private async Task<List<WorkerStatus>> BuildWorkerStatuses(
        bool databaseConnected,
        CancellationToken cancellationToken
    )
    {
        var secConfigured = !string.IsNullOrEmpty(_configuration["Sec:ContactEmail"]);
        var finraConfigured = !string.IsNullOrEmpty(_configuration["Finra:ClientId"]);
        var fredConfigured = !string.IsNullOrEmpty(_configuration["Fred:ApiKey"]);
        var embeddingEnabled = _configuration.GetValue<bool>("Embedding:Enabled");
        var embeddingBaseUrl = _configuration["Embedding:BaseUrl"];
        var embeddingModel = _configuration["Embedding:ModelName"];

        return
        [
            Configurable(
                "SEC Scraper",
                "Filings (domestic and foreign reports, proxies, registrations, tender offers, Forms 3/4/5), document processing, institutional holdings (13F-HR), and fails-to-deliver",
                secConfigured,
                "SEC contact email configured",
                "SEC_CONTACT_EMAIL not set — required by SEC EDGAR fair access policy"
            ),
            Configurable(
                "FINRA Scraper",
                "Daily short volume and short interest",
                finraConfigured,
                "FINRA API credentials configured",
                "Finra:ClientId not set — get a free key at gateway.finra.org/app/api-console"
            ),
            AlwaysActive(
                "Congressional Trade Scraper",
                "House and Senate stock trade disclosures",
                "Always active"
            ),
            Configurable(
                "FRED Scraper",
                "Economic indicators from the Federal Reserve (interest rates, inflation, employment, GDP)",
                fredConfigured,
                "FRED API key configured",
                "Fred:ApiKey not set — get a free key at fred.stlouisfed.org/docs/api/api_key.html"
            ),
            _equiblesApiOptions.Enabled
                ? await EquiblesPriceSyncStatus(databaseConnected, cancellationToken)
                : new WorkerStatus
                {
                    Name = "Equibles Price Sync",
                    Description = "Daily prices, dividends and splits from your Equibles account",
                    Active = false,
                    Reason = "Disabled (EquiblesApi:Enabled = false)",
                },
            AlwaysActive("CFTC Scraper", "Commitments of Traders futures positioning data"),
            AlwaysActive("CBOE Scraper", "VIX volatility index and put/call ratios"),
            new WorkerStatus
            {
                Name = "Embedding Generator",
                Description = "Vector embeddings for semantic search over SEC filings",
                Active = embeddingEnabled && !string.IsNullOrEmpty(embeddingBaseUrl),
                Reason =
                    !embeddingEnabled ? "Disabled (Embedding:Enabled = false)"
                    : string.IsNullOrEmpty(embeddingBaseUrl)
                        ? "No embedding server configured (Embedding:BaseUrl)"
                    : $"Model: {embeddingModel ?? "not set"}, Server: {embeddingBaseUrl}",
            },
        ];
    }

    private async Task<WorkerStatus> EquiblesPriceSyncStatus(
        bool databaseConnected,
        CancellationToken cancellationToken
    )
    {
        var usesAccount = string.IsNullOrEmpty(_equiblesApiOptions.ApiKey);
        // Answered stays false when the read fails, so a slow database never reads as "not connected".
        var (answered, connection) =
            usesAccount && databaseConnected
                ? await Read(
                    "Equibles account connection",
                    async token => (true, await _equiblesAccountConnectionManager.Get(token)),
                    cancellationToken
                )
                : default;
        var active = !usesAccount || connection?.IsConnected == true;
        return new WorkerStatus
        {
            Name = "Equibles Price Sync",
            Description =
                "Daily OHLCV stock prices, dividends and splits from your Equibles account",
            Active = active,
            Reason =
                !usesAccount ? "Equibles API key configured"
                : !answered ? "Unknown: the database did not return the account connection"
                : connection?.IsConnected == true ? "Connected to your Equibles account"
                : connection?.LastError ?? "Not connected: connect your Equibles account",
            ManageUrl = Url.Action("Index", "EquiblesAccount"),
        };
    }

    private static WorkerStatus Configurable(
        string name,
        string description,
        bool configured,
        string configuredReason,
        string unconfiguredReason
    ) =>
        new()
        {
            Name = name,
            Description = description,
            Active = configured,
            Reason = configured ? configuredReason : unconfiguredReason,
        };

    private static WorkerStatus AlwaysActive(
        string name,
        string description,
        string reason = "Always active — no API key required"
    ) =>
        new()
        {
            Name = name,
            Description = description,
            Active = true,
            Reason = reason,
        };
}
