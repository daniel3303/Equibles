using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;

namespace Equibles.IntegrationTests.Integrations;

public class TickerMapServiceTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _stockRepo;
    private readonly TickerMapService _service;
    private readonly TickerMapService _clientEvalService;

    public TickerMapServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _stockRepo = new EquityIssuerRepository(_dbContext);

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), _stockRepo)
        );
        _service = new TickerMapService(scopeFactory);

        // Separate service backed by a repository that forces client evaluation,
        // needed for GetByTickers because SecondaryTickers.Any() is untranslatable
        // by the EF Core in-memory provider.
        var clientEvalRepo = new ClientEvalStockRepository(_dbContext);
        var clientEvalScopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), clientEvalRepo)
        );
        _clientEvalService = new TickerMapService(clientEvalScopeFactory);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    private static EquityIssuer CreateStock(string ticker, string name, string cik = null)
    {
        return Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: name,
            Cik: cik ?? $"CIK-{ticker}"
        );
    }

    private async Task SeedStocks(params EquityIssuer[] stocks)
    {
        _stockRepo.AddRange(stocks);
        await _stockRepo.SaveChanges();
    }

    // ── Build with no stocks ───────────────────────────────────────────

    [Fact]
    public async Task Build_NoStocksExist_ReturnsEmptyDictionary()
    {
        var result = await _service.Build(null, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Build_EmptyTickerList_NoStocks_ReturnsEmptyDictionary()
    {
        var result = await _service.Build([], CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ── Build returns all stocks when no filter ────────────────────────

    [Fact]
    public async Task Build_NullTickerList_ReturnsAllStocks()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        await SeedStocks(apple, msft);

        var result = await _service.Build(null, CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().ContainKey("AAPL").WhoseValue.Should().Be(apple.Id);
        result.Should().ContainKey("MSFT").WhoseValue.Should().Be(msft.Id);
    }

    // FINRA and the SEC report the silent US line under its own symbol; the home listing's can be another company's.
    [Fact]
    public async Task Build_CompanyPresentedByItsHomeListing_MapsItsUsTickerOnly()
    {
        EquityIssuer company = CreateStock("ABCDF", "Home Listed Corp");
        var home = new EquityListing
        {
            Ticker = "ABCD",
            MarketCountryCode = "CA",
            MarketIdentifierCode = "XTSE",
            IdentityState = EquityIdentityState.Verified,
            IsDirectoryListed = true,
        };
        company.Securities.Add(new EquitySecurity { Issuer = company, Listings = [home] });
        company.Presentation.PreviousListing = company.Presentation.Listing;
        company.Presentation.Listing = home;
        EquityIssuer namesake = CreateStock("ABCD", "Another Company");
        await SeedStocks(company, namesake);

        var result = await _service.Build(null, CancellationToken.None);
        var listed = await _service.BuildListed(null, CancellationToken.None);

        result.Should().HaveCount(2);
        result["ABCDF"].Should().Be(company.Id);
        result["ABCD"].Should().Be(namesake.Id);
        listed["ABCDF"].Should().Be(new ListedSecurityKey(company.Id, "ABCDF"));
        listed["ABCD"].Should().Be(new ListedSecurityKey(namesake.Id, "ABCD"));
    }

    // Two active issuers claiming one ticker fail closed instead of throwing on the duplicate key.
    [Fact]
    public async Task Build_TickerClaimedByTwoIssuers_LeavesItOutAndMapsTheRest()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(
            apple,
            CreateStock("DUPE", "First Claimant"),
            CreateStock("DUPE", "Second Claimant")
        );

        var result = await _service.Build(null, CancellationToken.None);

        result
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, Guid>("AAPL", apple.Id));
    }

    [Fact]
    public async Task Build_EmptyTickerList_ReturnsAllStocks()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer goog = CreateStock("GOOG", "Alphabet Inc");
        await SeedStocks(apple, goog);

        var result = await _service.Build([], CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().ContainKey("AAPL").WhoseValue.Should().Be(apple.Id);
        result.Should().ContainKey("GOOG").WhoseValue.Should().Be(goog.Id);
    }

    [Fact]
    public async Task Build_PrimaryWithAuthoritativeDelistedClaim_ExcludesHistoricalSymbol()
    {
        EquityIssuer stock = CreateStock("OLD", "Still Listed Under Another Symbol");
        await SeedStocks(stock);
        _stockRepo.AddDelistedListing(
            new EquityListingRetirementEvidence
            {
                EquityIssuerId = stock.Id,
                ListedTicker = stock.Presentation.Listing.Ticker,
                DelistedOn = new DateOnly(2023, 1, 10),
            }
        );
        await _stockRepo.SaveChanges();

        var result = await _service.Build(null, CancellationToken.None);

        result.Should().NotContainKey("OLD");
    }

    // ── Build filters by tickers ──────────────────────────────────────
    // These tests use _clientEvalService because GetByTickers uses
    // SecondaryTickers.Any() which the in-memory provider cannot translate.

    [Fact]
    public async Task Build_WithTickerFilter_ReturnsOnlyMatchingStocks()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        EquityIssuer goog = CreateStock("GOOG", "Alphabet Inc");
        await SeedStocks(apple, msft, goog);

        var result = await _clientEvalService.Build(["AAPL", "GOOG"], CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().ContainKey("AAPL").WhoseValue.Should().Be(apple.Id);
        result.Should().ContainKey("GOOG").WhoseValue.Should().Be(goog.Id);
        result.Should().NotContainKey("MSFT");
    }

    [Fact]
    public async Task Build_WithSingleTickerFilter_ReturnsSingleMapping()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        await SeedStocks(apple, msft);

        var result = await _clientEvalService.Build(["MSFT"], CancellationToken.None);

        result.Should().ContainSingle().Which.Key.Should().Be("MSFT");
    }

    [Fact]
    public async Task Build_WithNonExistentTicker_ReturnsEmptyDictionary()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(apple);

        var result = await _clientEvalService.Build(["ZZZZ"], CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ── Build maps ticker to correct ID ───────────────────────────────

    [Fact]
    public async Task Build_MapsTickerToCorrectId()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        EquityIssuer goog = CreateStock("GOOG", "Alphabet Inc");
        await SeedStocks(apple, msft, goog);

        var result = await _service.Build(null, CancellationToken.None);

        result["AAPL"].Should().Be(apple.Id);
        result["MSFT"].Should().Be(msft.Id);
        result["GOOG"].Should().Be(goog.Id);
    }

    // ── Case-insensitive dictionary ───────────────────────────────────

    [Fact]
    public async Task Build_ReturnsCaseInsensitiveDictionary()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(apple);

        var result = await _service.Build(null, CancellationToken.None);

        result.Should().ContainKey("AAPL");
        result.Should().ContainKey("aapl");
        result.Should().ContainKey("Aapl");
        result["aapl"].Should().Be(apple.Id);
    }

    [Fact]
    public async Task Build_OrdinalComparer_DoesNotFoldCaseVariants()
    {
        // FINRA writes preferred/when-issued suffixes in lowercase (TpC is a different
        // security from TPC), so its importers request an ordinal map: a case-variant
        // lookup must MISS instead of folding two securities onto one stock.
        EquityIssuer tpc = CreateStock("TPC", "Tutor Perini Corp");
        await SeedStocks(tpc);

        var result = await _service.Build(null, CancellationToken.None, StringComparer.Ordinal);

        result.Should().ContainKey("TPC").WhoseValue.Should().Be(tpc.Id);
        result.Should().NotContainKey("TpC");
        result.Should().NotContainKey("tpc");
    }

    // ── Build with secondary tickers ──────────────────────────────────

    [Fact]
    public async Task Build_FilterMatchesSecondaryTicker_IncludesStock()
    {
        EquityIssuer brk = CreateStock("BRK.A", "Berkshire Hathaway");
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(brk, ["BRK.B"]);
        await SeedStocks(brk);

        var result = await _clientEvalService.Build(["BRK.B"], CancellationToken.None);

        result.Should().ContainSingle().Which.Value.Should().Be(brk.Id);
    }

    [Fact]
    public async Task BuildListed_MapsAuthoritativeEtfTickerToExactListingIdentity()
    {
        EquityIssuer trust = CreateStock("VB", "Vanguard Index Funds");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(trust, ["VB", "VOO", "VTI"]);
        await SeedStocks(trust);

        var result = await _service.BuildListed(null, CancellationToken.None);

        result["VOO"].Should().Be(new ListedSecurityKey(trust.Id, "VOO"));
        result["VTI"].Should().Be(new ListedSecurityKey(trust.Id, "VTI"));
    }

    [Fact]
    public async Task BuildListed_FilterKeepsOnlyRequestedExactListing()
    {
        EquityIssuer trust = CreateStock("VB", "Vanguard Index Funds");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(trust, ["VB", "VOO", "VTI"]);
        await SeedStocks(trust);

        var result = await _service.BuildListed(["VOO"], CancellationToken.None);

        result
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, ListedSecurityKey>("VOO", new(trust.Id, "VOO")));
    }

    [Fact]
    public async Task BuildListed_DuplicateTickerClaimsFailClosed()
    {
        EquityIssuer first = CreateStock("ONE", "First Trust");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(first, ["CLASH"]);
        EquityIssuer second = CreateStock("TWO", "Second Trust");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(second, ["CLASH"]);
        await SeedStocks(first, second);

        var result = await _service.BuildListed(null, CancellationToken.None);

        result.Should().NotContainKey("CLASH");
        result.Should().ContainKeys("ONE", "TWO");
    }

    [Fact]
    public async Task BuildListed_DotDashPrimaryAliasCannotEvadeDelisting()
    {
        EquityIssuer stock = CreateStock("BRK-B", "Berkshire Hathaway");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(stock, ["BRK.B"]);
        await SeedStocks(stock);
        _stockRepo.AddDelistedListing(
            new EquityListingRetirementEvidence
            {
                EquityIssuerId = stock.Id,
                ListedTicker = "BRK.B",
                DelistedOn = new DateOnly(2026, 1, 1),
            }
        );
        await _stockRepo.SaveChanges();

        var result = await _service.BuildListed(null, CancellationToken.None);

        result.Should().NotContainKey("BRK-B");
        result.Should().NotContainKey("BRK.B");
    }

    [Fact]
    public async Task BuildListed_DelistedPrimaryDoesNotHideActiveSiblingListing()
    {
        EquityIssuer trust = CreateStock("OLD", "Trust With Active Series");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(trust, ["LIVEETF"]);
        await SeedStocks(trust);
        _stockRepo.AddDelistedListing(
            new EquityListingRetirementEvidence
            {
                EquityIssuerId = trust.Id,
                ListedTicker = trust.Presentation.Listing.Ticker,
                DelistedOn = new DateOnly(2026, 1, 1),
            }
        );
        await _stockRepo.SaveChanges();

        var result = await _service.BuildListed(null, CancellationToken.None);

        result.Should().NotContainKey("OLD");
        result["LIVEETF"].Should().Be(new ListedSecurityKey(trust.Id, "LIVEETF"));
    }

    [Fact]
    public async Task BuildListed_AcceptsTheFullListedTickerContractLength()
    {
        var ticker = new string('X', TickerNormalizer.MaxListedLength);
        EquityIssuer trust = CreateStock("FUND", "Long Symbol Trust");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(trust, [ticker]);
        await SeedStocks(trust);

        var result = await _service.BuildListed([ticker], CancellationToken.None);

        result[ticker].Should().Be(new ListedSecurityKey(trust.Id, ticker));
    }

    // ── Build handles many stocks ─────────────────────────────────────

    [Fact]
    public async Task Build_ManyStocks_ReturnsCompleteMapping()
    {
        var stocks = Enumerable
            .Range(1, 50)
            .Select(i => CreateStock($"T{i:D4}", $"Company {i}"))
            .ToArray();
        await SeedStocks(stocks);

        var result = await _service.Build(null, CancellationToken.None);

        result.Should().HaveCount(50);
        foreach (EquityIssuer stock in stocks)
        {
            result
                .Should()
                .ContainKey(stock.Presentation.Listing.Ticker)
                .WhoseValue.Should()
                .Be(stock.Id);
        }
    }

    // ── CancellationToken is respected ────────────────────────────────

    [Fact]
    public async Task Build_CancelledToken_ThrowsOperationCancelled()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(apple);

        var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await _service.Build(null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── Separate Build calls reflect DB mutations ─────────────────────

    [Fact]
    public async Task Build_CalledAfterNewStockAdded_ReflectsNewData()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(apple);

        var firstResult = await _service.Build(null, CancellationToken.None);
        firstResult.Should().ContainSingle();

        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        await SeedStocks(msft);

        var secondResult = await _service.Build(null, CancellationToken.None);
        secondResult.Should().HaveCount(2);
        secondResult.Should().ContainKey("MSFT").WhoseValue.Should().Be(msft.Id);
    }

    [Fact]
    public async Task Build_CalledAfterStockRemoved_ReflectsRemoval()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp");
        await SeedStocks(apple, msft);

        var firstResult = await _service.Build(null, CancellationToken.None);
        firstResult.Should().HaveCount(2);

        apple.Presentation.Listing.Active = false;
        await _stockRepo.SaveChanges();

        var secondResult = await _service.Build(null, CancellationToken.None);
        secondResult.Should().ContainSingle().Which.Key.Should().Be("MSFT");
    }

    // ── Filter with mix of existing and non-existing tickers ──────────

    [Fact]
    public async Task Build_FilterWithMixedExistingAndNonExisting_ReturnsOnlyExisting()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc");
        await SeedStocks(apple);

        var result = await _clientEvalService.Build(
            ["AAPL", "NOPE", "FAKE"],
            CancellationToken.None
        );

        result.Should().ContainSingle().Which.Key.Should().Be("AAPL");
    }

    /// <summary>
    /// Repository subclass that forces client-side evaluation for GetAll,
    /// which makes GetByTickers work with the EF Core in-memory provider.
    /// The SecondaryTickers.Any() expression is untranslatable server-side,
    /// so GetAll returns a TestAsyncQueryable that supports both LINQ-to-Objects
    /// evaluation and IAsyncEnumerable for EF Core async methods.
    /// </summary>
    private sealed class ClientEvalStockRepository : EquityIssuerRepository
    {
        public ClientEvalStockRepository(EquiblesFinancialDbContext dbContext)
            : base(dbContext) { }

        public override IQueryable<EquityIssuer> GetCurrentUsDirectory()
        {
            return new TestAsyncQueryable<EquityIssuer>(base.GetCurrentUsDirectory().ToList());
        }

        public override IQueryable<EquityIssuer> GetCurrentUsListedCompanies()
        {
            return new TestAsyncQueryable<EquityIssuer>(
                base.GetCurrentUsListedCompanies().ToList()
            );
        }
    }
}
