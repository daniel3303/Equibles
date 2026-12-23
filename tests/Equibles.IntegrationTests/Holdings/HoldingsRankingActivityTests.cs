using Equibles.CommonStocks.Data.Models;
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
    // positions, and those the open window carries, stay with the fund they were filed for.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RebuildQuarter_TickerReusedBetweenQuarterEnds_KeepsEachFundsOwnPositions(
        bool endIsKnown
    )
    {
        await using var seed = FreshContext();
        var trust = Issuer("T1", "FNDA", products: ["FNDA", "FNDB"]);
        var later = Listing(trust, "FNDB");
        var former = FormerListing(
            trust,
            "FNDB",
            delistedOn: endIsKnown ? OpenPrevious.AddDays(20) : null
        );
        if (!endIsKnown)
            later.ListedOn = OpenPrevious.AddDays(45);
        seed.Add(trust);
        void Files(string filer, long before, long after, params DateOnly[] dates)
        {
            foreach (var date in dates)
                seed.Add(Position(trust, filer, date, null, 7, 700));
            if (before > 0)
                seed.Add(Position(trust, filer, OpenPrevious, "FNDB", before, before * 10));
            if (after > 0)
                seed.Add(Position(trust, filer, OpenCurrent, "FNDB", after, after * 20));
        }
        Files("both", 1_000, 1_100, OpenPrevious, OpenCurrent);
        Files("sells", 300, 0, OpenPrevious, OpenCurrent);
        Files("buys", 0, 200, OpenPrevious, OpenCurrent);
        Files("late", 50, 0, OpenPrevious);
        Files("first", 0, 9, OpenCurrent);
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

        static (int, int, int, int) Filers(StockQuarterlyRankingActivity row) =>
            (
                row.CurrentFilerCount,
                row.PreviousFilerCount,
                row.NewFilerCount,
                row.SoldOutFilerCount
            );
        static (long, long, long, long) Shares(StockQuarterlyRankingActivity row) =>
            (
                row.CurrentShares,
                row.PreviousShares,
                row.UnmatchedCurrentShares,
                row.UnmatchedPreviousShares
            );
        static (long, long, long, long) Values(StockQuarterlyRankingActivity row) =>
            (
                row.CurrentValue,
                row.PreviousValue,
                row.UnmatchedCurrentValue,
                row.UnmatchedPreviousValue
            );
    }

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
        bool amended = false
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
            Cusip = $"{_accession:D9}",
        };
    }
}
