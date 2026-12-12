using System.Net;
using System.Text;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Esma.Models;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Equibles.Integrations.Gpw.SessionResults;
using Equibles.Prices.Data.Prices;
using Equibles.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a line Warsaw's register records as terminated is named from the exchange's session table of its last
/// listed day, its whole history read from the exchange's archive of that name, its issuer's LEI confirmed by GLEIF,
/// and it is stored as a withdrawn listing delisted on its last archived session with its traded sessions as
/// venue-owned bars on the basis of that session; its marker makes a rerun ask nothing. A share Warsaw still lists is
/// never read, an archive holding another line is refused for good, a page that cannot be read leaves the line due,
/// and a series holding daily price feed bars keeps them.
/// </summary>
public class RetiredLineServiceTests
{
    private const string Isin = "PLALMTL00023";
    private const string Lei = "2594004BZJVEE3TFD078";
    private static readonly DateOnly LastSession = new(2023, 11, 27);
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
    private static readonly EquityMarket Warsaw = EquityMarketCatalog.All.Single(market =>
        market.Code == "gpw"
    );

    private static byte[] Page(string name) =>
        File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Gpw", name)
        );

    private static byte[] SessionTable => Page("archive.2023-11-27.excerpt.html");

    private static byte[] History => Page("archive.instrument.ALUMETAL.excerpt.html");

    private static TerminatedLineRecord Alumetal() =>
        RetiredLineCandidatesTests.Recorded().Single(record => record.Isin == Isin);

    private sealed class Harness
    {
        public DelayedTradeDbFixture Db { get; } = new();
        public ITerminatedLineRegister Register { get; } =
            Substitute.For<ITerminatedLineRegister>();
        public GleifIdentityClient Gleif { get; } =
            Substitute.For<GleifIdentityClient>(
                new HttpClient(),
                NullLogger<GleifIdentityClient>.Instance
            );
        public EquityDirectoryIdentityImporter Importer { get; }
        public List<EquityDirectoryListingInput> Inputs { get; } = [];
        public RetiredLineService Service { get; }
        public EquityIssuer Stored { get; private set; }

        public Harness(params TerminatedLineRecord[] records)
        {
            Register.Authority.Returns("ESMA");
            Register
                .ListTerminatedShares(
                    Arg.Any<IReadOnlyCollection<string>>(),
                    Arg.Any<DateOnly>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(records.Length == 0 ? [Alumetal()] : records);
            Gleif
                .GetIssuerForLei(Lei, Arg.Any<CancellationToken>())
                .Returns(
                    new GleifIssuerIdentity
                    {
                        RequestedLei = Lei,
                        LegalEntityIdentifier = Lei,
                        LegalName = "ALUMETAL SPÓŁKA AKCYJNA",
                        EntityStatus = "ACTIVE",
                        RegistrationStatus = "LAPSED",
                        SourceUrl = new Uri("https://api.gleif.org/api/v1/lei-records/" + Lei),
                    }
                );
            // The identity write is the shared importer's (covered against PostgreSQL); here it stores the withdrawn line
            // the input describes, once.
            Importer = Substitute.For<EquityDirectoryIdentityImporter>(Db.ScopeFactory);
            Importer
                .ImportListing(Arg.Any<EquityDirectoryListingInput>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var input = call.Arg<EquityDirectoryListingInput>();
                    Inputs.Add(input);
                    Stored ??= SeedRetired(Db, input.Ticker, input.DelistedOn);
                    return Task.FromResult(Db.ListingOf(Stored).Id);
                });
            Service = new RetiredLineService(
                Db.ScopeFactory,
                [Register],
                Gleif,
                Importer,
                new DelayedTradeBarWriter(
                    Db.ScopeFactory,
                    NullLogger<DelayedTradeBarWriter>.Instance
                ),
                new RetiredLineRegisterState(),
                Options.Create(
                    new DelayedTradeScraperOptions
                    {
                        RetiredLinesPerPass = 4,
                        RetiredLinesRequestDelaySeconds = 0,
                        RetiredLineNameLookbackDays = 3,
                    }
                ),
                NullLogger<RetiredLineService>.Instance
            );
        }

        public Task<RetiredLinePass> Run(DelayedTradeTestHandler handler, DateTime? utcNow = null)
        {
            var source = new GpwSessionResultsSource(new HttpClient(handler));
            return Service.Run(Warsaw, source, source, utcNow ?? Now, CancellationToken.None);
        }

        public DelayedTradeImportPartition Marker()
        {
            using var context = Db.NewContext();
            return context
                .Set<DelayedTradeImportPartition>()
                .SingleOrDefault(row =>
                    row.Dataset == DelayedTradeDataset.RetiredLineHistory
                    && row.ScopeKey == "gpw:" + Isin
                );
        }
    }

    internal static EquityIssuer SeedRetired(
        DelayedTradeDbFixture db,
        string ticker,
        DateOnly? delistedOn,
        EquityIdentityState state = EquityIdentityState.Verified
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker,
            Isin: Isin,
            MarketCountryCode: "PL",
            MarketIdentifierCode: "XWAR",
            IdentityState: state,
            TradingCurrency: "PLN",
            QuoteUnitMultiplier: 1m,
            Active: false,
            DelistedOn: delistedOn
        );
        using var context = db.NewContext();
        context.Add(issuer);
        context.SaveChanges();
        return issuer;
    }

    private static DelayedTradeTestHandler Serving(params byte[][] pages) =>
        new(pages.Select(page => (HttpStatusCode.OK, page, (Uri)null)));

    [Fact]
    public async Task Run_StoresTheRetiredLineWithItsHistoryAndMarksIt()
    {
        var harness = new Harness();
        var handler = Serving(SessionTable, History);

        var pass = await harness.Run(handler);

        pass.Should().Be(new RetiredLinePass(2, 1, 0, null));
        handler
            .Requests.Select(uri => uri.ToString())
            .Should()
            .Equal(
                "https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=&date=27-11-2023",
                "https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=ALUMETAL"
            );
        var input = harness.Inputs.Single();
        input.Ticker.Should().Be("ALUMETAL", "the exchange's own short name, read from its table");
        input.Isin.Should().Be(Isin);
        input.LegalEntityIdentifier.Should().Be(Lei);
        input.RelatedIsins.Should().Equal(Isin);
        input.IssuerName.Should().Be("ALUMETAL SPÓŁKA AKCYJNA");
        input.DelistedOn.Should().Be(LastSession);
        input.ListedOn.Should().Be(new DateOnly(2014, 7, 17));
        input.MarketIdentifierCode.Should().Be("XWAR");
        input.MarketCountryCode.Should().Be("PL");
        input.TradingCurrency.Should().Be("PLN");
        input.QuoteUnitMultiplier.Should().Be(1m);
        input.DirectorySnapshotId.Should().BeNull();
        input
            .SourceUrl.Should()
            .Be("https://www.gpw.pl/archiwum-notowan-full?type=10&instrument=ALUMETAL");

        var listing = harness.Db.ListingOf(harness.Stored);
        var prices = harness.Db.Prices(listing.Id);
        prices.Should().HaveCount(20, "the excerpt holds 20 traded sessions and 12 without trades");
        prices.Should().OnlyContain(price => price.SourceTicker == "XWAR:" + Isin);
        prices.Should().OnlyContain(price => price.Volume > 0 && price.Date <= LastSession);
        prices[^1].Date.Should().Be(new DateOnly(2023, 5, 12));
        prices[^1].AdjustedClose.Should().Be(prices[^1].Close);
        var beforeDividend = prices.Single(price => price.Date == new DateOnly(2023, 4, 25));
        beforeDividend.Close.Should().Be(86.40m);
        beforeDividend
            .AdjustedClose.Should()
            .Be(Math.Round(86.40m * (79.30m / 1.0448m / 86.40m), 4, MidpointRounding.AwayFromZero));

        var marker = harness.Marker();
        marker.MatchedCount.Should().Be(1);
        marker.PartitionDate.Should().Be(LastSession);
        marker.IsinCount.Should().Be(32);
        marker.BarsInserted.Should().Be(20);
        marker.TermsUrl.Should().Be(GpwSessionResultsSource.Terms);
    }

    [Fact]
    public async Task Run_Again_AsksNothing()
    {
        var harness = new Harness();
        await harness.Run(Serving(SessionTable, History));
        var again = Serving();

        var pass = await harness.Run(again);

        pass.Should().Be(RetiredLinePass.Idle);
        again.Requests.Should().BeEmpty();
        await harness
            .Register.Received(1)
            .ListTerminatedShares(
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Run_AShareWarsawStillLists_IsNeverRead()
    {
        var harness = new Harness();
        harness.Db.SeedListing("AML", Isin, mic: "XWAR", country: "PL", currency: "PLN");
        var handler = Serving();

        var pass = await harness.Run(handler);

        pass.Should().Be(RetiredLinePass.Idle);
        handler.Requests.Should().BeEmpty();
        harness
            .Marker()
            .Should()
            .BeNull("the share stays a candidate while the register and the venue disagree");
    }

    [Fact]
    public async Task Run_TheLastSessionTableIsLookedForBeforeTheTermination()
    {
        var record = Alumetal() with
        {
            TerminatedAt = new DateTime(2023, 11, 28, 23, 59, 59, DateTimeKind.Utc),
        };
        var harness = new Harness(record);
        var noSession = Encoding.UTF8.GetBytes(
            Encoding
                .UTF8.GetString(Page("archive.2026-10-04.no-session.excerpt.html"))
                .Replace("(04-10-2026)", "(28-11-2023)", StringComparison.Ordinal)
        );
        var handler = Serving(noSession, SessionTable, History);

        var pass = await harness.Run(handler);

        pass.Stored.Should().Be(1);
        handler.Requests.Should().HaveCount(3);
        harness
            .Inputs.Single()
            .DelistedOn.Should()
            .Be(LastSession, "the archive's last session wins");
    }

    [Fact]
    public async Task Run_AnArchiveHoldingAnotherLine_IsRefusedForGood()
    {
        var harness = new Harness();
        var other = Encoding.UTF8.GetBytes(
            Encoding
                .UTF8.GetString(History)
                .Replace(">PLALMTL00023<", ">PLPKN0000018<", StringComparison.Ordinal)
        );
        var handler = Serving(SessionTable, other);

        var pass = await harness.Run(handler);

        pass.Should().Be(new RetiredLinePass(2, 0, 1, null));
        harness.Inputs.Should().BeEmpty();
        var marker = harness.Marker();
        marker.MatchedCount.Should().Be(0);
        marker.PartitionDate.Should().Be(LastSession);
        (await harness.Run(Serving())).Should().Be(RetiredLinePass.Idle);
    }

    [Fact]
    public async Task Run_AnArchivePageThatReadsWrong_LeavesTheLineDueAndStoresNothing()
    {
        var harness = new Harness();
        var html = Encoding.UTF8.GetString(History);
        var cut = Encoding.UTF8.GetBytes(
            html[..html.IndexOf("20-11-2023", StringComparison.Ordinal)]
        );

        var pass = await harness.Run(Serving(SessionTable, cut));

        pass.Error.Should().Contain("truncated");
        pass.Stored.Should().Be(0);
        harness.Inputs.Should().BeEmpty();
        harness.Marker().Should().BeNull();

        (await harness.Run(Serving()))
            .Should()
            .Be(RetiredLinePass.Idle, "the line waits out the day");

        var retry = await harness.Run(Serving(SessionTable, History), Now.AddDays(1));

        retry.Stored.Should().Be(1);
    }

    [Fact]
    public async Task Run_ALineWhosePageFails_WaitsADaySoTheLinesAfterItAreRead()
    {
        var talanx = RetiredLineCandidatesTests
            .Recorded()
            .Single(record => record.Isin == "DE000TLX1005");
        var harness = new Harness(talanx, Alumetal());
        var failing = new DelayedTradeTestHandler([
            (HttpStatusCode.InternalServerError, [], (Uri)null),
        ]);

        var stopped = await harness.Run(failing);

        stopped.Error.Should().StartWith("DE000TLX1005", "the earlier termination is read first");
        stopped.Stored.Should().Be(0);

        var next = Serving(SessionTable, History);
        var pass = await harness.Run(next);

        pass.Should()
            .Be(new RetiredLinePass(2, 1, 0, null), "the failed line no longer leads the pass");
        next.Requests.Should().OnlyContain(uri => !uri.Query.Contains("10-06-2021"));
        (await harness.Run(Serving()))
            .Should()
            .Be(RetiredLinePass.Idle, "the failed line waits out the day");

        var tomorrow = new DelayedTradeTestHandler([
            (HttpStatusCode.InternalServerError, [], (Uri)null),
        ]);
        var retried = await harness.Run(tomorrow, Now.AddDays(1));

        retried.Error.Should().StartWith("DE000TLX1005");
        tomorrow.Requests.Single().Query.Should().Contain("date=10-06-2021");
    }

    [Fact]
    public async Task Run_ALeiGleifDoesNotConfirm_IsRefused()
    {
        var harness = new Harness();
        harness
            .Gleif.GetIssuerForLei(Lei, Arg.Any<CancellationToken>())
            .Returns<GleifIssuerIdentity>(_ =>
                throw new InvalidDataException("GLEIF did not confirm the requested LEI.")
            );

        var pass = await harness.Run(Serving(SessionTable, History));

        pass.Refused.Should().Be(1);
        harness.Inputs.Should().BeEmpty();
        harness.Marker().MatchedCount.Should().Be(0);
    }

    [Fact]
    public async Task Run_ASeriesHoldingFeedBars_KeepsThemAndGainsOnlyTheDelisting()
    {
        var harness = new Harness();
        var feedLine = SeedRetired(harness.Db, "AML", LastSession);
        harness
            .Importer.ImportListing(
                Arg.Any<EquityDirectoryListingInput>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(harness.Db.ListingOf(feedLine).Id));
        var listing = harness.Db.ListingOf(feedLine);
        harness.Db.SeedPrice(listing, new DateOnly(2023, 4, 25), 86.40m, "AML");

        var pass = await harness.Run(Serving(SessionTable, History));

        pass.Stored.Should().Be(1);
        harness
            .Db.Prices(listing.Id)
            .Should()
            .ContainSingle()
            .Which.SourceTicker.Should()
            .Be("AML");
        var marker = harness.Marker();
        marker.BarsInserted.Should().Be(0);
        marker.BarsSkippedBasis.Should().Be(20);
    }
}
