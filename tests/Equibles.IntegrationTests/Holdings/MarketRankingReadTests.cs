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
using Equibles.TestSupport;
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
        // One line is left to say which quarter came before; only the stored rows hold the others.
        var left = recorded
            .Entities.OfType<InstitutionalHolding>()
            .First(held => held.ReportDate == recorded.Previous);
        await Execute(db =>
            db.Set<InstitutionalHolding>().Where(held => held.Id != left.Id).ExecuteDeleteAsync()
        );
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

    // September was ranked against March before June came in, and March was amended since. The rows
    // still name March, and nothing dirties September for it: the pair is no longer adjacent.
    [Fact]
    public async Task GetMarketRanking_QuarterArrivedInBetween_NoLongerAnswersFromTheStoredRows()
    {
        var march = new DateOnly(2026, 3, 31);
        var recorded = new RecordedMostHeldQuarter(march, September);
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        var ivvId = recorded.Listing("IVV").Id;
        var stored = await Read(September, march, combined: false);

        await Execute(async db =>
        {
            db.Add(Position(recorded, "IVV", June, shares: 7, value: 700));
            await db.SaveChangesAsync();
            return await db.Set<InstitutionalHolding>()
                .Where(held => held.ReportDate == march && held.ListedTicker == "IVV")
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(held => held.Value, held => held.Value * 2)
                );
        });
        var amended = await Read(September, march, combined: false);

        stored
            .Activity.Single(row => row.EquityListingId == ivvId)
            .PreviousValue.Should()
            .Be(201_998_097);
        amended
            .Activity.Single(row => row.EquityListingId == ivvId)
            .PreviousValue.Should()
            .Be(2 * 201_998_097L);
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

    // Two notes of the bank followed each other under one symbol, and the later one split. That says
    // nothing about the bank's shares, whose row leaves out every product symbol.
    [Fact]
    public async Task RestateMarketActivity_TwoNotesSharedASymbol_KeepsTheBanksOwnShares()
    {
        var recorded = new RecordedMostHeldQuarter();
        AddFormerProduct(recorded.Issuer("BMO"), "FNGU");
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        await Execute(db => Add(db, Split(recorded, "BMO", 2), Split(recorded, "FNGU", 10)));

        var rows = await Restated();

        var bank = rows.Single(row =>
            row.CommonStockId == recorded.Issuer("BMO").Id && row.EquityListingId == null
        );
        bank.SharesUnavailable.Should().BeFalse();
        Shares(bank).Should().Be((52_047, 19_189 * 2, 369, 0));
    }

    // A line of the bank itself and a retired note have used one symbol, so the bank's total has a
    // part no listing row states. Another note's split moves none of it; the bank's own does.
    [Fact]
    public async Task RestateMarketActivity_BankLineAndNoteSharedASymbol_FollowsOnlyTheBanksSplits()
    {
        var recorded = new RecordedMostHeldQuarter();
        var bank = recorded.Issuer("BMO");
        EquityIssuerSeed.SetSecondaryTickers(bank, ["BMO-B"]);
        var (note, line) = (AddFormerProduct(bank, "BMO-B"), recorded.Listing("BMO", "BMO-B"));
        (note.Security.Cusip, line.Security.Cusip) = ("111111101", "222222202");
        await Seed(recorded);
        await Execute(db =>
            Add(db, Position(recorded, line, September, shares: 40, value: 400, "222222202"))
        );
        await recorded.Rank(_fixture.CreateDbContext);
        await Execute(db => Add(db, Split(recorded, "FNGU", 10)));
        var otherNote = Bank(await Restated());
        await Execute(db => Add(db, Split(recorded, "BMO", 2)));
        var own = Bank(await Restated());

        otherNote.SharesUnavailable.Should().BeFalse();
        otherNote.CurrentShares.Should().Be(52_047 + 40);
        own.SharesUnavailable.Should().BeTrue();

        MarketWideStockActivity Bank(IReadOnlyList<MarketWideStockActivity> rows) =>
            rows.Single(row => row.CommonStockId == bank.Id && row.EquityListingId == null);
    }

    // A second fund of the trust once traded as IVV. A split that names its listing is that fund's
    // alone; one that names only the symbol may be either's, so the share change is stated as
    // unavailable: the fund leaves the boards that need one and keeps its value and filers.
    [Fact]
    public async Task RestateMarketActivity_SymbolOfTwoFunds_TakesOnlyTheSplitsThatNameTheFund()
    {
        var recorded = new RecordedMostHeldQuarter();
        var former = AddFormerProduct(recorded.Issuer("AAXJ"), "IVV");
        var listing = recorded.Listing("IVV");
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);

        await Execute(db => Add(db, Split(recorded, former, 5)));
        var othersSplit = Fund(await Restated());
        await Execute(db => Add(db, Split(recorded, listing, 3)));
        var ownSplit = Fund(await Restated());
        var unnamed = Split(recorded, listing, 2);
        (unnamed.EquityListingId, unnamed.EffectiveDate) = (null, new DateOnly(2026, 9, 1));
        await Execute(db => Add(db, unnamed));
        var rows = await Restated();

        othersSplit.SharesUnavailable.Should().BeFalse();
        othersSplit.DeltaShares.Should().Be(136_582);
        ownSplit.SharesUnavailable.Should().BeFalse();
        Shares(ownSplit).Should().Be((415_646, 269_730 * 3, 9_809, 475 * 3));
        var unknown = Fund(rows);
        unknown.SharesUnavailable.Should().BeTrue();
        unknown.CurrentShares.Should().Be(415_646, "a missing change is never a zero");
        (unknown.CurrentFilerCount, unknown.CurrentValue).Should().Be((9, 318_322_485L));
        rows.TopBuyers().Concat(rows.TopSellers()).Should().NotContain(unknown);
        rows.Count(row => row.SharesUnavailable).Should().Be(1);

        MarketWideStockActivity Fund(IReadOnlyList<MarketWideStockActivity> ranked) =>
            ranked.Single(row => row.EquityListingId == listing.Id);
    }

    // Ranked as IVV, the fund has since taken the symbol an ended fund of the trust used, and that
    // one split. A split that names a listing is that listing's; one that names only the symbol
    // another fund used could be either's, and one under the symbol nobody else had is its own.
    [Theory]
    [InlineData("OLDF", true)]
    [InlineData("IVV", false)]
    public async Task RestateMarketActivity_FundRenamedToAnotherFundsSymbol_KeepsItsOwnBasis(
        string unnamedSymbol,
        bool ambiguous
    )
    {
        var recorded = new RecordedMostHeldQuarter();
        var former = AddFormerProduct(recorded.Issuer("AAXJ"), "OLDF");
        var listing = recorded.Listing("IVV");
        await Seed(recorded);
        await recorded.Rank(_fixture.CreateDbContext);
        await Execute(db =>
            db.Set<EquityListing>()
                .Where(row => row.Id == listing.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Ticker, "OLDF"))
        );

        await Execute(db => Add(db, Split(recorded, former, 5)));
        var named = Fund(await Restated());
        var unnamed = Split(recorded, listing, 2);
        (unnamed.EquityListingId, unnamed.PriceSeriesTicker) = (null, unnamedSymbol);
        await Execute(db => Add(db, unnamed));
        var after = Fund(await Restated());

        named.SharesUnavailable.Should().BeFalse();
        Shares(named).Should().Be((415_646, 269_730, 9_809, 475));
        after.SharesUnavailable.Should().Be(ambiguous);
        after.PreviousShares.Should().Be(ambiguous ? 269_730 : 269_730 * 2);

        MarketWideStockActivity Fund(IReadOnlyList<MarketWideStockActivity> ranked) =>
            ranked.Single(row => row.EquityListingId == listing.Id);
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
            _ =>
                Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                    new Dictionary<Guid, string>
                    {
                        [recorded.Listing("IVV").Id] = "Host's name for IVV",
                        [recorded.Listing("VOO").Id] = " ",
                    }
                )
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

    private async Task<IReadOnlyList<MarketWideStockActivity>> Restated()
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

    private static async Task<int> Add(EquiblesFinancialDbContext db, params object[] rows)
    {
        db.AddRange(rows);
        return await db.SaveChangesAsync();
    }

    // An ended fund or note of the issuer that traded under the symbol before today's.
    private static EquityListing AddFormerProduct(EquityIssuer issuer, string ticker)
    {
        var former = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var listing = new EquityListing
        {
            Security = former,
            EquitySecurityId = former.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            WasReferenceListed = true,
            Active = false,
            DelistedOn = new DateOnly(2019, 1, 1),
        };
        former.Listings.Add(listing);
        issuer.Securities.Add(former);
        return listing;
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
    ) => Position(recorded, recorded.Listing(ticker), reportDate, shares, value, null);

    private static InstitutionalHolding Position(
        RecordedMostHeldQuarter recorded,
        EquityListing listing,
        DateOnly reportDate,
        long shares,
        long value,
        string cusip
    ) =>
        new()
        {
            EquityIssuerId = listing.Security.EquityIssuerId,
            Cusip = cusip,
            InstitutionalHolderId = recorded
                .Entities.OfType<InstitutionalHolding>()
                .First()
                .InstitutionalHolder.Id,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(10),
            ListedTicker = listing.Ticker,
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
