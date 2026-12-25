using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Contract for <see cref="StockQuarterlyRankingActivity"/>: every exchange-traded product ranks
/// on its own figures, an issuer's other lines rank together with each filer counted once, and an
/// issuer without a product keeps exactly its issuer row, in both lanes.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingsRankingActivityTests : IAsyncLifetime
{
    private static readonly DateOnly June = new(2026, 6, 30);
    private static readonly DateOnly September = new(2026, 9, 30);

    // Inside the 45-day filing window, so the rebuild writes both lanes.
    private static readonly DateOnly OpenCurrent = DateOnly
        .FromDateTime(DateTime.UtcNow)
        .AddDays(-20);
    private static readonly DateOnly OpenPrevious = OpenCurrent.AddDays(-92);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly Dictionary<string, InstitutionalHolder> _filers = [];
    private int _accession;

    public HoldingsRankingActivityTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    // 13F rows as filed for 30 June and 30 September 2026 by four filers: funds of one trust, the
    // notes a bank lists beside its shares, Alphabet's two classes with a put, and an amended book.
    [Fact]
    public async Task RebuildQuarter_RecordedBooks_RankEachProductAndKeepCompaniesWhole()
    {
        await using var seed = FreshContext();
        var trust = Issuer("1100663", "AAXJ", products: ["AAXJ", "IVV", "AGG"], retired: ["ILCB"]);
        var bank = Issuer("927971", "BMO", products: ["BULZ", "FNGU", "GDXU"]);
        var alphabet = Issuer("1652044", "GOOGL", secondary: ["GOOG"]);
        seed.AddRange(trust, bank, alphabet);
        void Both(EquityIssuer issuer, string filer, string label, long[] june, long[] september) =>
            seed.AddRange(
                Position(issuer, filer, June, label, june[0], june[1]),
                Position(issuer, filer, September, label, september[0], september[1])
            );
        Both(trust, "1731061", "AGG", [26_692, 2_641_974], [46_164, 4_364_344]);
        Both(trust, "1731061", "ILCB", [4_120, 427_038], [4_131, 0]);
        Both(trust, "1731061", "IVV", [9_992, 7_482_908], [12_256, 9_386_257]);
        Both(trust, "713676", null, [23_958, 2_858_907], [23_763, 2_766_961]);
        Both(trust, "713676", "AGG", [10_972_401, 1_086_048_248], [11_179_542, 1_056_913_895]);
        Both(bank, "1731061", null, [471, 83_225], [1_099, 183_807]);
        Both(bank, "1731061", "BULZ", [70_000, 2_769_900], [2_000, 86_400]);
        Both(bank, "1731061", "FNGU", [135_000, 3_470_850], [320_000, 11_056_000]);
        Both(bank, "713676", null, [15_749, 2_782_846], [15_584, 2_606_423]);
        Both(bank, "713676", "GDXU", [5_000, 426_350], [5_000, 531_350]);
        Both(alphabet, "1731061", null, [90_056, 32_183_312], [106_187, 36_536_822]);
        Both(alphabet, "1731061", "GOOG", [87_614, 30_956_654], [96_298, 32_812_580]);
        Both(alphabet, "713676", "GOOG", [2_870_201, 1_014_128_115], [2_913_726, 992_822_990]);
        seed.AddRange(
            Position(trust, "895421", June, "IVV", 24_670_794, 18_475_710_914),
            Position(trust, "895421", September, "IVV", 25_931_193, 19_859_404_154, amended: true),
            Position(alphabet, "1731061", September, null, 100, 354, option: OptionType.Put),
            // A first 13F: its positions are no purchase.
            Position(trust, "1783879", September, "IVV", 50, 38_292),
            Position(bank, "1783879", September, "FNGU", 53, 1_831)
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(September, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().OnlyContain(row => !row.IsCombined && row.PreviousReportDate == June);

        var trustRows = rows.Where(row => row.EquityIssuerId == trust.Id).ToList();
        trustRows
            .Select(row => row.ProductTicker)
            .Should()
            .BeEquivalentTo("AAXJ", "IVV", "AGG", "ILCB");
        var ivv = trustRows.Single(row => row.ProductTicker == "IVV");
        ivv.EquityListingId.Should().Be(Listing(trust, "IVV").Id);
        (ivv.CurrentFilerCount, ivv.PreviousFilerCount, ivv.NewFilerCount, ivv.SoldOutFilerCount)
            .Should()
            .Be((3, 2, 0, 0), "a first-time filer holds the fund and bought nothing");
        ivv.CurrentShares.Should().Be(12_256 + 25_931_193 + 50);
        ivv.CurrentValue.Should().Be(9_386_257 + 19_859_404_154 + 38_292);
        ivv.PreviousValue.Should().Be(7_482_908 + 18_475_710_914);
        (ivv.UnmatchedCurrentShares, ivv.UnmatchedCurrentValue).Should().Be((50L, 38_292L));
        var presented = trustRows.Single(row => row.ProductTicker == "AAXJ");
        (presented.CurrentFilerCount, presented.CurrentValue)
            .Should()
            .Be((1, 2_766_961L), "the fund presenting its trust ranks on its own holders");

        var bankShares = rows.Single(row =>
            row.EquityIssuerId == bank.Id && row.EquityListingId == null
        );
        bankShares.ProductTicker.Should().BeNull();
        (bankShares.CurrentFilerCount, bankShares.CurrentShares, bankShares.CurrentValue)
            .Should()
            .Be((2, 16_683L, 2_790_230L), "the listed notes stay out of the bank's own rank");
        rows.Count(row => row.EquityIssuerId == bank.Id).Should().Be(4);

        var company = rows.Single(row => row.EquityIssuerId == alphabet.Id);
        ShouldMatchIssuerRow(
            company,
            await read.Set<StockQuarterlyActivity>()
                .SingleAsync(s => s.EquityIssuerId == alphabet.Id)
        );
        company.CurrentFilerCount.Should().Be(2, "a filer of both classes is one filer");

        // Every product agrees with the exact-listing snapshot, which reaches it another way.
        var listings = await read.Set<StockQuarterlyListingActivity>().ToListAsync();
        foreach (var product in rows.Where(row => row.ProductTicker != null))
        {
            var listing = listings.Single(row =>
                row.EquityIssuerId == product.EquityIssuerId
                && row.PriceSeriesTicker == product.ProductTicker
            );
            (product.CurrentShares, product.PreviousShares, product.CurrentValue)
                .Should()
                .Be((listing.CurrentShares, listing.PreviousShares, listing.CurrentValue.Value));
            product.CurrentFilerCount.Should().Be(listing.CurrentFilerCount);
            product.ComputedAt.Should().Be(listing.ComputedAt);
        }
    }

    // One set of trades placed in a fund of a trust, in a bank with a listed note, and in ordinary
    // companies: buys, sales, puts, first filers, late filers and a CIK move must come out alike.
    [Fact]
    public async Task RebuildQuarter_BothLanes_GiveAProductTheFiguresOfAnEqualCompany()
    {
        await using var seed = FreshContext();
        var trust = Issuer("T1", "FNDA", products: ["FNDA", "FNDB"]);
        var company = Issuer("C1", "SOLO");
        var bank = Issuer("B1", "BANK", products: ["NOTE"], secondary: ["BANK-B"]);
        var twoClasses = Issuer("C2", "DUAL", secondary: ["DUAL-B"]);
        seed.AddRange(trust, company, bank, twoClasses);
        void Trade(
            string filer,
            DateOnly date,
            string shareClass,
            long shares,
            OptionType? option = null
        ) =>
            seed.AddRange(
                Position(trust, filer, date, "FNDB", shares, shares * 100, option: option),
                Position(company, filer, date, null, shares, shares * 100, option: option),
                Position(bank, filer, date, shareClass, shares, shares * 100, option: option),
                Position(
                    twoClasses,
                    filer,
                    date,
                    shareClass == null ? null : "DUAL-B",
                    shares,
                    shares * 100,
                    option: option
                )
            );
        // Every filer reports a book for its quarters through the fund and the note below.
        void Files(string filer, params DateOnly[] dates)
        {
            foreach (var date in dates)
                seed.AddRange(
                    Position(trust, filer, date, null, 7, 700),
                    Position(bank, filer, date, "NOTE", 9, 900)
                );
        }
        Files("holds", OpenPrevious, OpenCurrent);
        Trade("holds", OpenPrevious, null, 1_000);
        Trade("holds", OpenCurrent, "BANK-B", 1_200);
        Files("buys", OpenPrevious, OpenCurrent);
        Trade("buys", OpenCurrent, null, 300);
        Files("sells", OpenPrevious, OpenCurrent);
        Trade("sells", OpenPrevious, "BANK-B", 400);
        Files("puts", OpenPrevious, OpenCurrent);
        Trade("puts", OpenCurrent, null, 50_000, OptionType.Put);
        Files("first", OpenCurrent);
        Trade("first", OpenCurrent, null, 9_000);
        Files("late", OpenPrevious);
        Trade("late", OpenPrevious, null, 500);
        Files("moved-from", OpenPrevious);
        Trade("moved-from", OpenPrevious, null, 5_000);
        Files("moved-to", OpenCurrent);
        Trade("moved-to", OpenCurrent, null, 5_500);
        await seed.SaveChangesAsync();
        seed.Add(
            new HolderSuccession
            {
                PredecessorHolderId = _filers["moved-from"].Id,
                SuccessorHolderId = _filers["moved-to"].Id,
                PredecessorLastReportDate = OpenPrevious,
                SuccessorFirstReportDate = OpenCurrent,
                PredecessorGroupValue = 500_000,
                SuccessorGroupValue = 550_000,
            }
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        foreach (var combined in new[] { false, true })
        {
            var lane = rows.Where(row => row.IsCombined == combined).ToList();
            lane.Should().HaveCount(6, "two funds, the note, the bank and two companies");
            var fund = lane.Single(row => row.ProductTicker == "FNDB");
            var bankShares = lane.Single(row =>
                row.EquityIssuerId == bank.Id && row.ProductTicker == null
            );
            foreach (var (security, twin) in new[] { (fund, company), (bankShares, twoClasses) })
            {
                var issuerRow = lane.Single(row => row.EquityIssuerId == twin.Id);
                security
                    .Should()
                    .BeEquivalentTo(
                        issuerRow,
                        options =>
                            options
                                .Excluding(row => row.Id)
                                .Excluding(row => row.EquityIssuerId)
                                .Excluding(row => row.EquityListingId)
                                .Excluding(row => row.ProductTicker)
                    );
            }
        }

        ShouldMatchIssuerRow(
            rows.Single(row => row.EquityIssuerId == company.Id && !row.IsCombined),
            await read.Set<StockQuarterlyActivity>()
                .SingleAsync(s => s.EquityIssuerId == company.Id)
        );
        var open = rows.Single(row => row.ProductTicker == "FNDB" && row.IsCombined);
        // holds 1,200, buys 300, first 9,000, moved-to 5,500; late 500 and moved-from 5,000 carried.
        open.CurrentShares.Should().Be(21_500);
        (open.CurrentFilerCount, open.PreviousFilerCount).Should().Be((7, 4));
        (open.NewFilerCount, open.SoldOutFilerCount)
            .Should()
            .Be((2, 1), "the buyer and the put holder are new; only the seller filed without it");
    }

    // One symbol, two issuers: the trust's retired line and the fund that lists it today. And one
    // symbol a trust gave to a second fund: a quarter belongs to the fund that traded then.
    [Fact]
    public async Task RebuildQuarter_ReusedTicker_RanksTheSecurityBehindIt()
    {
        await using var seed = FreshContext();
        var formerTrust = Issuer("1100663", "AAXJ", products: ["AAXJ"], retired: ["EWY"]);
        var trust = Issuer("930667", "EWJ", products: ["EWJ", "EWY"]);
        var former = FormerListing(trust, "EWY", delistedOn: September.AddDays(20));
        seed.AddRange(formerTrust, trust);
        seed.AddRange(
            Position(formerTrust, "713676", June, "EWY", 9_735, 1_965_494),
            Position(formerTrust, "713676", September, "EWY", 9_654, 1_764_555),
            Position(trust, "1731061", June, "EWY", 397, 80_154),
            Position(trust, "1731061", September, "EWY", 352, 64_338)
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(September, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Single(row => row.EquityIssuerId == formerTrust.Id)
            .Should()
            .Match<StockQuarterlyRankingActivity>(row =>
                row.EquityListingId == Listing(formerTrust, "EWY").Id && row.CurrentShares == 9_654
            );
        rows.Single(row => row.EquityIssuerId == trust.Id)
            .Should()
            .Match<StockQuarterlyRankingActivity>(row =>
                row.EquityListingId == former.Id
                && row.CurrentShares == 352
                && row.CurrentFilerCount == 1
            );
    }

    // A trust ends a fund and gives its symbol to another between the two quarter ends: the earlier
    // positions, and those the open window carries, stay with the fund they were filed for. One
    // recorded date is enough, and so are the filed CUSIPs when no date is recorded.
    [Theory]
    [InlineData("end")]
    [InlineData("start")]
    [InlineData("cusip")]
    [InlineData("isin")]
    [InlineData("alias")]
    public async Task RebuildQuarter_TickerReusedBetweenQuarterEnds_KeepsEachFundsOwnPositions(
        string evidence
    )
    {
        await using var seed = FreshContext();
        var (trust, later, former) = ReusingTrust();
        var filedCusips = evidence is "cusip" or "isin" or "alias";
        switch (evidence)
        {
            case "end":
                former.DelistedOn = OpenPrevious.AddDays(20);
                break;
            case "start":
                later.ListedOn = OpenPrevious.AddDays(45);
                break;
            case "cusip":
                (former.Security.Cusip, later.Security.Cusip) = (FormerCusip, LaterCusip);
                break;
            case "isin":
                (former.Security.Cusip, later.Security.Isin) = (FormerCusip, $"US{LaterCusip}0");
                break;
            case "alias":
                later.Security.Cusip = LaterCusip;
                seed.Add(
                    new EquityIssuerCusipAlias
                    {
                        Issuer = trust,
                        Security = former.Security,
                        Cusip = FormerCusip,
                    }
                );
                break;
        }
        seed.Add(trust);
        SeedReusedSymbol(
            seed,
            trust,
            filedCusips ? FormerCusip : null,
            filedCusips ? LaterCusip : null
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>()
            .Where(row => row.ProductTicker == "FNDB")
            .ToListAsync();
        var listings = await read.Set<StockQuarterlyListingActivity>()
            .Where(row => row.PriceSeriesTicker == "FNDB")
            .ToListAsync();
        rows.Should().HaveCount(4, "two funds in each lane");
        foreach (var combined in new[] { false, true })
        {
            var lane = rows.Where(row => row.IsCombined == combined).ToList();
            var ended = lane.Single(row => row.EquityListingId == former.Id);
            var started = lane.Single(row => row.EquityListingId == later.Id);

            Filers(started).Should().Be((3, 0, 2, 0), "a holder of both funds bought the new one");
            Shares(started).Should().Be((1_309, 0, 9, 0));
            Values(started).Should().Be((26_180, 0, 180, 0));

            // The open window still carries the filer that has not filed yet; closed, it is unmatched.
            Filers(ended).Should().Be((combined ? 1 : 0, 3, 0, 2));
            Shares(ended).Should().Be((combined ? 50 : 0, 1_350, 0, combined ? 0 : 50));
            Values(ended).Should().Be((combined ? 500 : 0, 13_500, 0, combined ? 0 : 500));

            var symbol = listings.Single(row => row.IsCombined == combined);
            (ended.CurrentShares + started.CurrentShares).Should().Be(symbol.CurrentShares);
            (ended.PreviousShares + started.PreviousShares).Should().Be(symbol.PreviousShares);
        }
    }

    // Without evidence no fund gets the positions: not the one trading today, not another fund of
    // the trust, not the trust as a company. The issuer and listing rows still count them.
    [Theory]
    [InlineData("no dates")]
    [InlineData("overlap")]
    [InlineData("gap")]
    [InlineData("filed under another CUSIP")]
    public async Task RebuildQuarter_ReusedTickerWithoutEvidence_RanksThePositionsNowhere(
        string evidence
    )
    {
        await using var seed = FreshContext();
        var (trust, later, former) = ReusingTrust();
        string filedCusip = null;
        switch (evidence)
        {
            case "overlap":
                former.DelistedOn = OpenCurrent.AddDays(5);
                later.ListedOn = OpenPrevious.AddDays(-20);
                break;
            case "gap":
                former.DelistedOn = OpenPrevious.AddDays(-20);
                later.ListedOn = OpenCurrent.AddDays(5);
                break;
            case "filed under another CUSIP":
                former.DelistedOn = OpenPrevious.AddDays(-20);
                later.Security.Cusip = LaterCusip;
                filedCusip = "333333303";
                break;
        }
        // Every position of this trust is under its reused symbol, so it has no row at all.
        var (bareTrust, _, _) = ReusingTrust("T2", "FNDB");
        seed.AddRange(trust, bareTrust);
        SeedReusedSymbol(seed, trust, filedCusip, filedCusip);
        seed.AddRange(
            Position(bareTrust, "both", OpenPrevious, null, 40, 400),
            Position(bareTrust, "both", OpenCurrent, null, 41, 410)
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().HaveCount(2, "only the trust's other fund ranks, once in each lane");
        rows.Should().OnlyContain(row => row.EquityListingId == Listing(trust, "FNDA").Id);
        var closed = rows.Single(row => !row.IsCombined);
        Filers(closed).Should().Be((4, 4, 0, 0));
        Shares(closed).Should().Be((28, 28, 7, 7));
        var open = rows.Single(row => row.IsCombined);
        Filers(open).Should().Be((5, 4, 0, 0));
        Shares(open).Should().Be((35, 28, 7, 0));

        var issuer = await read.Set<StockQuarterlyActivity>()
            .SingleAsync(row => row.EquityIssuerId == trust.Id);
        (issuer.CurrentShares, issuer.PreviousShares).Should().Be((28 + 1_309, 28 + 1_350));
        (issuer.CurrentValue, issuer.PreviousValue).Should().Be((2_800 + 26_180, 2_800 + 13_500));
        (issuer.CurrentFilerCount, issuer.PreviousFilerCount).Should().Be((4, 4));
        var combined = await read.Set<StockQuarterlyActivityCombined>()
            .SingleAsync(row => row.EquityIssuerId == trust.Id);
        (combined.CurrentShares, combined.PreviousShares).Should().Be((35 + 1_359, 28 + 1_350));
        (
            await read.Set<StockQuarterlyActivity>()
                .SingleAsync(row => row.EquityIssuerId == bareTrust.Id)
        )
            .CurrentShares.Should()
            .Be(41);
    }

    // One quarter settled and the other not: the filer may have held this very fund, so its
    // position is no purchase and no sale, while a filer without one still bought or sold.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RebuildQuarter_OneQuarterUnsettled_ComparesTheFilerWithNothing(
        bool currentIsSettled
    )
    {
        await using var seed = FreshContext();
        var (trust, later, former) = ReusingTrust();
        seed.Add(trust);
        if (currentIsSettled)
            // The day the symbol came to the later fund, which may have had another one before.
            seed.Add(
                new EquityListingSymbolStart
                {
                    Listing = later,
                    Ticker = "FNDB",
                    StartsOn = OpenPrevious.AddDays(45),
                    EvidenceSource = "test",
                }
            );
        else
            former.Security.Cusip = FormerCusip;
        SeedReusedSymbol(seed, trust, FormerCusip, LaterCusip);
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>()
            .Where(row => row.ProductTicker == "FNDB")
            .ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should()
            .OnlyContain(row => row.EquityListingId == (currentIsSettled ? later : former).Id);
        foreach (var row in rows)
        {
            if (currentIsSettled)
            {
                Filers(row).Should().Be((3, 0, 1, 0));
                Shares(row).Should().Be((1_309, 0, 1_109, 0));
                Values(row).Should().Be((26_180, 0, 22_180, 0));
                continue;
            }
            Filers(row).Should().Be((row.IsCombined ? 1 : 0, 3, 0, 1));
            Shares(row)
                .Should()
                .Be((row.IsCombined ? 50 : 0, 1_350, 0, row.IsCombined ? 1_000 : 1_050));
            Values(row)
                .Should()
                .Be((row.IsCombined ? 500 : 0, 13_500, 0, row.IsCombined ? 10_000 : 10_500));
        }
    }

    // A filer that still states the ended fund's CUSIP holds the ended fund, whatever trades now.
    [Fact]
    public async Task RebuildQuarter_LateFilerOfAnEndedFund_KeepsItsFund()
    {
        await using var seed = FreshContext();
        var (trust, later, former) = ReusingTrust();
        former.DelistedOn = OpenPrevious.AddDays(-20);
        (former.Security.Cusip, later.Security.Cusip) = (FormerCusip, LaterCusip);
        seed.Add(trust);
        foreach (var date in new[] { OpenPrevious, OpenCurrent })
            seed.AddRange(
                Position(trust, "laggard", date, "FNDB", 10, 100, cusip: FormerCusip),
                Position(trust, "prompt", date, "FNDB", 25, 500, cusip: LaterCusip)
            );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().HaveCount(4);
        rows.Where(row => row.EquityListingId == former.Id)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.CurrentShares == 10 && row.PreviousShares == 10);
        rows.Where(row => row.EquityListingId == later.Id)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.CurrentShares == 25 && row.PreviousShares == 25);
    }

    // A split restates only what the open window carries of the fund that split, in the listing,
    // issuer and ranking rows alike; the closed lane restates nothing.
    [Theory]
    [InlineData("later", 60, true, 1)]
    [InlineData("former", 10, true, 4)]
    // No listing on the split: the fund trading that day split, and in the gap between them neither.
    [InlineData(null, 60, true, 1)]
    [InlineData(null, 10, true, 4)]
    [InlineData(null, 30, true, 1)]
    // Nothing says whose the carried positions are, so no fund's split may move them.
    [InlineData("later", 60, false, 1)]
    [InlineData("former", 10, false, 1)]
    public async Task RebuildQuarter_SplitOfOneFundUnderAReusedTicker_MovesOnlyItsOwnCarry(
        string splitFund,
        int splitDay,
        bool settled,
        int ratio
    )
    {
        await using var seed = FreshContext();
        var (trust, later, former) = ReusingTrust();
        if (settled)
        {
            former.DelistedOn = OpenPrevious.AddDays(20);
            later.ListedOn = OpenPrevious.AddDays(45);
        }
        seed.Add(trust);
        SeedReusedSymbol(seed, trust, null, null);
        seed.AddRange(
            Position(trust, "moved-from", OpenPrevious, "FNDB", 500, 5_000),
            Position(trust, "moved-to", OpenCurrent, "FNDB", 2_100, 42_000),
            new StockSplit
            {
                Issuer = trust,
                Listing = splitFund switch
                {
                    "later" => later,
                    "former" => former,
                    _ => null,
                },
                PriceSeriesTicker = "FNDB",
                EffectiveDate = OpenPrevious.AddDays(splitDay),
                Numerator = 4,
                Denominator = 1,
                Source = StockSplitSource.ChartFeed,
            }
        );
        await seed.SaveChangesAsync();
        seed.Add(
            new HolderSuccession
            {
                PredecessorHolderId = _filers["moved-from"].Id,
                SuccessorHolderId = _filers["moved-to"].Id,
                PredecessorLastReportDate = OpenPrevious,
                SuccessorFirstReportDate = OpenCurrent,
                PredecessorGroupValue = 5_000,
                SuccessorGroupValue = 5_000,
            }
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        // Filed: both 1,100, buys 200, first 9 and moved-to 2,100. Carried: late 50, moved-from 500.
        var symbols = await read.Set<StockQuarterlyListingActivity>()
            .Where(row => row.PriceSeriesTicker == "FNDB")
            .ToListAsync();
        var openSymbol = symbols.Single(row => row.IsCombined);
        openSymbol.CurrentShares.Should().Be(3_409 + 550 * ratio);
        openSymbol.UnmatchedCurrentShares.Should().Be(9 + 500 * ratio);
        openSymbol.PreviousShares.Should().Be(1_850);
        symbols.Single(row => !row.IsCombined).CurrentShares.Should().Be(3_409);
        (await read.Set<StockQuarterlyActivityCombined>().SingleAsync())
            .CurrentShares.Should()
            .Be(35 + 3_409 + 550 * ratio);

        var rows = await read.Set<StockQuarterlyRankingActivity>()
            .Where(row => row.ProductTicker == "FNDB")
            .ToListAsync();
        if (!settled)
        {
            rows.Should().BeEmpty();
            return;
        }
        rows.Should().HaveCount(4);
        foreach (var row in rows)
        {
            if (row.EquityListingId == later.Id)
                Shares(row).Should().Be((3_409, 0, 9, 0));
            else
                Shares(row)
                    .Should()
                    .Be(row.IsCombined ? (550 * ratio, 1_850, 500 * ratio, 0) : (0, 1_850, 0, 50));
        }
    }

    // A bank's retired note and a line of the bank itself have used one symbol: the bank's own row
    // takes its line with every filer counted once, and never the note or an unsettled position.
    [Fact]
    public async Task RebuildQuarter_NoteAndCompanyLineShareASymbol_KeepsTheCompanyRowItsOwn()
    {
        await using var seed = FreshContext();
        var bank = Issuer("B1", "BANK", products: ["NOTE"], secondary: ["BNKN"]);
        var line = Listing(bank, "BNKN");
        var note = FormerListing(bank, "BNKN", delistedOn: null);
        (note.Security.Cusip, line.Security.Cusip) = (FormerCusip, LaterCusip);
        seed.Add(bank);
        foreach (var date in new[] { OpenPrevious, OpenCurrent })
            seed.AddRange(
                Position(bank, "bank", date, null, 10, 100),
                Position(bank, "bank", date, "BNKN", 5, 50, cusip: LaterCusip),
                Position(bank, "bank", date, "NOTE", 3, 30),
                Position(bank, "note", date, "BNKN", 20, 200, cusip: FormerCusip),
                Position(bank, "unsettled", date, "BNKN", 40, 400, cusip: "333333303")
            );
        seed.Add(Position(bank, "late", OpenPrevious, "BNKN", 8, 80, cusip: LaterCusip));
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().HaveCount(6, "the bank, its live note and the retired one, in each lane");
        foreach (var combined in new[] { false, true })
        {
            var lane = rows.Where(row => row.IsCombined == combined).ToList();
            var company = lane.Single(row => row.EquityListingId == null);
            company.ProductTicker.Should().BeNull();
            Filers(company).Should().Be((combined ? 2 : 1, 2, 0, 0));
            Shares(company).Should().Be((combined ? 23 : 15, 23, 0, combined ? 0 : 8));
            Values(company).Should().Be((combined ? 230 : 150, 230, 0, combined ? 0 : 80));
            Shares(lane.Single(row => row.EquityListingId == note.Id)).Should().Be((20, 20, 0, 0));
            Shares(lane.Single(row => row.ProductTicker == "NOTE")).Should().Be((3, 3, 0, 0));
        }
        (await read.Set<StockQuarterlyActivity>().SingleAsync()).CurrentShares.Should().Be(78);
        (await read.Set<StockQuarterlyActivityCombined>().SingleAsync())
            .CurrentShares.Should()
            .Be(86);
    }

    // A company whose home listing stands in for a silent US line still ranks by its US main line:
    // the US line's active state decides whether it ranks, null labels resolve to the US symbol, and
    // carried shares under a reused US symbol adopt events confirmed on the home listing.
    [Fact]
    public async Task RebuildQuarter_HomeListingStandingInForSilentUsLine_RanksByTheUsMainLine()
    {
        await using var seed = FreshContext();
        var company = Issuer("C1", "CMPF");
        EquityIssuerSeed.PresentAtHome(company, "CMP").Active = false;

        var delistedUs = Issuer("D1", "OLDF", products: ["OLDN"]);
        Listing(delistedUs, "OLDF").Active = false;
        EquityIssuerSeed.PresentAtHome(delistedUs, "OLD");

        var trust = Issuer("T1", "TRSF", products: ["TRSF"], secondary: ["CLSD"]);
        Listing(trust, "CLSD").Active = false;
        EquityIssuerSeed.PresentAtHome(trust, "TRS").Active = false;

        var bank = Issuer("B1", "BNKF", products: ["NOTE"]);
        var usBank = Listing(bank, "BNKF");
        var retiredNote = FormerListing(bank, "BNKF", delistedOn: null);
        (retiredNote.Security.Cusip, usBank.Security.Cusip) = (FormerCusip, LaterCusip);
        var homeBank = EquityIssuerSeed.PresentAtHome(bank, "BNK");

        seed.AddRange(company, delistedUs, trust, bank);
        seed.AddRange(
            Position(company, "holder", OpenPrevious, null, 100, 1_000),
            Position(company, "holder", OpenCurrent, "CMPF", 120, 1_200),
            Position(delistedUs, "holder", OpenPrevious, null, 50, 500),
            Position(delistedUs, "holder", OpenCurrent, "OLDN", 30, 300),
            Position(trust, "holder", OpenPrevious, null, 100, 1_000),
            Position(trust, "holder", OpenCurrent, null, 100, 1_000),
            Position(trust, "other", OpenCurrent, "TRSF", 50, 500),
            Position(trust, "holder", OpenCurrent, "CLSD", 20, 200),
            Position(bank, "holder", OpenPrevious, null, 10, 100, cusip: LaterCusip),
            Position(bank, "holder", OpenCurrent, null, 20, 200, cusip: LaterCusip),
            Position(bank, "holder", OpenCurrent, "BNKF", 5, 50, cusip: LaterCusip),
            Position(bank, "holder", OpenPrevious, "NOTE", 3, 30),
            Position(bank, "holder", OpenCurrent, "NOTE", 3, 30),
            Position(bank, "other", OpenPrevious, "BNKF", 30, 300, cusip: FormerCusip),
            Position(bank, "other", OpenCurrent, "BNKF", 30, 300, cusip: FormerCusip),
            Position(bank, "late", OpenPrevious, null, 8, 80, cusip: LaterCusip),
            Position(bank, "late", OpenPrevious, "BNKF", 7, 70, cusip: FormerCusip),
            new StockSplit
            {
                Issuer = bank,
                Listing = usBank,
                PriceSeriesTicker = "BNKF",
                EffectiveDate = OpenPrevious.AddDays(30),
                Numerator = 2,
                Denominator = 1,
                ShareCountEvidence = StockSplitShareCountEvidence.Contradicted,
                Source = StockSplitSource.ChartFeed,
            },
            new StockSplit
            {
                Issuer = bank,
                Listing = homeBank,
                PriceSeriesTicker = "BNK",
                EffectiveDate = OpenPrevious.AddDays(30),
                Numerator = 2,
                Denominator = 1,
                ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
                Source = StockSplitSource.ChartFeed,
            }
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(OpenCurrent, CancellationToken.None);

        await using var read = FreshContext();
        var rows = await read.Set<StockQuarterlyRankingActivity>().ToListAsync();
        rows.Should().NotContain(row => row.EquityIssuerId == delistedUs.Id);
        rows.Should()
            .HaveCount(12, "the company, two trust funds and three bank securities per lane");

        foreach (var combined in new[] { false, true })
        {
            var lane = rows.Where(row => row.IsCombined == combined).ToList();

            var companyRow = lane.Single(row => row.EquityIssuerId == company.Id);
            companyRow.EquityListingId.Should().BeNull();
            Shares(companyRow).Should().Be((120, 100, 0, 0));
            Values(companyRow).Should().Be((1_200, 1_000, 0, 0));

            var mainFund = lane.Single(row => row.ProductTicker == "TRSF");
            mainFund.EquityListingId.Should().Be(Listing(trust, "TRSF").Id);
            Filers(mainFund).Should().Be((2, 1, 1, 0));
            Shares(mainFund).Should().Be((150, 100, 0, 0));
            Values(mainFund).Should().Be((1_500, 1_000, 0, 0));

            var closedFund = lane.Single(row => row.ProductTicker == "CLSD");
            closedFund.EquityListingId.Should().Be(Listing(trust, "CLSD").Id);
            Filers(closedFund).Should().Be((1, 0, 1, 0));
            Shares(closedFund).Should().Be((20, 0, 0, 0));
            Values(closedFund).Should().Be((200, 0, 0, 0));

            var bankShares = lane.Single(row =>
                row.EquityIssuerId == bank.Id && row.EquityListingId == null
            );
            Filers(bankShares).Should().Be((combined ? 2 : 1, 2, 0, 0));
            Shares(bankShares).Should().Be((combined ? 41 : 25, 18, 0, combined ? 0 : 8));
            Values(bankShares).Should().Be((combined ? 330 : 250, 180, 0, combined ? 0 : 80));

            var retiredRow = lane.Single(row => row.EquityListingId == retiredNote.Id);
            Filers(retiredRow).Should().Be((combined ? 2 : 1, 2, 0, 0));
            Shares(retiredRow).Should().Be((combined ? 37 : 30, 37, 0, combined ? 0 : 7));
            Values(retiredRow).Should().Be((combined ? 370 : 300, 370, 0, combined ? 0 : 70));

            Shares(lane.Single(row => row.ProductTicker == "NOTE")).Should().Be((3, 3, 0, 0));
        }

        var bankListings = await read.Set<StockQuarterlyListingActivity>()
            .Where(row => row.EquityIssuerId == bank.Id && row.PriceSeriesTicker == "BNKF")
            .ToListAsync();
        bankListings.Single(row => !row.IsCombined).CurrentShares.Should().Be(55);
        bankListings.Single(row => row.IsCombined).CurrentShares.Should().Be(78);
        (
            await read.Set<StockQuarterlyActivityCombined>()
                .SingleAsync(row => row.EquityIssuerId == bank.Id)
        )
            .CurrentShares.Should()
            .Be(81);
    }

    private const string FormerCusip = "111111101";
    private const string LaterCusip = "222222202";

    // A trust whose symbol FNDB named a retired fund and names another today, with nothing recorded
    // that tells the two apart.
    private static (EquityIssuer Trust, EquityListing Later, EquityListing Former) ReusingTrust(
        string cik = "T1",
        string presented = "FNDA"
    )
    {
        var trust = Issuer(
            cik,
            presented,
            products: presented == "FNDB" ? ["FNDB"] : [presented, "FNDB"]
        );
        var later = Listing(trust, "FNDB");
        return (trust, later, FormerListing(trust, "FNDB", delistedOn: null));
    }

    // Every way to hold the symbol over the two quarters, each filer with a book in the other fund.
    private void SeedReusedSymbol(
        EquiblesFinancialDbContext seed,
        EquityIssuer trust,
        string previousCusip,
        string currentCusip
    )
    {
        void Files(string filer, long before, long after, params DateOnly[] dates)
        {
            foreach (var date in dates)
                seed.Add(Position(trust, filer, date, null, 7, 700));
            if (before > 0)
                seed.Add(
                    Position(
                        trust,
                        filer,
                        OpenPrevious,
                        "FNDB",
                        before,
                        before * 10,
                        cusip: previousCusip
                    )
                );
            if (after > 0)
                seed.Add(
                    Position(
                        trust,
                        filer,
                        OpenCurrent,
                        "FNDB",
                        after,
                        after * 20,
                        cusip: currentCusip
                    )
                );
        }
        Files("both", 1_000, 1_100, OpenPrevious, OpenCurrent);
        Files("sells", 300, 0, OpenPrevious, OpenCurrent);
        Files("buys", 0, 200, OpenPrevious, OpenCurrent);
        Files("late", 50, 0, OpenPrevious);
        Files("first", 0, 9, OpenCurrent);
    }

    private static (int, int, int, int) Filers(StockQuarterlyRankingActivity row) =>
        (row.CurrentFilerCount, row.PreviousFilerCount, row.NewFilerCount, row.SoldOutFilerCount);

    private static (long, long, long, long) Shares(StockQuarterlyRankingActivity row) =>
        (
            row.CurrentShares,
            row.PreviousShares,
            row.UnmatchedCurrentShares,
            row.UnmatchedPreviousShares
        );

    private static (long, long, long, long) Values(StockQuarterlyRankingActivity row) =>
        (
            row.CurrentValue,
            row.PreviousValue,
            row.UnmatchedCurrentValue,
            row.UnmatchedPreviousValue
        );

    // A product that leaves every book, and a combined lane left by a closed window, keep no row.
    [Fact]
    public async Task RebuildQuarter_RemovesRowsNoLongerHeldAndTheClosedWindowsLane()
    {
        await using var seed = FreshContext();
        var trust = Issuer("T1", "FNDA", products: ["FNDA", "FNDB"]);
        seed.Add(trust);
        seed.AddRange(
            Position(trust, "holds", June, null, 10, 1_000),
            Position(trust, "holds", September, null, 10, 1_000),
            Stale(isCombined: false),
            Stale(isCombined: true)
        );
        await seed.SaveChangesAsync();

        await BuildService().RebuildQuarterAsync(September, CancellationToken.None);

        await using var read = FreshContext();
        (await read.Set<StockQuarterlyRankingActivity>().SingleAsync())
            .ProductTicker.Should()
            .Be("FNDA");

        StockQuarterlyRankingActivity Stale(bool isCombined) =>
            new()
            {
                EquityIssuerId = trust.Id,
                EquityListingId = Listing(trust, "FNDB").Id,
                ProductTicker = "FNDB",
                ReportDate = September,
                IsCombined = isCombined,
                CurrentFilerCount = 5,
            };
    }

    private static void ShouldMatchIssuerRow(
        StockQuarterlyRankingActivity ranked,
        StockQuarterlyActivity issuer
    )
    {
        ranked.EquityListingId.Should().BeNull();
        ranked
            .Should()
            .BeEquivalentTo(issuer, options => options.Excluding(row => row.ListingShares));
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var context = _fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private HoldingsAggregateRefreshService BuildService()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(FreshContext());
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
    }

    private static EquityIssuer Issuer(
        string cik,
        string ticker,
        List<string> products = null,
        List<string> secondary = null,
        List<string> retired = null
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"Issuer {cik}",
            Cik: cik,
            SecondaryTickers: [.. secondary ?? [], .. retired ?? []],
            ReferenceTickers: products
        );
        foreach (var symbol in retired ?? [])
            Listing(issuer, symbol).Active = false;
        return issuer;
    }

    // A retired fund of the trust that used the symbol before the fund listing it today.
    private static EquityListing FormerListing(
        EquityIssuer trust,
        string ticker,
        DateOnly? delistedOn
    )
    {
        var security = new EquitySecurity { Issuer = trust, EquityIssuerId = trust.Id };
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            WasReferenceListed = true,
            Active = false,
            DelistedOn = delistedOn,
        };
        security.Listings.Add(listing);
        trust.Securities.Add(security);
        return listing;
    }

    private static EquityListing Listing(EquityIssuer issuer, string ticker) =>
        issuer
            .Securities.SelectMany(security => security.Listings)
            .First(listing => listing.Ticker == ticker);

    private InstitutionalHolding Position(
        EquityIssuer issuer,
        string filer,
        DateOnly reportDate,
        string listedTicker,
        long shares,
        long value,
        OptionType? option = null,
        bool amended = false,
        string cusip = null
    )
    {
        if (!_filers.TryGetValue(filer, out var holder))
            _filers[filer] = holder = new InstitutionalHolder { Cik = filer, Name = filer };
        var accession = $"acc-{++_accession}";
        return new InstitutionalHolding
        {
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
            InstitutionalHolder = holder,
            FilingDate = reportDate.AddDays(40),
            ReportDate = reportDate,
            Shares = shares,
            Value = value,
            ShareType = ShareType.Shares,
            OptionType = option,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            FilingType = FilingType.Form13F,
            ListedTicker = listedTicker,
            AccessionNumber = accession,
            IsAmendment = amended,
            Cusip = cusip ?? $"{_accession:D9}",
        };
    }
}
