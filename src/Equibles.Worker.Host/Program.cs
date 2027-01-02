using Equibles.Cboe.Data.Extensions;
using Equibles.Cboe.HostedService.Extensions;
using Equibles.Cftc.Data.Extensions;
using Equibles.Cftc.HostedService.Extensions;
using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.HostedService.Configuration;
using Equibles.CommonStocks.HostedService.Extensions;
using Equibles.Congress.Data.Extensions;
using Equibles.Congress.HostedService.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Data.Extensions;
using Equibles.DelayedTrades.HostedService.Extensions;
using Equibles.EquiblesApi.HostedService.Extensions;
using Equibles.EquityMarkets.HostedService.Configuration;
using Equibles.EquityMarkets.HostedService.Extensions;
using Equibles.Errors.Data.Extensions;
using Equibles.FdaCatalysts.HostedService.Configuration;
using Equibles.FdaCatalysts.HostedService.Extensions;
using Equibles.Finra.Data.Extensions;
using Equibles.Finra.HostedService.Extensions;
using Equibles.Fred.Data.Extensions;
using Equibles.Fred.HostedService.Extensions;
using Equibles.GovernmentContracts.HostedService.Configuration;
using Equibles.GovernmentContracts.HostedService.Extensions;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Media.Data.Extensions;
using Equibles.Media.HostedService.Extensions;
using Equibles.Messaging.Extensions;
using Equibles.Prices.Data.Extensions;
using Equibles.Sec.Data.Extensions;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Extensions;
using Equibles.Sec.FinancialFacts.Repositories.Extensions;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Worker.Host;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;

var builder = WorkerHostBuilder.Create(args);

// Register the heartbeat first so it starts before the scraper hosted services and
// keeps writing while the thread pool is free. The container health probe reads it.
builder.Services.Configure<WorkerHeartbeatOptions>(
    builder.Configuration.GetSection(WorkerHeartbeatOptions.SectionName)
);
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IGcPauseDuration, RuntimeGcPauseDuration>();
builder.Services.AddHostedService<WorkerHeartbeatService>();

builder.Services.AddSerilog(config =>
{
    config.ReadFrom.Configuration(builder.Configuration);
    var minLevel = builder.Configuration["MinimumLogLevel"];
    if (
        !string.IsNullOrEmpty(minLevel)
        && Enum.TryParse<LogEventLevel>(minLevel, true, out var level)
    )
    {
        config.MinimumLevel.Is(level);
    }
});

Equibles.Plugins.PluginLoader.LoadAll();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddEquiblesFinancialDbContext(
    connectionString,
    modules => modules.AddAllModules()
);
builder.Services.AddAllRepositories();
builder.Services.AddFinancialConceptCatalog();

// MassTransit (Postgres SQL transport, no outbox in OSS — consumers publish
// directly and must be idempotent).
builder.Services.AddMessaging(builder.Configuration);

// Worker-specific configuration
builder.Services.Configure<WorkerOptions>(builder.Configuration.GetSection("Worker"));
builder.Services.Configure<DocumentScraperOptions>(
    builder.Configuration.GetSection("DocumentScraper")
);
builder.Services.Configure<Equibles.Integrations.Finra.Configuration.FinraOptions>(
    builder.Configuration.GetSection("Finra")
);
builder.Services.Configure<Equibles.Finra.HostedService.Configuration.FinraScraperOptions>(
    builder.Configuration.GetSection("FinraScraper")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.FtdScraperOptions>(
    builder.Configuration.GetSection("FtdScraper")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.FormAdvScraperOptions>(
    builder.Configuration.GetSection("FormAdvScraper")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.EsefReportScraperOptions>(
    builder.Configuration.GetSection("EsefReportScraper")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.XbrlCaptureOptions>(
    builder.Configuration.GetSection("XbrlCapture")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.AsFiledHtmlCaptureOptions>(
    builder.Configuration.GetSection("AsFiledHtml")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.DocumentNormalizationBackfillOptions>(
    builder.Configuration.GetSection("DocumentNormalizationBackfill")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.FilingTableLossCheckOptions>(
    builder.Configuration.GetSection("FilingTableLossCheck")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.FilingTextReplacementOptions>(
    builder.Configuration.GetSection("FilingTextReplacement")
);
builder.Services.Configure<Equibles.Sec.HostedService.Configuration.FilingItemsBackfillOptions>(
    builder.Configuration.GetSection("FilingItemsBackfill")
);
builder.Services.Configure<FinancialFactsScraperOptions>(
    builder.Configuration.GetSection("FinancialFactsScraper")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.ConceptMetadataOptions>(
    builder.Configuration.GetSection("ConceptMetadata")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.FinancialFactsPersistenceOptions>(
    builder.Configuration.GetSection("FinancialFactsPersistence")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.XbrlFactsExtractionOptions>(
    builder.Configuration.GetSection("XbrlFactsExtraction")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.ReportedStatementsCaptureOptions>(
    builder.Configuration.GetSection("ReportedStatementsCapture")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.ReportedStatementsParseOptions>(
    builder.Configuration.GetSection("ReportedStatementsParse")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.ReleaseStatementsOptions>(
    builder.Configuration.GetSection("ReleaseStatements")
);
builder.Services.Configure<Equibles.Sec.FinancialFacts.HostedService.Configuration.PrintedMoneyScaleCheckOptions>(
    builder.Configuration.GetSection("PrintedMoneyScaleCheck")
);
builder.Services.Configure<Equibles.Fred.HostedService.Configuration.FredScraperOptions>(
    builder.Configuration.GetSection("FredScraper")
);
builder.Services.Configure<Equibles.Integrations.Fred.Configuration.FredOptions>(
    builder.Configuration.GetSection("Fred")
);
builder.Services.Configure<EquiblesApiOptions>(
    builder.Configuration.GetSection(EquiblesApiOptions.SectionName)
);
builder.Services.Configure<Equibles.EquiblesApi.HostedService.Configuration.EquiblesPriceSyncOptions>(
    builder.Configuration.GetSection(
        Equibles.EquiblesApi.HostedService.Configuration.EquiblesPriceSyncOptions.SectionName
    )
);
builder.Services.Configure<Equibles.Cftc.HostedService.Configuration.CftcScraperOptions>(
    builder.Configuration.GetSection("CftcScraper")
);
builder.Services.Configure<Equibles.Cboe.HostedService.Configuration.CboeScraperOptions>(
    builder.Configuration.GetSection("CboeScraper")
);
builder.Services.Configure<EquityMarketsScraperOptions>(
    builder.Configuration.GetSection("EquityMarketsScraper")
);
builder.Services.Configure<Equibles.DelayedTrades.BusinessLogic.Configuration.DelayedTradeScraperOptions>(
    builder.Configuration.GetSection("DelayedTradeScraper")
);
builder.Services.Configure<WebsiteDiscoveryOptions>(
    builder.Configuration.GetSection("WebsiteDiscovery")
);
builder.Services.Configure<FdaCatalystScraperOptions>(
    builder.Configuration.GetSection("FdaCatalystScraper")
);
builder.Services.Configure<GovernmentContractsScraperOptions>(
    builder.Configuration.GetSection("GovernmentContractsScraper")
);

// Without this bind, IOptions<EmbeddingConfig> is always default (Enabled=false),
// so GenerateEmbeddingBatch short-circuits and no embeddings are ever produced.
builder.Services.Configure<Equibles.Sec.BusinessLogic.Embeddings.EmbeddingConfig>(
    builder.Configuration.GetSection("Embedding")
);
builder.Services.Configure<Equibles.Media.BusinessLogic.Configuration.FileStorageOptions>(
    builder.Configuration.GetSection("FileStorage")
);
builder.Services.Configure<Equibles.Media.HostedService.Configuration.FileBackfillOptions>(
    builder.Configuration.GetSection("FileBackfill")
);
builder.Services.Configure<Equibles.Media.HostedService.Configuration.BlobSweepOptions>(
    builder.Configuration.GetSection("BlobSweep")
);

builder.Services.AddHttpClient();

// AutoWire OSS business logic services
builder.Services.AutoWireServicesFrom<Equibles.Errors.BusinessLogic.ErrorManager>();
builder.Services.AutoWireServicesFrom<Equibles.CommonStocks.BusinessLogic.EquityIdentityManager>();
builder.Services.AutoWireServicesFrom<Equibles.Media.BusinessLogic.FileManager>();
builder.Services.AutoWireServicesFrom<Equibles.Sec.BusinessLogic.SecDocumentHtmlNormalizer>();
builder.Services.AutoWireServicesFrom<Equibles.InsiderTrading.BusinessLogic.InsiderTransactionPriceValidator>();

// Register the scrapers
builder.Services.AddSecWorker();
builder.Services.AddSecFinancialFactsWorker();
builder.Services.AddFinraWorker();
builder.Services.AddFredWorker();

// Prices, dividends and splits come from the install's Equibles account (an API key, or the Status page's Connect
// button); until one is connected the sync is idle. EquiblesApi:Enabled=false turns it off.
var equiblesApiOptions =
    builder.Configuration.GetSection(EquiblesApiOptions.SectionName).Get<EquiblesApiOptions>()
    ?? new EquiblesApiOptions();
if (equiblesApiOptions.Enabled)
    builder.Services.AddEquiblesApiPriceWorker();

// Holdings valuation reads the stored closes.
builder.Services.AddScoped<
    Equibles.Core.Contracts.IStockPriceProvider,
    Equibles.Prices.Repositories.StoredStockPriceProvider
>();
builder.Services.AddCftcWorker();
builder.Services.AddCboeWorker();
builder.Services.AddCongressWorker();
builder.Services.AddHoldingsWorker();
builder.Services.AddMediaWorker();
builder.Services.AddCommonStocksWorker();
builder.Services.AddEquityMarketsWorker();
builder.Services.AddDelayedTradesWorker();

// Reads the stealth browser registered by AddCommonStocksWorker above to render the
// client-side FDA.gov advisory-committee calendar.
builder.Services.AddFdaCatalystWorker();
builder.Services.AddGovernmentContractsWorker();

var host = builder.Build();
host.Run();
