using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Yahoo.Contracts;
using Equibles.Integrations.Yahoo.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.TestSupport;
using Equibles.Worker;
using Equibles.Yahoo.Data;
using Equibles.Yahoo.HostedService.Configuration;
using Equibles.Yahoo.HostedService.Services;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Yahoo;

/// <summary>
/// A depositary listing keeps the feed's own pair, because its cover page counts another unit.
/// That trust fails when the feed itself counts the shares behind the receipts: QH (900 ordinary
/// shares per receipt on its registered title) stored 88.0B shares and a $290B market cap against
/// about $11M, and the pair agreed with the close, so nothing downstream could see it.
/// </summary>
public class YahooPriceImportServiceDepositaryFeedBasisTests
{
    private const string Title =
        "American depositary shares, each representing 900 Class A ordinary shares, par value US$0.0001 per share";

    // The issuer's own cover-page count of ordinary shares.
    private const long CoverPageShares = 996_950_139;

    private sealed class Harness
    {
        private readonly DbContextOptions<EquiblesFinancialDbContext> _dbOptions;
        public IYahooFinanceClient Client { get; } = Substitute.For<IYahooFinanceClient>();
        public YahooPriceImportService Sut { get; }

        public Harness()
        {
            _dbOptions = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            var shares = Substitute.For<ISharesOutstandingProvider>();
            // What a 1-for-30 change of the deposit ratio, recorded as a split, would restate
            // the count to: out of the feed base's range, which is why the check reads it as filed.
            shares
                .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
                .Returns(CoverPageShares / 30);
            shares
                .GetCorroboratedSharesOutstanding(
                    Arg.Any<EquityIssuer>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(CoverPageShares);
            shares
                .IsForeignPrivateIssuer(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
                .Returns(true);
            var services = new ServiceCollection();
            services.AddScoped(_ => NewContext());
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<EquityListingRepository>();
            services.AddScoped<EquityDailyStockPriceRepository>();
            services.AddScoped(_ => shares);
            var scopeFactory = services
                .BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();
            Sut = new YahooPriceImportService(
                scopeFactory,
                Substitute.For<ILogger<YahooPriceImportService>>(),
                Client,
                new TickerMapService(scopeFactory),
                new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
                Options.Create(new WorkerOptions()),
                Options.Create(new YahooPriceScraperOptions())
            );
        }

        public EquiblesFinancialDbContext NewContext()
        {
            var context = new EquiblesFinancialDbContext(
                _dbOptions,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new YahooModuleConfiguration(),
                }
            );
            context.Database.EnsureCreated();
            return context;
        }

        public void Seed(long storedShares, double storedMarketCap)
        {
            using var seed = NewContext();
            seed.Set<EquityIssuer>()
                .Add(
                    EquityIssuerSeed.Create(
                        Ticker: "QH",
                        ListedSecurityTitle: Title,
                        SharesOutStanding: storedShares,
                        MarketCapitalization: storedMarketCap
                    )
                );
            seed.SaveChanges();
        }

        public async Task<EquitySecurity> Stored()
        {
            await using var db = NewContext();
            return (
                await db.Set<EquityListing>()
                    .Include(listing => listing.Security)
                    .SingleAsync(listing => listing.Ticker == "QH")
            ).Security;
        }
    }

    [Fact]
    public async Task FeedCountingTheSharesBehindTheReceipts_StoresNoPair_AndClearsTheStoredOne()
    {
        var harness = new Harness();
        harness.Seed(storedShares: 88_028_561_135, storedMarketCap: 290_494_251_745.5);
        harness
            .Client.GetKeyStatistics("QH")
            .Returns(
                new KeyStatistics
                {
                    SharesOutstanding = 88_028_561_135,
                    ImpliedSharesOutstanding = 88_028_561_135,
                    MarketCapitalization = 290_494_251_745.5,
                }
            );

        await harness.Sut.ImportUsEnrichment(CancellationToken.None);

        var stored = await harness.Stored();
        stored.SharesOutstanding.Should().Be(0);
        stored.MarketCapitalization.Should().Be(0);
    }

    [Fact]
    public async Task FeedCountingReceipts_KeepsTheFeedsOwnPair()
    {
        var harness = new Harness();
        harness.Seed(storedShares: 0, storedMarketCap: 0);
        harness
            .Client.GetKeyStatistics("QH")
            .Returns(
                new KeyStatistics
                {
                    SharesOutstanding = 3_260_317,
                    MarketCapitalization = 10_759_046,
                }
            );

        await harness.Sut.ImportUsEnrichment(CancellationToken.None);

        var stored = await harness.Stored();
        stored.SharesOutstanding.Should().Be(3_260_317);
        stored.MarketCapitalization.Should().Be(10_759_046);
    }
}
