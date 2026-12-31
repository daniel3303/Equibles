using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// A filer's conviction is counted by issuer, so the conviction order keeps only the issuers whose
/// count is one security's: the figures are those of 30 September 2026, where the presenting fund
/// of Vanguard Index Funds carried the whole trust's 1,840 filers.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HolderSignalsConvictionRankingTests : IAsyncLifetime
{
    private static readonly DateOnly Quarter = new(2026, 9, 30);

    private readonly ParadeDbFixture _fixture;
    private readonly EquityIssuer _company = Issuer("NVDA", "NVIDIA Corp");
    private readonly EquityIssuer _trust = Issuer("VB", "Vanguard Index Funds", "VB", "VOO");
    private readonly EquityIssuer _spy = Issuer("SPY", "SPDR S&P 500 ETF Trust", "SPY");
    private readonly EquityIssuer _bank = Issuer("JPM", "JPMorgan Chase & Co", "AMJB", "VYLD");
    private readonly EquityIssuer _oneNote = Issuer("SUIG", "SUI Group Holdings Ltd.", "SUIN");
    private readonly EquityIssuer _twoFunds = Issuer("BSCA", "Two Fund Trust", "BSCA", "BSCB");
    private readonly EquityIssuer _mixed = Issuer("MIXD", "Mixed Trust", "MIXD");
    private readonly EquityIssuer _ended = Issuer("GONE", "Ended Fund Trust", "GONE");

    public HolderSignalsConvictionRankingTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        Listing(_ended, "GONE").Active = false;
        // The trust's other fund ended after the quarter: its holders are in the count all the same.
        Listing(_twoFunds, "BSCB").Active = false;
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(_company, _trust, _spy, _bank, _oneNote, _twoFunds, _mixed, _ended);
        seed.Add(
            new HolderIntelligenceQuarterState
            {
                ReportDate = Quarter,
                ComputedAt = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc),
                CalculationVersion = HolderCostBasisCalculator.FirstVersion,
            }
        );
        seed.AddRange(
            Signals(_company, conviction: 3_100),
            Signals(_trust, conviction: 1_840),
            Signals(_spy, conviction: 1_253),
            Signals(_bank, conviction: 717),
            Signals(_twoFunds, conviction: 40),
            Signals(_mixed, conviction: 30),
            Signals(_ended, conviction: 20),
            Signals(_oneNote, conviction: 1)
        );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RankQuarter_Conviction_LeavesOutTheIssuersWhoseCountIsSeveralFunds()
    {
        await Rank(
            Row(_company, null, 5_000),
            Row(_trust, "VB", 300),
            Row(_trust, "VOO", 900),
            Row(_spy, "SPY", 800),
            Row(_bank, null, 633_000),
            Row(_bank, "AMJB", 500),
            Row(_bank, "VYLD", 43),
            Row(_oneNote, null, 27),
            Row(_oneNote, "SUIN", 60),
            Row(_twoFunds, "BSCA", 50),
            Row(_twoFunds, "BSCB", 40),
            Row(_mixed, null, 5),
            Row(_mixed, "MIXD", 90),
            Row(_ended, "GONE", 10)
        );
        await using var read = _fixture.CreateDbContext();
        var reader = Reader(read);

        var conviction = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);
        var crowding = await reader.RankQuarter(Quarter, StockSignalsSort.Crowding);

        conviction.Select(row => row.Ticker).Should().Equal("NVDA", "SPY", "JPM", "SUIG");
        conviction
            .Select(row => row.EquityListingId)
            .Should()
            .Equal(null, Listing(_spy, "SPY").Id, null, null);
        crowding.Should().HaveCount(8, "crowding counts one listing's own holders");
    }

    // A fund that ends while the ranking is cached leaves it at the next request.
    [Fact]
    public async Task RankQuarter_FundEndsAfterTheRankingIsCached_LeavesTheConvictionOrder()
    {
        await Rank(Row(_company, null, 5_000), Row(_spy, "SPY", 800));
        await using var read = _fixture.CreateDbContext();
        var reader = Reader(read);
        var before = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);
        var spyId = Listing(_spy, "SPY").Id;
        await using (var update = _fixture.CreateDbContext())
            await update
                .Set<EquityListing>()
                .Where(listing => listing.Id == spyId)
                .ExecuteUpdateAsync(set => set.SetProperty(listing => listing.Active, false));

        var after = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);

        before.Select(row => row.Ticker).Should().Contain("SPY");
        after.Select(row => row.Ticker).Should().NotContain("SPY").And.Contain("NVDA");
    }

    // Nothing says yet which funds were held, so every trust that has listed several leaves.
    [Fact]
    public async Task RankQuarter_QuarterNotRankedYet_LeavesOutTrustsThatListSeveralFunds()
    {
        await using var read = _fixture.CreateDbContext();

        var conviction = await Reader(read).RankQuarter(Quarter, StockSignalsSort.Conviction);

        conviction.Select(row => row.Ticker).Should().Equal("NVDA", "SPY", "JPM", "MIXD", "SUIG");
    }

    private async Task Rank(params StockQuarterlyRankingActivity[] rows)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(rows);
        await seed.SaveChangesAsync();
    }

    private static StockQuarterlyRankingActivity Row(
        EquityIssuer issuer,
        string product,
        long value
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = product == null ? null : Listing(issuer, product).Id,
            ProductTicker = product,
            ReportDate = Quarter,
            CurrentValue = value,
            CurrentFilerCount = 10,
        };

    private static HolderSignalsReader Reader(Equibles.Data.EquiblesFinancialDbContext context) =>
        new(
            new HolderSignalsRepository(context),
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context),
            new EquityIssuerRepository(context),
            new MemoryCache(new MemoryCacheOptions())
        );

    private static EquityIssuer Issuer(string ticker, string name, params string[] products) =>
        EquityIssuerSeed.Create(Ticker: ticker, Name: name, ReferenceTickers: [.. products]);

    private static EquityListing Listing(EquityIssuer issuer, string ticker) =>
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == ticker);

    private static StockQuarterlyHolderSignals Signals(EquityIssuer issuer, int conviction) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            ReportDate = Quarter,
            Filers = 5_000,
            Shares = 1_000_000,
            Value = 100_000_000,
            ValuedShares = 1_000_000,
            ConvictionHolders = conviction,
            CrowdedShares = 500_000,
            SharesOutstanding = 10_000_000,
            SharesOutstandingAsOf = Quarter.AddDays(-40),
            SharesOutstandingBasis = SharesOutstandingBasis.Consolidated,
        };
}
