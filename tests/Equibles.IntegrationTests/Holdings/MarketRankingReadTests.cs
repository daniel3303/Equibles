using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// <c>GetMarketRanking</c> over recorded books: which rows answer for a quarter pair, what stands
/// in when none can, and how a split restates them.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class MarketRankingReadTests : IAsyncLifetime
{
    private static readonly DateOnly June = RecordedMostHeldQuarter.June;
    private static readonly DateOnly September = RecordedMostHeldQuarter.September;
    private static readonly DateOnly OpenCurrent = DateOnly
        .FromDateTime(DateTime.UtcNow)
        .AddDays(-20);

    private readonly ParadeDbFixture _fixture;

    public MarketRankingReadTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // The worker and the live path share one assembly, so a quarter reads the same to the last
    // figure before and after it is ranked, in both lanes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMarketRanking_StoredAndComputed_AreTheSameRows(bool combined)
    {
        var recorded = combined
            ? new RecordedMostHeldQuarter(OpenCurrent.AddDays(-92), OpenCurrent)
            : new RecordedMostHeldQuarter();
        await Seed(recorded);
        var computed = await Read(recorded.Current, recorded.Previous, combined);

        await recorded.Rank(_fixture.CreateDbContext);
        // Nothing but the stored rows can answer now.
        await Execute(db => db.Set<InstitutionalHolding>().ExecuteDeleteAsync());
        var stored = await Read(recorded.Current, recorded.Previous, combined);

        stored.Activity.Should().HaveCount(24, "every fund, note and company with a position");
        stored.Activity.Select(row => row.Security).Should().OnlyHaveUniqueItems();
        stored
            .Activity.OrderBy(row => row.CommonStockId)
            .ThenBy(row => row.EquityListingId)
            .Should()
            .BeEquivalentTo(
                computed
                    .Activity.OrderBy(row => row.CommonStockId)
                    .ThenBy(row => row.EquityListingId),
                options =>
                    options
                        .WithStrictOrdering()
                        .For(row => row.ListingShares)
                        .Exclude(line => line.ComputedAt)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.CurrentValue)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.CurrentFilerCount)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.HolderValueSquaredSum)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.TopOneValue)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.TopFiveValue)
                        .For(row => row.ListingShares)
                        .Exclude(line => line.TopTenValue)
            );
        stored.Churn.Should().BeEquivalentTo(computed.Churn);
    }

    // Companies without a product keep every figure they have today, whichever lane serves them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetMarketRanking_CompanyWithoutAProduct_KeepsItsIssuerFigures(bool combined)
    {
        var recorded = combined
            ? new RecordedMostHeldQuarter(OpenCurrent.AddDays(-92), OpenCurrent)
            : new RecordedMostHeldQuarter();
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        await using var read = _fixture.CreateDbContext();
        var repository = new InstitutionalHoldingRepository(read);
        var restater = Restater(read);

        var ranking = await repository.GetMarketRanking(
            recorded.Current,
            recorded.Previous,
            combined
        );
        var issuers = await repository.GetMarketActivitySnapshotBacked(
            recorded.Current,
            recorded.Previous,
            combined
        );
        await restater.RestateMarketActivity(ranking.Activity, recorded.Current, recorded.Previous);
        await restater.RestateMarketActivity(issuers, recorded.Current, recorded.Previous);

        foreach (var ticker in new[] { "NVDA", "GOOGL", "CRWD" })
        {
            var issuerId = recorded.Issuer(ticker).Id;
            ranking
                .Activity.Single(row => row.CommonStockId == issuerId)
                .Should()
                .BeEquivalentTo(issuers.Single(row => row.CommonStockId == issuerId));
        }
    }

    [Fact]
    public async Task GetMarketRanking_RankedQuarterWithoutRows_IsAnAnswer()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        await Execute(db => db.Set<StockQuarterlyRankingActivity>().ExecuteDeleteAsync());

        var empty = await Read(September, June, combined: false);
        var state = await State(September, June, combined: false);
        await Execute(db =>
            db.Set<AumQuarterlySnapshot>()
                .ExecuteUpdateAsync(set => set.SetProperty(q => q.RankedAt, (DateTime?)null))
        );

        empty.Activity.Should().BeEmpty();
        empty.Churn.Should().BeEmpty();
        state.CanCache.Should().BeTrue();
        (await Read(September, June, combined: false))
            .Activity.Should()
            .HaveCount(24, "a quarter nobody ranked is computed");
        (await State(September, June, combined: false)).CanCache.Should().BeFalse();
    }

    // The stored rows compare September with June. Another pair, or none, is computed at the same
    // unit instead of answering with June's figures.
    [Fact]
    public async Task GetMarketRanking_QuartersThatAreNotNeighbours_ComparesTheRequestedPair()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        var march = new DateOnly(2026, 3, 31);
        await Execute(async db =>
        {
            db.Add(Position(recorded, "IVV", march, shares: 7, value: 700));
            return await db.SaveChangesAsync();
        });

        var skipping = await Read(September, march, combined: false);
        var alone = await Read(September, null, combined: false);

        var ivv = new RankedSecurity(recorded.Issuer("AAXJ").Id, recorded.Listing("IVV").Id);
        var fund = skipping.Activity.Single(row => row.Security == ivv);
        (fund.CurrentFilerCount, fund.PreviousFilerCount, fund.PreviousShares)
            .Should()
            .Be((9, 1, 7L));
        var first = alone.Activity.Single(row => row.Security == ivv);
        (first.CurrentFilerCount, first.PreviousFilerCount, first.PreviousValue)
            .Should()
            .Be((9, 0, 0L));
        skipping.Activity.Should().OnlyContain(row => row.PreviousFilerCount <= 1);
    }

    // Either quarter's amendment rebuilds the open lane, and a dirty quarter is never cached.
    [Fact]
    public async Task GetMarketRankingState_RebuildsAndDirt_MoveTheGeneration()
    {
        var recorded = new RecordedMostHeldQuarter(OpenCurrent.AddDays(-92), OpenCurrent);
        await Seed(recorded);
        var (current, previous) = (recorded.Current, recorded.Previous);
        (await State(current, previous, combined: true)).CanCache.Should().BeFalse();
        await recorded.Rank(_fixture.CreateDbContext);
        var open = await State(current, previous, combined: true);
        var closed = await State(current, previous, combined: false);

        await RecordedMostHeldQuarter.Rank(_fixture.CreateDbContext, previous);

        open.CanCache.Should().BeTrue();
        closed.CanCache.Should().BeTrue();
        var rebuilt = await State(current, previous, combined: true);
        rebuilt.Version.ComputedAt.Should().BeAfter(open.Version.ComputedAt.Value);
        var untouched = await State(current, previous, combined: false);
        untouched.Version.ComputedAt.Should().Be(closed.Version.ComputedAt);
        untouched.Version.RankedAt.Should().Be(closed.Version.RankedAt);
        await Execute(db =>
            db.Set<AumQuarterlySnapshot>()
                .Where(quarter => quarter.ReportDate == previous)
                .ExecuteUpdateAsync(set => set.SetProperty(q => q.DirtyAt, DateTime.UtcNow))
        );
        (await State(current, previous, combined: true)).CanCache.Should().BeFalse();
    }

    // A bank splits 2 for 1 and one of its notes 10 for 1. The bank restates from its own lines,
    // the note from its own, and a note whose positions nothing settles gets into neither.
    [Fact]
    public async Task RestateMarketActivity_BankAndNoteSplit_KeepsTheNotesSharesOutOfTheBank()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        await Execute(async db =>
        {
            db.AddRange(Split(recorded, "BMO", 2), Split(recorded, "FNGU", 10));
            // The note keeps its symbol and its listing row and has no ranking row.
            await db.Set<StockQuarterlyRankingActivity>()
                .Where(row => row.ProductTicker == "GDXU")
                .ExecuteDeleteAsync();
            return await db.SaveChangesAsync();
        });
        await using var read = _fixture.CreateDbContext();
        var ranking = await new InstitutionalHoldingRepository(read).GetMarketRanking(
            September,
            June,
            combined: false
        );
        var bank = ranking.Activity.Single(row =>
            row.CommonStockId == recorded.Issuer("BMO").Id && row.EquityListingId == null
        );
        bank.ListingShares.Select(line => line.PriceSeriesTicker).Should().Equal("BMO");

        await Restater(read).RestateMarketActivity(ranking.Activity, September, June);

        Shares(bank).Should().Be((52_047, 19_189 * 2, 369, 0));
        bank.SharesUnavailable.Should().BeFalse();
        var note = ranking.Activity.Single(row => row.ProductTicker == "FNGU");
        Shares(note).Should().Be((23_638, 0, 53, 0));
        var sold = ranking.Activity.Single(row => row.ProductTicker == "BULZ");
        Shares(sold).Should().Be((0, 10_120, 0, 0), "another note's split moves nothing here");
    }

    // A second fund of the trust once traded as IVV. A split under the symbol may be either's, so
    // the shares are stated as unavailable: the fund leaves the boards that need a share change
    // and keeps its value and filers. Without a split the ranked shares stand.
    [Fact]
    public async Task RestateMarketActivity_SplitUnderAReusedSymbol_StatesNoShareChange()
    {
        var recorded = new RecordedMostHeldQuarter();
        var trust = recorded.Issuer("AAXJ");
        var former = new EquitySecurity { Issuer = trust, EquityIssuerId = trust.Id };
        former.Listings.Add(
            new EquityListing
            {
                Security = former,
                EquitySecurityId = former.Id,
                Ticker = "IVV",
                MarketCountryCode = "US",
                WasReferenceListed = true,
                Active = false,
                DelistedOn = new DateOnly(2019, 1, 1),
            }
        );
        var listing = recorded.Listing("IVV");
        trust.Securities.Add(former);
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        var before = await Restated();

        await Execute(async db =>
        {
            db.Add(Split(recorded, listing, 3));
            return await db.SaveChangesAsync();
        });
        var after = await Restated();

        var standing = before.Single(row => row.EquityListingId == listing.Id);
        standing.SharesUnavailable.Should().BeFalse();
        standing.DeltaShares.Should().Be(136_582);
        before.TopBuyers().Should().Contain(standing);
        var unknown = after.Single(row => row.EquityListingId == listing.Id);
        unknown.SharesUnavailable.Should().BeTrue();
        unknown.CurrentShares.Should().Be(415_646, "a missing change is never a zero");
        (unknown.CurrentFilerCount, unknown.CurrentValue).Should().Be((9, 318_322_485L));
        after.TopBuyers().Concat(after.TopSellers()).Should().NotContain(unknown);
        after.Count(row => row.SharesUnavailable).Should().Be(1);

        async Task<IReadOnlyList<MarketWideStockActivity>> Restated()
        {
            await using var read = _fixture.CreateDbContext();
            var ranking = await new InstitutionalHoldingRepository(read).GetMarketRanking(
                September,
                June,
                combined: false
            );
            await Restater(read).RestateMarketActivity(ranking.Activity, September, June);
            return ranking.Activity;
        }
    }

    // The host's verified name leads, a fund series follows, and the trust's own name is left to
    // the fund that is its only product, ended ones included.
    [Fact]
    public async Task Label_ProductNames_ComeFromTheHostThenTheSeriesThenAOneFundTrust()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        await using var read = _fixture.CreateDbContext();
        var directory = new RankedSecurityDirectory(
            new EquityIssuerRepository(read),
            new InstitutionalHoldingRepository(read),
            new FundSeriesRepository(read)
        );
        RankedSecurity Product(string ticker) =>
            new(recorded.Listing(ticker).Security.EquityIssuerId, recorded.Listing(ticker).Id);
        var company = new RankedSecurity(recorded.Issuer("GOOGL").Id, null);
        var securities = new[] { "IVV", "VOO", "SPY", "ITOT", "AAXJ" }.Select(Product).ToList();

        var note = new EquitySecurity { EquityIssuerId = company.EquityIssuerId };
        note.Listings.Add(
            new EquityListing
            {
                EquitySecurityId = note.Id,
                Ticker = "NOTE",
                MarketCountryCode = "US",
                IsReferenceListed = true,
                Active = true,
            }
        );
        var onlyNote = new RankedSecurity(company.EquityIssuerId, note.Listings.Single().Id);

        var labels = await directory.Label(
            [.. securities, company],
            new Dictionary<Guid, string>
            {
                [recorded.Listing("IVV").Id] = "Host's name for IVV",
                [recorded.Listing("VOO").Id] = " ",
            }
        );
        await Execute(async db =>
        {
            var trust = await db.Set<EquityIssuer>().SingleAsync(row => row.Cik == "884394");
            var ended = new EquitySecurity { EquityIssuerId = trust.Id };
            ended.Listings.Add(
                new EquityListing
                {
                    EquitySecurityId = ended.Id,
                    Ticker = "SPYX",
                    MarketCountryCode = "US",
                    WasReferenceListed = true,
                    Active = false,
                }
            );
            db.AddRange(ended, note);
            return await db.SaveChangesAsync();
        });
        var later = await directory.Label([Product("SPY"), onlyNote]);

        labels[Product("IVV")].Should().Be(new RankedSecurityLabel("IVV", "Host's name for IVV"));
        labels[Product("VOO")].Name.Should().Be("VANGUARD 500 INDEX FUND");
        labels[Product("SPY")].Name.Should().Be("SPDR S&P 500 ETF Trust");
        labels[Product("ITOT")].Should().Be(new RankedSecurityLabel("ITOT", null));
        labels[Product("AAXJ")].Name.Should().BeNull("it presents a trust of nine funds");
        labels[company].Should().Be(new RankedSecurityLabel("GOOGL", "Alphabet Inc."));
        later[Product("SPY")].Name.Should().BeNull("the trust has listed another product");
        later[onlyNote].Should().Be(new RankedSecurityLabel("NOTE", null), "a note is no company");
    }

    private static (long, long, long, long) Shares(MarketWideStockActivity row) =>
        (
            row.CurrentShares,
            row.PreviousShares,
            row.UnmatchedCurrentShares,
            row.UnmatchedPreviousShares
        );

    private static MarketActivityShareRestater Restater(EquiblesFinancialDbContext context) =>
        new(new EquityIssuerRepository(context), new StockSplitRepository(context));

    private static StockSplit Split(RecordedMostHeldQuarter recorded, string ticker, int ratio) =>
        Split(recorded, recorded.Listing(ticker), ratio);

    private static StockSplit Split(
        RecordedMostHeldQuarter recorded,
        EquityListing listing,
        int ratio
    ) =>
        new()
        {
            EquityIssuerId = listing.Security.EquityIssuerId,
            EquityListingId = listing.Id,
            PriceSeriesTicker = listing.Ticker,
            EffectiveDate = new DateOnly(2026, 8, 3),
            Numerator = ratio,
            Denominator = 1,
            Source = StockSplitSource.ChartFeed,
        };

    private static InstitutionalHolding Position(
        RecordedMostHeldQuarter recorded,
        string ticker,
        DateOnly reportDate,
        long shares,
        long value
    ) =>
        new()
        {
            EquityIssuerId = recorded.Listing(ticker).Security.EquityIssuerId,
            InstitutionalHolderId = recorded
                .Entities.OfType<InstitutionalHolding>()
                .First()
                .InstitutionalHolder.Id,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(10),
            ListedTicker = ticker,
            Shares = shares,
            Value = value,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            FilingType = FilingType.Form13F,
            AccessionNumber = "another-quarter",
        };

    private async Task<MarketRanking> Read(DateOnly current, DateOnly? previous, bool combined)
    {
        await using var read = _fixture.CreateDbContext();
        return await new InstitutionalHoldingRepository(read).GetMarketRanking(
            current,
            previous,
            combined
        );
    }

    private async Task<MarketRankingState> State(
        DateOnly current,
        DateOnly? previous,
        bool combined
    )
    {
        await using var read = _fixture.CreateDbContext();
        return await new InstitutionalHoldingRepository(read).GetMarketRankingState(
            current,
            previous,
            combined
        );
    }

    private async Task Execute(Func<EquiblesFinancialDbContext, Task<int>> write)
    {
        await using var db = _fixture.CreateDbContext();
        await write(db);
    }

    private async Task Seed(RecordedMostHeldQuarter recorded)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.AddRange(recorded.Entities);
        await seed.SaveChangesAsync();
    }
}
