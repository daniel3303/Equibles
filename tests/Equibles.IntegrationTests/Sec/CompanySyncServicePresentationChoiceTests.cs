using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the filed-type override end to end: SEC lists HeartBeam's warrant first, the issuer's
/// own 12(b) rows name BEAT common stock, so the sync re-presents the issuer by its existing BEAT
/// listing and keeps the warrant as a directory-listed sibling.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServicePresentationChoiceTests : ParadeDbMcpTestBase
{
    public CompanySyncServicePresentationChoiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task FiledWarrantPresentation_MovesToTheExistingFiledCommonListing()
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001779372",
            Ticker: "BEATW",
            Name: "Heartbeam, Inc.",
            SecondaryTickers: ["BEAT"]
        );
        DbContext.Add(existing);
        DbContext.AddRange(
            Registration(existing.Id, "BEATW", "Warrant"),
            Registration(existing.Id, "BEAT", "Common Stock")
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var beatListingId = await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Ticker == "BEAT")
            .Select(listing => listing.Id)
            .SingleAsync();

        await BuildSut(["BEATW", "BEAT"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer.Presentation.EquityListingId.Should().Be(beatListingId);
        issuer.Presentation.Listing.Ticker.Should().Be("BEAT");
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Should()
            .ContainSingle(listing => listing.Ticker == "BEATW")
            .Which.IsDirectoryListed.Should()
            .BeTrue();
        issuer.Securities.Should().HaveCount(2, "the flip must reuse the existing BEAT security");
    }

    [Fact]
    public async Task UnclassifiedFirstTicker_KeepsSecOrder()
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001562733",
            Ticker: "SNYRQ",
            Name: "Synchronoss",
            SecondaryTickers: ["SNYR"]
        );
        DbContext.Add(existing);
        DbContext.Add(Registration(existing.Id, "SNYR", "Common Stock"));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildSut(["SNYRQ", "SNYR"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer.Presentation.Listing.Ticker.Should().Be("SNYRQ");
    }

    // SEC listed Texas Capital's new TXCP ahead of TCBI days before any price existed for it.
    [Fact]
    public async Task NewFirstSymbolWithoutPrices_WaitsForItsFirstPriceBeforePresenting()
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001077428",
            Ticker: "TCBI",
            Name: "Texas Capital Bancshares Inc"
        );
        DbContext.Add(existing);
        DbContext.Add(Bar(existing.Presentation.EquityListingId, "TCBI", daysAgo: 2));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildSut(["TXCP", "TCBI"], "0001077428").SyncCompaniesFromSecApi();

        Guid newListingId;
        await using (var held = Fixture.CreateDbContext())
        {
            var issuer = await held.Set<EquityIssuer>().AsNoTracking().SingleAsync();
            issuer.Presentation.Listing.Ticker.Should().Be("TCBI");
            var added = issuer
                .Securities.SelectMany(security => security.Listings)
                .Should()
                .ContainSingle(listing => listing.Ticker == "TXCP")
                .Which;
            added.IsDirectoryListed.Should().BeTrue("the new symbol must still be priced");
            newListingId = added.Id;
        }

        DbContext.ChangeTracker.Clear();
        DbContext.Add(Bar(newListingId, "TXCP", daysAgo: 1));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await BuildSut(["TXCP", "TCBI"], "0001077428").SyncCompaniesFromSecApi();

        await using var moved = Fixture.CreateDbContext();
        (await moved.Set<EquityIssuer>().AsNoTracking().SingleAsync())
            .Presentation.Listing.Ticker.Should()
            .Be("TXCP");
    }

    [Fact]
    public async Task PresentingLineWithNoRecentBar_YieldsToTheNewFirstSymbol()
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001077428",
            Ticker: "TCBI",
            Name: "Texas Capital Bancshares Inc"
        );
        DbContext.Add(existing);
        DbContext.Add(Bar(existing.Presentation.EquityListingId, "TCBI", daysAgo: 40));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildSut(["TXCP", "TCBI"], "0001077428").SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync())
            .Presentation.Listing.Ticker.Should()
            .Be("TXCP");
    }

    private static EquityDailyStockPrice Bar(Guid listingId, string ticker, int daysAgo) =>
        new()
        {
            EquityListingId = listingId,
            SourceTicker = ticker,
            Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-daysAgo),
            Open = 10m,
            High = 10m,
            Low = 10m,
            Close = 10m,
            AdjustedClose = 10m,
            Volume = 1_000,
        };

    // The sibling filed as "Common" wins as the common share only once its filing was read in full.
    [Theory]
    [InlineData(29, true, "BEAT")]
    [InlineData(29, false, "BEATX")]
    [InlineData(24, true, "BEATX")]
    [InlineData(25, true, "BEATX")]
    [InlineData(26, true, "BEATX")]
    [InlineData(27, true, "BEATX")]
    [InlineData(28, true, "BEATX")]
    public async Task FiledWarrantPresentation_CommonTitle_CountsOnlyWhenReadInFull(
        int version,
        bool read,
        string presented
    )
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001779372",
            Ticker: "BEATW",
            Name: "Heartbeam, Inc.",
            SecondaryTickers: ["BEATX", "BEAT"]
        );
        var common = Registration(existing.Id, "BEAT", "Common");
        DbContext.Add(existing);
        DbContext.AddRange(Registration(existing.Id, "BEATW", "Warrant"), common);
        var filing = CoverFilingSeed.Create(existing.Id, common.AccessionNumber, version);
        common.FullTitleDocumentId = read ? filing.Id : null;
        common.FullTitleXbrlContentId = read ? filing.XbrlContentId : null;
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildSut(["BEATW", "BEATX", "BEAT"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer.Presentation.Listing.Ticker.Should().Be(presented);
    }

    // A bare "Common" picks the presented line only where its symbol is one security's alone. One no listing has yet is;
    // one a sibling retired under is not, nor one a sibling left, since the line SEC lists under it now is another.
    [Theory]
    [InlineData("not listed yet", "BEAT")]
    [InlineData("retired sibling", "BEATX")]
    [InlineData("left by a sibling", "BEATX")]
    public async Task FiledWarrantPresentation_ProvenCommonTitle_NeedsASymbolOfItsOwn(
        string state,
        string presented
    )
    {
        var existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001779372",
            Ticker: "BEATW",
            Name: "Heartbeam, Inc.",
            SecondaryTickers: state switch
            {
                "not listed yet" => ["BEATX"],
                "retired sibling" => ["BEATX", "BEAT", "BE-AT"],
                _ => ["BEATX", "BEAT"],
            }
        );
        var common = Registration(existing.Id, "BEAT", "Common");
        var filing = CoverFilingSeed.Create(existing.Id, common.AccessionNumber, 29);
        common.FullTitleDocumentId = filing.Id;
        common.FullTitleXbrlContentId = filing.XbrlContentId;
        DbContext.Add(existing);
        DbContext.AddRange(Registration(existing.Id, "BEATW", "Warrant"), common, filing);
        EquityListing Line(string ticker) =>
            existing
                .Securities.SelectMany(security => security.Listings)
                .Single(listing => listing.Ticker == ticker);
        if (state == "retired sibling")
            Line("BE-AT").Active = false;
        await DbContext.SaveChangesAsync();
        if (state == "left by a sibling")
        {
            Line("BEAT").Ticker = "HBEAT";
            await DbContext.SaveChangesAsync();
        }

        // The second sync sees the listing the first one added.
        for (var sync = 0; sync < 2; sync++)
        {
            DbContext.ChangeTracker.Clear();
            await BuildSut(["BEATW", "BEATX", "BEAT"]).SyncCompaniesFromSecApi();

            await using var verify = Fixture.CreateDbContext();
            var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
            issuer.Presentation.Listing.Ticker.Should().Be(presented);
        }
    }

    private static IssuerSecurityRegistration Registration(
        Guid issuerId,
        string symbol,
        string title
    ) =>
        new()
        {
            EquityIssuerId = issuerId,
            TradingSymbol = symbol,
            Title = title,
            AccessionNumber = "0001779372-26-000001",
            FiledDate = new DateOnly(2026, 8, 14),
        };

    private CompanySyncService BuildSut(List<string> tickers, string cik = null)
    {
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns(
                new List<CompanyInfo>
                {
                    new()
                    {
                        Cik = cik ?? (tickers[0] == "BEATW" ? "0001779372" : "0001562733"),
                        Name = "Issuer",
                        Tickers = tickers,
                        EntityType = "operating",
                    },
                }
            );
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIdentityManager),
                new EquityIdentityManager(
                    new EquityIssuerRepository(DbContext),
                    Substitute.For<IBus>()
                )
            ),
            (typeof(EquiblesFinancialDbContext), DbContext)
        );
        return new CompanySyncService(
            scopeFactory,
            secEdgarClient,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );
    }
}
