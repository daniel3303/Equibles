using System.Net;
using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.HostedService.Configuration;
using Equibles.CommonStocks.HostedService.Services;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.CommonStocks;

/// <summary>
/// Contract: <c>WebsiteDiscoveryService.Import</c> consults the registered
/// <c>IWebsiteSource</c>s in priority order, only hands later sources the stocks
/// earlier sources left unfilled, persists the first candidate that survives the
/// reachability probe, stamps definitive misses for the cooldown back-off, and
/// skips the stamp when a source errored so those stocks retry cleanly. Its
/// candidates are the current directory across markets: a verified venue issuer
/// is handed over with its venue identity, a legacy non-US presentation never is.
/// </summary>
public class WebsiteDiscoveryServiceTests
{
    private static DbContextOptions<EquiblesFinancialDbContext> NewDbOptions() =>
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;

    private static EquiblesFinancialDbContext NewContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static IServiceScopeFactory ScopeFactory(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext(options));
        services.AddScoped<EquityIssuerRepository>();
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static WebsiteDiscoveryService BuildSut(
        DbContextOptions<EquiblesFinancialDbContext> options,
        IEnumerable<IWebsiteSource> sources,
        HttpStatusCode probeStatus = HttpStatusCode.OK,
        int? batchSize = null,
        IBus bus = null,
        IServiceScopeFactory errorScopes = null,
        int? recheckBatchSize = null,
        IStealthBrowserClient sidecar = null,
        int unsharedSettledFrom = WebsiteDiscoveryVersion.UnsharedSettledFrom
    )
    {
        var stealth = sidecar ?? Substitute.For<IStealthBrowserClient>();
        if (sidecar == null)
            stealth.IsEnabled.Returns(false);
        var probe = new WebsiteProbeClient(
            new HttpClient(new FixedStatusHandler(probeStatus)),
            stealth,
            Substitute.For<ILogger<WebsiteProbeClient>>()
        );
        var discoveryOptions = new WebsiteDiscoveryOptions();
        if (batchSize.HasValue)
            discoveryOptions.BatchSize = batchSize.Value;
        if (recheckBatchSize.HasValue)
            discoveryOptions.RecheckBatchSize = recheckBatchSize.Value;
        return new WebsiteDiscoveryService(
            ScopeFactory(options),
            sources,
            probe,
            new ErrorReporter(
                errorScopes ?? Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<ILogger<WebsiteDiscoveryService>>(),
            Options.Create(discoveryOptions),
            bus ?? Substitute.For<IBus>()
        )
        {
            UnsharedSettledFrom = unsharedSettledFrom,
        };
    }

    private static async Task<EquityIssuer> SeedVenueStock(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string ticker,
        EquityIdentityState state,
        string lei = "R0MUWSFPU8MPRO8K5P83",
        string isin = "FR0000131104"
    )
    {
        using var ctx = NewContext(options);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker + " SA",
            LegalEntityIdentifier: lei,
            Isin: isin,
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: state,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        ctx.Set<EquityIssuer>().Add(stock);
        await ctx.SaveChangesAsync();
        return stock;
    }

    private static async Task<EquityIssuer> SeedStock(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string ticker,
        string website = null,
        DateTime? checkedAt = null,
        double marketCap = 0
    )
    {
        using var ctx = NewContext(options);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Cik: ticker.PadLeft(10, '0'),
            Name: ticker + " Inc",
            Website: website,
            WebsiteCheckedAt: checkedAt,
            MarketCapitalization: marketCap
        );
        ctx.Set<EquityIssuer>().Add(stock);
        await ctx.SaveChangesAsync();
        return stock;
    }

    private static async Task<EquityIssuer> Reload(
        DbContextOptions<EquiblesFinancialDbContext> options,
        Guid id
    )
    {
        using var ctx = NewContext(options);
        return await ctx.Set<EquityIssuer>().FirstAsync(s => s.Id == id);
    }

    [Fact]
    public async Task HigherPrioritySourceWins_AndLaterSourcesOnlySeeUnfilledStocks()
    {
        var options = NewDbOptions();
        EquityIssuer filled = await SeedStock(options, "AAA");
        EquityIssuer leftover = await SeedStock(options, "BBB");
        var primary = new StubSource(
            priority: 10,
            answers: new Dictionary<string, string> { ["AAA"] = "www.aaa.com" }
        );
        var fallback = new StubSource(
            priority: 20,
            answers: new Dictionary<string, string> { ["BBB"] = "www.bbb.com" }
        );

        await BuildSut(options, [fallback, primary]).Import(CancellationToken.None);

        (await Reload(options, filled.Id)).Website.Should().Be("https://www.aaa.com");
        (await Reload(options, leftover.Id)).Website.Should().Be("https://www.bbb.com");
        primary.SeenTickers.Should().BeEquivalentTo(["AAA", "BBB"]);
        fallback
            .SeenTickers.Should()
            .BeEquivalentTo(["BBB"], "AAA was already filled by the primary source");
    }

    [Fact]
    public async Task DefinitiveMissAcrossAllSources_StampsTheAttempt()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA");

        await BuildSut(options, [new StubSource(10, [])]).Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().BeNull();
        reloaded.WebsiteCheckedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DefinitiveMiss_OnABlankStoredWebsite_StoresNoWebsite()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "");

        await BuildSut(options, [new StubSource(10, [])]).Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().BeNull("an empty string is a missing website, stored as none");
        reloaded.WebsiteCheckedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task FailedProbe_FallsThroughToNextSource()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA");
        var primary = new StubSource(
            10,
            new Dictionary<string, string> { ["AAA"] = "www.dead-host.com" }
        );

        await BuildSut(options, [primary], HttpStatusCode.NotFound).Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().BeNull("the only candidate failed the reachability probe");
        reloaded
            .WebsiteCheckedAt.Should()
            .NotBeNull("a probed-and-dead candidate is a definitive miss");
    }

    [Fact]
    public async Task ThrowingSource_DoesNotBlockOthers_AndSkipsTheMissStamp()
    {
        var options = NewDbOptions();
        EquityIssuer found = await SeedStock(options, "AAA");
        EquityIssuer missed = await SeedStock(options, "BBB");
        var broken = new ThrowingSource(priority: 10);
        var working = new StubSource(
            20,
            new Dictionary<string, string> { ["AAA"] = "www.aaa.com" }
        );

        await BuildSut(options, [broken, working]).Import(CancellationToken.None);

        (await Reload(options, found.Id)).Website.Should().Be("https://www.aaa.com");
        EquityIssuer reloadedMiss = await Reload(options, missed.Id);
        reloadedMiss.Website.Should().BeNull();
        reloadedMiss
            .WebsiteCheckedAt.Should()
            .BeNull("a stock unanswered while a source errored deserves a clean retry next cycle");
    }

    [Fact]
    public async Task UnavailableSource_FallsThrough_WithoutAnErrorRow_AndSkipsTheMissStamp()
    {
        var options = NewDbOptions();
        EquityIssuer found = await SeedStock(options, "AAA");
        EquityIssuer missed = await SeedStock(options, "BBB");
        var throttled = new UnavailableSource(priority: 10);
        var working = new StubSource(
            20,
            new Dictionary<string, string> { ["AAA"] = "www.aaa.com" }
        );
        var errorScopes = Substitute.For<IServiceScopeFactory>();

        await BuildSut(options, [throttled, working], errorScopes: errorScopes)
            .Import(CancellationToken.None);

        (await Reload(options, found.Id)).Website.Should().Be("https://www.aaa.com");
        (await Reload(options, missed.Id))
            .WebsiteCheckedAt.Should()
            .BeNull("a stock unanswered during an outage retries next cycle");
        errorScopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task StocksInsideCooldown_AreNotAttempted()
    {
        var options = NewDbOptions();
        await SeedStock(options, "AAA", checkedAt: DateTime.UtcNow.AddDays(-1));
        EquityIssuer eligible = await SeedStock(
            options,
            "BBB",
            checkedAt: DateTime.UtcNow.AddDays(-90)
        );
        var source = new StubSource(10, new Dictionary<string, string> { ["BBB"] = "www.bbb.com" });

        await BuildSut(options, [source]).Import(CancellationToken.None);

        source
            .SeenTickers.Should()
            .BeEquivalentTo(["BBB"], "AAA was attempted within the cooldown window");
        (await Reload(options, eligible.Id)).Website.Should().Be("https://www.bbb.com");
    }

    [Fact]
    public async Task FilledStocks_AreNeverCandidates()
    {
        var options = NewDbOptions();
        await SeedStock(options, "AAA", website: "https://www.already.com");
        var source = new StubSource(10, []);

        await BuildSut(options, [source]).Import(CancellationToken.None);

        source.SeenTickers.Should().BeEmpty();
    }

    [Fact]
    public async Task LargestMarketCapStocks_AreAttemptedFirst()
    {
        var options = NewDbOptions();
        // A bounded batch must drain the high-value companies before obscure ones, regardless of
        // ticker — a single bad bulk run can leave thousands pending and alphabetical order would
        // bury the large caps behind them.
        await SeedStock(options, "AAA", marketCap: 1_000_000);
        await SeedStock(options, "ZZZ", marketCap: 1_000_000_000);
        await SeedStock(options, "MMM", marketCap: 50_000_000);
        var source = new StubSource(10, []);

        await BuildSut(options, [source], batchSize: 2).Import(CancellationToken.None);

        source
            .SeenTickers.Should()
            .BeEquivalentTo(
                ["ZZZ", "MMM"],
                "the two largest caps are attempted first; the tiny AAA waits for the next cycle"
            );
    }

    [Fact]
    public async Task VerifiedVenueIssuer_IsACandidate_WithItsVenueIdentity_AndTheEventNamesItsVenue()
    {
        var options = NewDbOptions();
        EquityIssuer paris = await SeedVenueStock(options, "BNP", EquityIdentityState.Verified);
        EquityIssuer nyse = await SeedStock(options, "BNP");
        var source = new StubSource(
            10,
            new Dictionary<string, string> { ["BNP"] = "www.example-bank.com" }
        );
        var bus = Substitute.For<IBus>();

        await BuildSut(options, [source], bus: bus).Import(CancellationToken.None);

        var venueStock = source.SeenStocks.Should().ContainSingle(s => s.Id == paris.Id).Subject;
        venueStock.Cik.Should().BeNull();
        venueStock.LegalEntityIdentifier.Should().Be("R0MUWSFPU8MPRO8K5P83");
        venueStock.Isin.Should().Be("FR0000131104");
        venueStock.MarketIdentifierCode.Should().Be("XPAR");
        venueStock.MarketCountryCode.Should().Be("FR");
        venueStock.Symbol.Should().Be("XPAR:BNP");
        var usStock = source.SeenStocks.Should().ContainSingle(s => s.Id == nyse.Id).Subject;
        usStock.MarketCountryCode.Should().Be("US");
        usStock.MarketIdentifierCode.Should().BeNull();
        usStock.Symbol.Should().Be("BNP");

        (await Reload(options, paris.Id)).Website.Should().Be("https://www.example-bank.com");
        await bus.Received(1)
            .Publish(
                Arg.Is<StockWebsiteDiscovered>(e =>
                    e.CommonStockId == paris.Id
                    && e.Ticker == "BNP"
                    && e.MarketIdentifierCode == "XPAR"
                ),
                Arg.Any<CancellationToken>()
            );
        await bus.Received(1)
            .Publish(
                Arg.Is<StockWebsiteDiscovered>(e =>
                    e.CommonStockId == nyse.Id && e.MarketIdentifierCode == null
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task LegacyVenuePresentation_IsNeverACandidate()
    {
        var options = NewDbOptions();
        EquityIssuer legacy = await SeedVenueStock(options, "OLD", EquityIdentityState.Legacy);
        var source = new StubSource(10, new Dictionary<string, string> { ["OLD"] = "www.old.com" });

        await BuildSut(options, [source]).Import(CancellationToken.None);

        source.SeenTickers.Should().BeEmpty("an unverified non-US presentation is not directory");
        EquityIssuer reloaded = await Reload(options, legacy.Id);
        reloaded.Website.Should().BeNull();
        reloaded.WebsiteCheckedAt.Should().BeNull();
    }

    [Fact]
    public async Task DiscoveredWebsite_IsStampedWithTheCurrentVersion_AndNotRechecked()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA");
        var source = new StubSource(10, new Dictionary<string, string> { ["AAA"] = "www.aaa.com" });

        await BuildSut(options, [source]).Import(CancellationToken.None);

        (await Reload(options, stock.Id))
            .WebsiteDiscoveryVersion.Should()
            .Be(WebsiteDiscoveryVersion.Current);
        source.RecheckedStocks.Should().BeEmpty();
    }

    [Fact]
    public async Task Recheck_ReplacesADisownedWebsite_AndCascadesIntoIrDiscovery()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "https://amazon.com");
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.aaa.com" }
        );
        var bus = Substitute.For<IBus>();

        await BuildSut(options, [source], bus: bus).Import(CancellationToken.None);

        source
            .RecheckedStocks.Should()
            .ContainSingle()
            .Which.Website.Should()
            .Be("https://amazon.com");
        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().Be("https://www.aaa.com");
        reloaded
            .WebsiteCheckedAt.Should()
            .NotBeNull("IR discovery re-admits a stock whose website changed after its last probe");
        reloaded.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        await bus.Received(1)
            .Publish(
                Arg.Is<StockWebsiteDiscovered>(e =>
                    e.CommonStockId == stock.Id && e.Website == "https://www.aaa.com"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Recheck_WithoutAReplacement_KeepsTheWebsite_AndRunsOnce()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "https://www.aaa.com");
        var source = new StubSource(10, []);
        var sut = BuildSut(options, [source]);

        await sut.Import(CancellationToken.None);
        await sut.Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().Be("https://www.aaa.com");
        reloaded.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        source.RecheckedStocks.Should().ContainSingle("a stamped website is not re-checked again");
    }

    [Fact]
    public async Task Recheck_WhoseReplacementFailsTheProbe_KeepsTheWebsite_AndDefersADay()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "https://amazon.com");
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.dead-host.com" }
        );
        var sut = BuildSut(options, [source], HttpStatusCode.NotFound);

        await sut.Import(CancellationToken.None);
        await sut.Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().Be("https://amazon.com");
        reloaded
            .WebsiteDiscoveryVersion.Should()
            .Be(
                0,
                "a probe that could not run reads as a dead site, so the stock gets a second try"
            );
        reloaded.WebsiteRecheckProbeFailedAt.Should().NotBeNull();
        source.RecheckedStocks.Should().ContainSingle("the retry waits a day");
    }

    [Fact]
    public async Task Recheck_WhoseReplacementFailsTheProbeAgainADayLater_IsSettled()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "https://amazon.com");
        using (var ctx = NewContext(options))
        {
            var seeded = await ctx.Set<EquityIssuer>().FirstAsync(s => s.Id == stock.Id);
            seeded.WebsiteRecheckProbeFailedAt = DateTime.UtcNow.AddDays(-2);
            await ctx.SaveChangesAsync();
        }
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.dead-host.com" }
        );

        await BuildSut(options, [source], HttpStatusCode.NotFound).Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().Be("https://amazon.com");
        reloaded.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        reloaded.WebsiteRecheckProbeFailedAt.Should().BeNull();
    }

    private const string ControlSite = "https://control.example.com";

    // Renders the control site and the named addresses; everything else gets the verdict.
    private static IStealthBrowserClient Sidecar(
        StealthFetchResult verdict,
        params string[] rendering
    )
    {
        var sidecar = Substitute.For<IStealthBrowserClient>();
        sidecar.IsEnabled.Returns(true);
        sidecar
            .TryFetchHtml(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                call.Arg<string>() == ControlSite || rendering.Contains(call.Arg<string>())
                    ? StealthFetchResult.Rendered("<html></html>")
                    : verdict
            );
        return sidecar;
    }

    private static async Task SeedControlSite(DbContextOptions<EquiblesFinancialDbContext> options)
    {
        EquityIssuer control = await SeedStock(
            options,
            "CTRL",
            website: ControlSite,
            checkedAt: Long,
            marketCap: 1_000_000
        );
        using var ctx = NewContext(options);
        var seeded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == control.Id);
        seeded.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        seeded.WebsiteLivenessCheckedAt = DateTime.UtcNow;
        await ctx.SaveChangesAsync();
    }

    private static async Task<EquityIssuer> SeedStoredWebsite(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string website,
        DateTime? firstDeadReading = null,
        string ticker = "AAA"
    )
    {
        EquityIssuer stock = await SeedStock(options, ticker, website: website, checkedAt: Long);
        using var ctx = NewContext(options);
        var seeded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        seeded.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        seeded.WebsiteRecheckProbeFailedAt = firstDeadReading;
        await ctx.SaveChangesAsync();
        return seeded;
    }

    private static readonly DateTime Long = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Liveness_CandidateQuery_TranslatesOnPostgres()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation")
            .Options;
        using var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

        var sql = ctx.Set<EquityIssuer>()
            .Where(
                WebsiteDiscoveryService.PendingLivenessCheck(1, DateTime.UtcNow, DateTime.UtcNow)
            )
            .OrderBy(s => s.WebsiteLivenessCheckedAt != null)
            .ThenBy(s => s.WebsiteLivenessCheckedAt)
            .ToQueryString();

        sql.Should().Contain("WebsiteLivenessCheckedAt");
    }

    [Fact]
    public async Task Liveness_AnsweringSite_IsStamped_WithoutReopeningIrDiscovery()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStoredWebsite(options, "https://aaa.com");

        await BuildSut(options, [new StubSource(1, [])]).Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.WebsiteLivenessCheckedAt.Should().NotBeNull();
        reloaded.WebsiteCheckedAt.Should().Be(Long);
    }

    [Fact]
    public async Task Liveness_FirstDeadReading_KeepsTheWebsite_AndWaitsADay()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        EquityIssuer stock = await SeedStoredWebsite(options, "https://gone.example.com");
        var sidecar = Sidecar(StealthFetchResult.PageUnavailable);
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            sidecar: sidecar
        );

        await sut.Import(CancellationToken.None);
        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.Website.Should().Be("https://gone.example.com");
        reloaded.WebsiteRecheckProbeFailedAt.Should().NotBeNull();
        await sidecar
            .Received(1)
            .TryFetchHtml("https://gone.example.com", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Liveness_SecondDeadReading_ClearsTheWebsite_SoDiscoverySeeksAnother()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://gone.example.com",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            sidecar: Sidecar(StealthFetchResult.PageUnavailable)
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.Website.Should().BeNull();
        reloaded.WebsiteRecheckProbeFailedAt.Should().BeNull();
        reloaded.WebsiteLivenessCheckedAt.Should().NotBeNull();
        WebsiteDiscoveryService
            .PendingDiscovery(DateTime.UtcNow)
            .Compile()(reloaded)
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task Discovery_FillingAClearedSite_StampsItsLiveness()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA");
        DateTime clearedAt = DateTime.UtcNow.AddDays(-5);
        using (var seed = NewContext(options))
        {
            var row = await seed.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
            row.WebsiteLivenessCheckedAt = clearedAt;
            await seed.SaveChangesAsync();
        }
        var sut = BuildSut(
            options,
            [new StubSource(1, new() { ["AAA"] = "https://www.new-home.example.com" })]
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.Website.Should().Be("https://www.new-home.example.com");
        reloaded.WebsiteLivenessCheckedAt.Should().BeAfter(clearedAt);
    }

    [Fact]
    public async Task Liveness_RetiredPathOnALiveSite_FallsBackToTheSiteRoot_AndCascades()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://aaa.com/investors",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );
        var bus = Substitute.For<IBus>();
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            bus: bus,
            sidecar: Sidecar(StealthFetchResult.PageUnavailable, "https://aaa.com")
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        (await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id))
            .Website.Should()
            .Be("https://aaa.com");
        await bus.Received(1).Publish(Arg.Any<StockWebsiteDiscovered>());
    }

    [Fact]
    public async Task Liveness_ARetiredPathWhoseRootCannotBeRead_KeepsTheWebsite()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://aaa.com/investors",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );
        var sidecar = Sidecar(StealthFetchResult.PageUnavailable);
        sidecar
            .TryFetchHtml("https://aaa.com", Arg.Any<CancellationToken>())
            .Returns(StealthFetchResult.SidecarUnavailable);
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            sidecar: sidecar
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        (await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id))
            .Website.Should()
            .Be("https://aaa.com/investors");
    }

    [Fact]
    public async Task Liveness_RenderTimeout_IsNoEvidenceAgainstTheSite()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://slow.example.com",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.ServiceUnavailable,
            sidecar: Sidecar(StealthFetchResult.SidecarUnavailable)
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.Website.Should().Be("https://slow.example.com");
        reloaded.WebsiteRecheckProbeFailedAt.Should().BeNull();
        reloaded.WebsiteLivenessCheckedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Liveness_AWholeBatchOfDeadSites_StillSettles()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        var firstReading = DateTime.UtcNow.AddDays(-2);
        for (var i = 0; i < 12; i++)
            await SeedStoredWebsite(options, $"https://site{i}.example.com", firstReading, $"T{i}");
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            sidecar: Sidecar(StealthFetchResult.PageUnavailable)
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        (await ctx.Set<EquityIssuer>().CountAsync(s => s.Website != null)).Should().Be(1);
    }

    [Fact]
    public async Task Liveness_WhileNoControlSiteRenders_SetsItsDeadReadingsAside()
    {
        var options = NewDbOptions();
        await SeedControlSite(options);
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://site.example.com",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );
        var sidecar = Substitute.For<IStealthBrowserClient>();
        sidecar.IsEnabled.Returns(true);
        sidecar
            .TryFetchHtml(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(StealthFetchResult.PageUnavailable);
        var sut = BuildSut(
            options,
            [new StubSource(1, [])],
            HttpStatusCode.NotFound,
            sidecar: sidecar
        );

        await sut.Import(CancellationToken.None);

        using var ctx = NewContext(options);
        var reloaded = await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id);
        reloaded.Website.Should().Be("https://site.example.com");
        reloaded.WebsiteRecheckProbeFailedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Liveness_WithoutASidecar_NeverClearsAWebsite()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStoredWebsite(
            options,
            "https://walled.example.com",
            firstDeadReading: DateTime.UtcNow.AddDays(-2)
        );

        await BuildSut(options, [new StubSource(1, [])], HttpStatusCode.Forbidden)
            .Import(CancellationToken.None);

        using var ctx = NewContext(options);
        (await ctx.Set<EquityIssuer>().SingleAsync(s => s.Id == stock.Id))
            .Website.Should()
            .Be("https://walled.example.com");
    }

    [Fact]
    public async Task Recheck_RunsOneBatchPerCycle_AndNeverChainsTheWorker()
    {
        var options = NewDbOptions();
        EquityIssuer large = await SeedStock(
            options,
            "AAA",
            website: "https://www.aaa.com",
            marketCap: 2e9
        );
        EquityIssuer small = await SeedStock(
            options,
            "BBB",
            website: "https://www.bbb.com",
            marketCap: 1e9
        );

        var more = await BuildSut(options, [new StubSource(10, [])], recheckBatchSize: 1)
            .DiscoverBatch(CancellationToken.None);

        more.Should().BeFalse("chaining would also re-run discovery's retries every few seconds");
        (await Reload(options, large.Id))
            .WebsiteDiscoveryVersion.Should()
            .Be(WebsiteDiscoveryVersion.Current);
        (await Reload(options, small.Id)).WebsiteDiscoveryVersion.Should().Be(0);
    }

    [Fact]
    public async Task Recheck_SourceError_LeavesTheVersionForARetry()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedStock(options, "AAA", website: "https://amazon.com");
        var source = new StubSource(10, [], recheckFails: true);

        await BuildSut(options, [source]).Import(CancellationToken.None);

        EquityIssuer reloaded = await Reload(options, stock.Id);
        reloaded.Website.Should().Be("https://amazon.com");
        reloaded.WebsiteDiscoveryVersion.Should().Be(0);
    }

    private static async Task<EquityIssuer> SeedJudgedWebsite(
        DbContextOptions<EquiblesFinancialDbContext> options,
        string ticker,
        string website,
        int version,
        double marketCap = 0,
        bool active = true,
        DateTime? livenessCheckedAt = null,
        DateTime? probeFailedAt = null
    )
    {
        using var ctx = NewContext(options);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Active: active,
            Cik: ticker.PadLeft(10, '0'),
            Name: ticker + " Inc",
            Website: website,
            WebsiteCheckedAt: Long,
            MarketCapitalization: marketCap
        );
        stock.WebsiteDiscoveryVersion = version;
        stock.WebsiteLivenessCheckedAt = livenessCheckedAt;
        stock.WebsiteRecheckProbeFailedAt = probeFailedAt;
        ctx.Set<EquityIssuer>().Add(stock);
        await ctx.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public void Recheck_CandidateQuery_TranslatesOnPostgres()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation")
            .Options;
        using var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

        var sql = WebsiteDiscoveryService
            .RecheckCandidates(
                ctx.Set<EquityIssuer>(),
                WebsiteDiscoveryVersion.Current,
                DateTime.UtcNow
            )
            .Take(500)
            .ToQueryString();

        sql.Should().Contain("WebsiteDiscoveryVersion");
    }

    // A bump scoped to shared hosts: the current rules change a website held alone only when it
    // was judged before version 1.
    [Fact]
    public async Task Recheck_HandsOverWebsitesSharingAHost_Flagged_AndSettlesOneHeldAlone()
    {
        var options = NewDbOptions();
        await SeedJudgedWebsite(options, "AAA", "https://www.shared.com", version: 1);
        await SeedJudgedWebsite(options, "BBB", "https://ir.shared.com", version: 1);
        var recentProbe = DateTime.UtcNow.AddDays(-1);
        EquityIssuer alone = await SeedJudgedWebsite(
            options,
            "CCC",
            "https://www.alone.com",
            version: 1,
            livenessCheckedAt: recentProbe
        );
        await SeedJudgedWebsite(options, "DDD", "https://www.unjudged.com", version: 0);
        var source = new StubSource(10, []);

        await BuildSut(options, [source], unsharedSettledFrom: 1).Import(CancellationToken.None);

        source
            .RecheckedStocks.Select(s => (s.Ticker, s.SharesWebsiteHost))
            .Should()
            .BeEquivalentTo([("AAA", true), ("BBB", true), ("DDD", false)]);
        EquityIssuer settled = await Reload(options, alone.Id);
        settled.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        settled.Website.Should().Be("https://www.alone.com");
        settled.WebsiteCheckedAt.Should().Be(Long);
        settled.WebsiteLivenessCheckedAt.Should().Be(recentProbe);
        settled.WebsiteRecheckProbeFailedAt.Should().BeNull();
    }

    [Fact]
    public async Task Recheck_SettlesEveryWebsiteHeldAlone_InOneCycle()
    {
        var options = NewDbOptions();
        var seeded = new List<EquityIssuer>();
        foreach (var ticker in new[] { "aaa", "bbb", "ccc" })
        {
            seeded.Add(
                await SeedJudgedWebsite(options, ticker, $"https://www.{ticker}.com", version: 1)
            );
        }
        var source = new StubSource(10, []);

        await BuildSut(options, [source], recheckBatchSize: 1, unsharedSettledFrom: 1)
            .Import(CancellationToken.None);

        source.RecheckedStocks.Should().BeEmpty();
        foreach (var stock in seeded)
        {
            (await Reload(options, stock.Id))
                .WebsiteDiscoveryVersion.Should()
                .Be(WebsiteDiscoveryVersion.Current);
        }
    }

    [Fact]
    public async Task Recheck_TakesEveryPendingIssuerOnAHostTheBatchShares()
    {
        var options = NewDbOptions();
        EquityIssuer mover = await SeedJudgedWebsite(
            options,
            "AAA",
            "https://www.shared.com",
            version: 1,
            marketCap: 2e9
        );
        EquityIssuer stayer = await SeedJudgedWebsite(
            options,
            "BBB",
            "https://shared.com/fund",
            version: 1,
            marketCap: 1e6
        );
        EquityIssuer waiting = await SeedJudgedWebsite(
            options,
            "CCC",
            "https://www.other.com",
            version: 0,
            marketCap: 1e9
        );
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.aaa-own.com" }
        );

        await BuildSut(options, [source], recheckBatchSize: 1).Import(CancellationToken.None);

        source
            .RecheckedStocks.Select(s => s.Ticker)
            .Should()
            .BeEquivalentTo(
                ["AAA", "BBB"],
                "the host's other issuer is read while the host is still shared"
            );
        (await Reload(options, mover.Id)).Website.Should().Be("https://www.aaa-own.com");
        (await Reload(options, stayer.Id))
            .WebsiteDiscoveryVersion.Should()
            .Be(WebsiteDiscoveryVersion.Current);
        (await Reload(options, waiting.Id)).WebsiteDiscoveryVersion.Should().Be(0);
    }

    [Fact]
    public async Task Recheck_ClearsADisownedSharedHost_WhoseOtherHoldersMovedAway_SoDiscoveryLooksAgain()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedJudgedWebsite(
            options,
            "AAA",
            "https://www.platform.com",
            version: 1,
            probeFailedAt: DateTime.UtcNow.AddDays(-2)
        );
        await SeedJudgedWebsite(options, "BBB", "https://platform.com", version: 1);
        await SeedJudgedWebsite(options, "CCC", "https://vote.platform.com", version: 1);
        var source = new StubSource(
            10,
            new Dictionary<string, string> { ["AAA"] = "www.aaa.com" },
            replacements: new Dictionary<string, string>
            {
                ["BBB"] = "www.bbb.com",
                ["CCC"] = "www.ccc.com",
            },
            clears: ["AAA"]
        );
        var sut = BuildSut(options, [source]);

        await sut.Import(CancellationToken.None);

        EquityIssuer cleared = await Reload(options, stock.Id);
        cleared.Website.Should().BeNull();
        cleared.WebsiteCheckedAt.Should().BeNull();
        cleared
            .WebsiteLivenessCheckedAt.Should()
            .NotBeNull("the SEC company sync reads an emptied website with this stamp as removed");
        cleared.WebsiteRecheckProbeFailedAt.Should().BeNull();
        cleared.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);

        await sut.Import(CancellationToken.None);

        (await Reload(options, stock.Id)).Website.Should().Be("https://www.aaa.com");
    }

    [Fact]
    public async Task Recheck_KeepsASharedHostEveryHolderDisowns_WhenNoneMoved()
    {
        var options = NewDbOptions();
        EquityIssuer first = await SeedJudgedWebsite(
            options,
            "AAA",
            "https://www.family.com",
            version: 1
        );
        EquityIssuer second = await SeedJudgedWebsite(
            options,
            "BBB",
            "https://family.com/fund-b",
            version: 1
        );
        var source = new StubSource(10, [], clears: ["AAA", "BBB"]);

        await BuildSut(options, [source]).Import(CancellationToken.None);

        foreach (
            var (id, website) in new[] { (first.Id, first.Website), (second.Id, second.Website) }
        )
        {
            EquityIssuer kept = await Reload(options, id);
            kept.Website.Should().Be(website, "a joint proxy can disown a family's own site");
            kept.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        }
    }

    [Fact]
    public async Task Recheck_KeepsADisownedSharedHost_WhileAnotherHolderStaysOnIt()
    {
        var options = NewDbOptions();
        await SeedJudgedWebsite(options, "AAA", "https://www.shared.com", version: 1);
        EquityIssuer disowned = await SeedJudgedWebsite(
            options,
            "BBB",
            "https://shared.com/b",
            version: 1
        );
        await SeedJudgedWebsite(options, "CCC", "https://ir.shared.com", version: 1);
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.aaa-own.com" },
            clears: ["BBB"]
        );

        await BuildSut(options, [source]).Import(CancellationToken.None);

        EquityIssuer kept = await Reload(options, disowned.Id);
        kept.Website.Should().Be("https://shared.com/b");
        kept.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
    }

    [Fact]
    public async Task Recheck_DisownedSharedHost_WaitsForAHolderDeferredAfterAFailedProbe()
    {
        var options = NewDbOptions();
        await SeedJudgedWebsite(options, "AAA", "https://www.shared.com", version: 1);
        EquityIssuer disowned = await SeedJudgedWebsite(
            options,
            "BBB",
            "https://shared.com/b",
            version: 1
        );
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.dead-host.com" },
            clears: ["BBB"]
        );
        var sut = BuildSut(options, [source], HttpStatusCode.NotFound);

        await sut.Import(CancellationToken.None);
        await sut.Import(CancellationToken.None);

        EquityIssuer waiting = await Reload(options, disowned.Id);
        waiting.Website.Should().Be("https://shared.com/b");
        waiting
            .WebsiteDiscoveryVersion.Should()
            .Be(1, "its host's other holder is not settled yet");
        source
            .RecheckedStocks.Where(s => s.Ticker == "BBB")
            .Select(s => s.SharesWebsiteHost)
            .Should()
            .Equal(true, true);
    }

    [Fact]
    public async Task Recheck_ALaterSourceReplacingADisownedSharedHost_Stands()
    {
        var options = NewDbOptions();
        EquityIssuer stock = await SeedJudgedWebsite(
            options,
            "AAA",
            "https://www.shared.com",
            version: 1
        );
        await SeedJudgedWebsite(options, "BBB", "https://shared.com/b", version: 1);
        var disowning = new StubSource(10, [], clears: ["AAA"]);
        var replacing = new StubSource(
            20,
            [],
            replacements: new Dictionary<string, string> { ["AAA"] = "www.aaa-own.com" }
        );

        await BuildSut(options, [disowning, replacing]).Import(CancellationToken.None);

        (await Reload(options, stock.Id)).Website.Should().Be("https://www.aaa-own.com");
    }

    [Fact]
    public async Task Recheck_ClearingAnswerForAWebsiteHeldAlone_OnlyStampsIt()
    {
        var options = NewDbOptions();
        var recentProbe = DateTime.UtcNow.AddDays(-1);
        EquityIssuer stock = await SeedJudgedWebsite(
            options,
            "AAA",
            "https://www.alone.com",
            version: 0,
            livenessCheckedAt: recentProbe
        );
        var source = new StubSource(10, [], clears: ["AAA"]);

        await BuildSut(options, [source]).Import(CancellationToken.None);

        source.RecheckedStocks.Should().ContainSingle().Which.SharesWebsiteHost.Should().BeFalse();
        EquityIssuer kept = await Reload(options, stock.Id);
        kept.Website.Should().Be("https://www.alone.com");
        kept.WebsiteCheckedAt.Should().Be(Long);
        kept.WebsiteLivenessCheckedAt.Should().Be(recentProbe);
        kept.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
    }

    [Fact]
    public async Task Recheck_OutsideTheDirectory_StoresAReplacement_WithoutAnEvent()
    {
        var options = NewDbOptions();
        EquityIssuer retailer = await SeedJudgedWebsite(
            options,
            "RET",
            "https://amazon.com",
            version: 1,
            marketCap: 2e12
        );
        EquityIssuer departed = await SeedJudgedWebsite(
            options,
            "OLD",
            "https://www.amazon.com",
            version: 0,
            active: false
        );
        var source = new StubSource(
            10,
            [],
            replacements: new Dictionary<string, string> { ["OLD"] = "www.old-own.com" }
        );
        var bus = Substitute.For<IBus>();

        await BuildSut(options, [source], bus: bus).Import(CancellationToken.None);

        source
            .RecheckedStocks.Select(s => (s.Ticker, s.SharesWebsiteHost))
            .Should()
            .BeEquivalentTo([("RET", true), ("OLD", true)]);
        EquityIssuer replaced = await Reload(options, departed.Id);
        replaced.Website.Should().Be("https://www.old-own.com");
        replaced.WebsiteDiscoveryVersion.Should().Be(WebsiteDiscoveryVersion.Current);
        (await Reload(options, retailer.Id)).Website.Should().Be("https://amazon.com");
        await bus.DidNotReceive()
            .Publish(Arg.Any<StockWebsiteDiscovered>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Recheck_OutsideTheDirectory_WithoutAReplacement_IsStampedOnce()
    {
        var options = NewDbOptions();
        EquityIssuer departed = await SeedJudgedWebsite(
            options,
            "OLD",
            "https://www.old.com",
            version: 0,
            active: false
        );
        var source = new StubSource(10, []);
        var sut = BuildSut(options, [source]);

        await sut.Import(CancellationToken.None);
        await sut.Import(CancellationToken.None);

        source.RecheckedStocks.Should().ContainSingle();
        (await Reload(options, departed.Id))
            .WebsiteDiscoveryVersion.Should()
            .Be(WebsiteDiscoveryVersion.Current);
    }

    private sealed class StubSource : IWebsiteSource
    {
        private readonly Dictionary<string, string> _answers;
        private readonly Dictionary<string, string> _replacements;
        private readonly HashSet<string> _clears;
        private readonly bool _recheckFails;

        public StubSource(
            int priority,
            Dictionary<string, string> answers,
            Dictionary<string, string> replacements = null,
            bool recheckFails = false,
            IEnumerable<string> clears = null
        )
        {
            Priority = priority;
            _answers = answers;
            _replacements = replacements ?? [];
            _recheckFails = recheckFails;
            _clears = clears?.ToHashSet() ?? [];
        }

        public List<string> SeenTickers { get; } = [];

        public List<WebsiteSourceStock> RecheckedStocks { get; } = [];

        public List<WebsiteSourceStock> SeenStocks { get; } = [];

        public int Priority { get; }

        public string Name => $"stub-{Priority}";

        public Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
            IReadOnlyList<WebsiteSourceStock> stocks,
            CancellationToken cancellationToken
        )
        {
            SeenTickers.AddRange(stocks.Select(s => s.Ticker));
            SeenStocks.AddRange(stocks);
            IReadOnlyDictionary<Guid, string> result = stocks
                .Where(s => _answers.ContainsKey(s.Ticker))
                .ToDictionary(s => s.Id, s => _answers[s.Ticker]);
            return Task.FromResult(result);
        }

        public Task<IReadOnlyDictionary<Guid, string>> FindReplacements(
            IReadOnlyList<WebsiteSourceStock> stocks,
            CancellationToken cancellationToken
        )
        {
            if (_recheckFails)
                throw new InvalidOperationException("filings store down");
            RecheckedStocks.AddRange(stocks);
            IReadOnlyDictionary<Guid, string> result = stocks
                .Where(s => _replacements.ContainsKey(s.Ticker) || _clears.Contains(s.Ticker))
                .ToDictionary(
                    s => s.Id,
                    s => _clears.Contains(s.Ticker) ? null : _replacements[s.Ticker]
                );
            return Task.FromResult(result);
        }
    }

    private sealed class ThrowingSource : IWebsiteSource
    {
        public ThrowingSource(int priority) => Priority = priority;

        public int Priority { get; }

        public string Name => "throwing";

        public Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
            IReadOnlyList<WebsiteSourceStock> stocks,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("source backend down");
    }

    private sealed class UnavailableSource : IWebsiteSource
    {
        public UnavailableSource(int priority) => Priority = priority;

        public int Priority { get; }

        public string Name => "unavailable";

        public Task<IReadOnlyDictionary<Guid, string>> FindWebsites(
            IReadOnlyList<WebsiteSourceStock> stocks,
            CancellationToken cancellationToken
        ) =>
            throw new WebsiteSourceUnavailableException(
                "throttled",
                new HttpRequestException("429")
            );
    }

    private sealed class FixedStatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        public FixedStatusHandler(HttpStatusCode status) => _status = status;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(_status));
    }
}
