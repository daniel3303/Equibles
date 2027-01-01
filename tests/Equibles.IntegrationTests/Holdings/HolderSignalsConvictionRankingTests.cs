using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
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

    // A bank held mostly through its notes, and two fund trusts whose presenting line the product
    // directory never marked: only their fund reports say what they are.
    private readonly EquityIssuer _notesBank = Issuer("BWVTF", "Barclays Bank PLC", "VXX", "DJP");
    private readonly EquityIssuer _unmarkedTrust = Issuer("ANEW", "ProShares Trust", "TQQQ", "QLD");
    private readonly EquityIssuer _unmarkedPair = Issuer("BTF", "Valkyrie ETF Trust II", "BTFX");

    public HolderSignalsConvictionRankingTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        Listing(_ended, "GONE").Active = false;
        // The trust's other fund ended after the quarter: its holders are in the count all the same.
        Listing(_twoFunds, "BSCB").Active = false;
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(_company, _trust, _spy, _bank, _oneNote, _twoFunds, _mixed, _ended);
        seed.AddRange(_notesBank, _unmarkedTrust, _unmarkedPair);
        seed.AddRange(Series(_unmarkedTrust), Series(_unmarkedPair));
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
            Signals(_oneNote, conviction: 1),
            Signals(_unmarkedTrust, conviction: 11),
            Signals(_notesBank, conviction: 10),
            Signals(_unmarkedPair, conviction: 9)
        );
        await seed.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RankQuarter_Conviction_LeavesOutTheFundIssuersWithSeveralRankedLines()
    {
        await Rank(AllRows());
        await using var read = _fixture.CreateDbContext();

        var conviction = await Reader(read).RankQuarter(Quarter, StockSignalsSort.Conviction);

        conviction
            .Select(row => row.Ticker)
            .Should()
            .Equal("NVDA", "SPY", "JPM", "BWVTF", "SUIG")
            .And.NotContain("GONE", "the fund no longer trades");
        conviction
            .Select(row => row.EquityListingId)
            .Should()
            .Equal(null, Listing(_spy, "SPY").Id, null, null, null);
    }

    // The crowding order holds one listing's own holders, so it keeps every trust that ranks today.
    [Fact]
    public async Task RankQuarter_Crowding_KeepsTheTrustsAndLeavesOutWhatNoLongerTrades()
    {
        await Rank(AllRows());
        await using var read = _fixture.CreateDbContext();

        var crowding = await Reader(read).RankQuarter(Quarter, StockSignalsSort.Crowding);

        crowding.Should().HaveCount(10).And.NotContain(row => row.Ticker == "GONE");
        crowding.Select(row => row.Ticker).Should().Contain(["VB", "ANEW", "BSCA"]);
    }

    // The directory changes without a new generation: a fund that ended, one that moved to another
    // issuer and a delisted company leave the cached order at the next request.
    [Theory]
    [InlineData(StockSignalsSort.Conviction)]
    [InlineData(StockSignalsSort.Crowding)]
    public async Task RankQuarter_DirectoryChangesAfterTheOrderIsCached_ChecksItAgain(
        StockSignalsSort sort
    )
    {
        await Rank(Row(_company, null, 5_000), Row(_spy, "SPY", 800), Row(_bank, null, 633_000));
        await using var read = _fixture.CreateDbContext();
        var reader = Reader(read);
        var before = await reader.RankQuarter(Quarter, sort);
        var (bankLine, spyShare) = (
            _bank.Presentation.EquityListingId,
            Listing(_spy, "SPY").EquitySecurityId
        );
        await using (var update = _fixture.CreateDbContext())
        {
            await update
                .Set<EquityListing>()
                .Where(listing => listing.Id == bankLine)
                .ExecuteUpdateAsync(set => set.SetProperty(listing => listing.Active, false));
            await update
                .Set<EquityIssuerPresentation>()
                .Where(presentation => presentation.EquityIssuerId == _spy.Id)
                .ExecuteDeleteAsync();
            await update
                .Set<EquitySecurity>()
                .Where(security => security.Id == spyShare)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(security => security.EquityIssuerId, _company.Id)
                );
        }

        var after = await reader.RankQuarter(Quarter, sort);

        before.Select(row => row.Ticker).Should().Contain(["NVDA", "SPY", "JPM"]);
        after.Select(row => row.Ticker).Should().Contain("NVDA").And.NotContain(["SPY", "JPM"]);
    }

    // The order depends on the quarter's ranking rows as well as on its signals.
    [Fact]
    public async Task RankQuarter_RankingRebuiltOrDirty_DoesNotServeTheCachedConvictionOrder()
    {
        await Rank(Row(_company, null, 5_000), Row(_trust, "VB", 300));
        await using var read = _fixture.CreateDbContext();
        var reader = Reader(read);
        var one = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);

        var rebuiltAt = DateTime.UtcNow.AddMinutes(5);
        await using (var update = _fixture.CreateDbContext())
        {
            update.Add(Row(_trust, "VOO", 900, rebuiltAt));
            await update.SaveChangesAsync();
        }
        var rebuilt = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);
        await using (var update = _fixture.CreateDbContext())
        {
            await update
                .Set<AumQuarterlySnapshot>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.DirtyAt, rebuiltAt));
            await update
                .Set<StockQuarterlyRankingActivity>()
                .Where(row => row.ProductTicker == "VOO")
                .ExecuteDeleteAsync();
            update.Add(Row(_spy, "SPY", 800, rebuiltAt));
            await update.SaveChangesAsync();
        }
        var dirty = await reader.RankQuarter(Quarter, StockSignalsSort.Conviction);

        one.Select(row => row.Ticker).Should().Contain("VB");
        rebuilt.Select(row => row.Ticker).Should().NotContain("VB");
        dirty.Select(row => row.Ticker).Should().Contain("VB");
    }

    // Nothing says yet which funds were held, so every trust that has listed several leaves.
    [Fact]
    public async Task RankQuarter_QuarterNotRankedYet_LeavesOutTrustsThatListSeveralFunds()
    {
        await using var read = _fixture.CreateDbContext();

        var conviction = await Reader(read).RankQuarter(Quarter, StockSignalsSort.Conviction);

        conviction
            .Select(row => row.Ticker)
            .Should()
            .Equal("NVDA", "SPY", "JPM", "MIXD", "BWVTF", "SUIG");
    }

    private StockQuarterlyRankingActivity[] AllRows() =>
        [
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
            Row(_ended, "GONE", 10),
            Row(_notesBank, null, 2),
            Row(_notesBank, "VXX", 1_500),
            Row(_notesBank, "DJP", 350),
            Row(_unmarkedTrust, null, 13),
            Row(_unmarkedTrust, "TQQQ", 9_000),
            Row(_unmarkedTrust, "QLD", 4_000),
            Row(_unmarkedPair, null, 900),
            Row(_unmarkedPair, "BTFX", 87),
        ];

    // The filings that make a trust a fund issuer, whatever its presenting line is marked as.
    private static FundSeries Series(EquityIssuer issuer) =>
        new()
        {
            IdentityKey = $"cs:{issuer.Id}",
            Slug = issuer.Presentation.Listing.Ticker.ToLowerInvariant(),
            SeriesId = "S000000001",
            SeriesName = issuer.Name,
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
            LatestNportFilingId = Guid.NewGuid(),
        };

    private async Task Rank(params StockQuarterlyRankingActivity[] rows)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(rows);
        seed.Add(new AumQuarterlySnapshot { ReportDate = Quarter, RankedAt = RankedAt });
        await seed.SaveChangesAsync();
    }

    private static readonly DateTime RankedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static StockQuarterlyRankingActivity Row(
        EquityIssuer issuer,
        string product,
        long value,
        DateTime? computedAt = null
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = product == null ? null : Listing(issuer, product).Id,
            ProductTicker = product,
            ReportDate = Quarter,
            CurrentValue = value,
            CurrentFilerCount = 10,
            ComputedAt = computedAt ?? RankedAt,
        };

    private static HolderSignalsReader Reader(Equibles.Data.EquiblesFinancialDbContext context) =>
        new(
            new HolderSignalsRepository(context),
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context),
            new EquityIssuerRepository(context),
            new MemoryCache(new MemoryCacheOptions()),
            new RankedSecurityDirectory(
                new EquityIssuerRepository(context),
                new InstitutionalHoldingRepository(context),
                new FundSeriesRepository(context)
            )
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
