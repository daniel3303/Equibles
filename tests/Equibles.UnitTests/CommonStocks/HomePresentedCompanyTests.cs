using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Finra.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.CommonStocks;

// ABCF, the company's silent US line, gave its presentation to XTSE:ABC. Every US record still belongs to ABCF.
public class HomePresentedCompanyTests
{
    private static readonly DateOnly Today = new(2026, 12, 22);
    private static readonly DateOnly Quarter = new(2026, 9, 30);

    [Fact]
    public async Task HoldingsOfTheUsLine_StayInItsHistory()
    {
        await using var db = NewDb();
        var company = HomePresented();
        var filer = new InstitutionalHolder { Cik = "1", Name = "First Capital" };
        db.AddRange(company, filer);
        db.AddRange(
            Holding(company, filer, null, FilingType.Form13F),
            Holding(company, filer, "ABCF", FilingType.Schedule13G)
        );
        await db.SaveChangesAsync();
        var holdings = new InstitutionalHoldingRepository(db);

        (await holdings.Get13FHistoryByListing(company, "ABCF").CountAsync()).Should().Be(1);
        (await holdings.GetLatest13FReportDateByListing(company, "ABCF")).Should().Be(Quarter);
        (await holdings.GetSchedule13DGHistoryByListing(company, "ABCF").CountAsync())
            .Should()
            .Be(1);
        var stake = (await holdings.GetSchedule13DGByHolder(filer))
            .Should()
            .ContainSingle()
            .Subject;
        stake.PresentationTicker.Should().Be("ABCF");
        stake.IssuerListed.Should().BeTrue();
    }

    [Fact]
    public void StakeInALiveUsLine_IsStillCurrent()
    {
        var company = HomePresented();

        Schedule13DGStatus.IsListed(company).Should().BeTrue();
        company.Presentation.PreviousListing.Active = false;
        Schedule13DGStatus.IsListed(company).Should().BeFalse();
    }

    [Fact]
    public async Task ShortRecordsOfTheUsLine_AreStillTheCompanys()
    {
        await using var db = NewDb();
        var company = HomePresented();
        db.Add(company);
        db.AddRange(
            new ShortInterest
            {
                EquityListingId = company.Presentation.PreviousEquityListingId.Value,
                ListedTicker = "ABCF",
                SettlementDate = Quarter,
            },
            new DailyShortVolume
            {
                EquityListingId = company.Presentation.PreviousEquityListingId.Value,
                ListedTicker = "ABCF",
                Date = Quarter,
            }
        );
        await db.SaveChangesAsync();

        (await new ShortInterestRepository(db).GetHistoryByStock(company).CountAsync())
            .Should()
            .Be(1);
        (await new DailyShortVolumeRepository(db).GetHistoryByStock(company).CountAsync())
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task UsLineWithoutTheCusipOfItsRetiredPredecessor_EntersTheHandover()
    {
        await using var db = NewDb();
        var company = EquityIssuerSeed.Create(Ticker: "ABCF", Cik: "1001", Name: "Abc");
        var retired = Equibles.CommonStocks.Data.Helpers.UsEquityDirectory.GetOrAddListing(
            company,
            "ABCDF"
        );
        retired.Active = false;
        retired.Security.Cusip = "48576U205";
        EquityIssuerSeed.PresentAtHome(company, "ABC");
        db.Add(company);
        await db.SaveChangesAsync();

        var candidate = (
            await FtdImportService
                .RenamedPredecessorCandidates(new EquityIssuerRepository(db))
                .ToListAsync()
        )
            .Should()
            .ContainSingle()
            .Subject;
        candidate.PresentationTicker.Should().Be("ABCF");
    }

    // A line that never traded keeps its company only while it is itself new: another line of the filer on an exchange, its
    // own exchange listing, or an empty directory says nothing about that.
    [Theory]
    [InlineData("ABCF", "OTC", 400, true)]
    [InlineData("ABCF", "NYSE", 400, true)]
    [InlineData("ABCX", "NYSE", 20, true)]
    [InlineData(null, null, 0, true)]
    [InlineData("ABCF", "OTC", 20, false)]
    [InlineData("ABCF", "NYSE", 20, false)]
    public async Task LineThatNeverTraded_KeepsTheCompanyOnlyWhileItIsNew(
        string observed,
        string exchange,
        int firstSeenDaysAgo,
        bool weighed
    )
    {
        await using var db = NewDb();
        var company = UsPresented();
        db.Add(company);
        if (observed != null)
            db.AddRange(
                Observation("9999", "OTHER", "NYSE", 500),
                Observation("1001", observed, exchange, firstSeenDaysAgo)
            );
        await db.SaveChangesAsync();

        (await SilentCompanies(db)).Should().Equal(weighed ? [company.Id] : []);
    }

    // The directory's first capture lists every line at once, so being first seen on that day dates none of them.
    [Fact]
    public async Task LineFirstSeenWithTheWholeDirectory_IsNotNew()
    {
        await using var db = NewDb();
        var company = UsPresented();
        db.AddRange(company, Observation("1001", "ABCF", "OTC", 60));
        await db.SaveChangesAsync();

        (await SilentCompanies(db)).Should().Equal(company.Id);
    }

    // The nomination and the public page ask in SQL what the rule asks in memory: a second line is no home listing.
    [Fact]
    public async Task CompanyWithOnlyASecondLineAtHome_StaysOnItsUsLine()
    {
        await using var db = NewDb();
        var company = UsPresented();
        var second = company
            .Securities.SelectMany(security => security.Listings)
            .Single(line => line.Ticker == "ABC");
        second.IsSecondLine = true;
        db.AddRange(company, Observation("1001", "ABCF", "OTC", 400));
        await db.SaveChangesAsync();
        var repository = new EquityIssuerRepository(db);

        (await SilentCompanies(db)).Should().BeEmpty();
        (await repository.GetVenuePresentations()).Should().BeEmpty();

        second.IsSecondLine = false;
        await db.SaveChangesAsync();
        (await SilentCompanies(db)).Should().Equal(company.Id);
        (await repository.GetVenuePresentations()).Keys.Should().Equal(company.Id);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task UsSessionDatedAfterToday_IsNoTradingYet(int daysAgo, bool weighed)
    {
        await using var db = NewDb();
        var company = UsPresented();
        db.Add(company);
        db.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = company.Presentation.EquityListingId,
                SourceTicker = "ABCF",
                Date = Today.AddDays(-daysAgo),
                Close = 1m,
                Volume = 100,
            }
        );
        await db.SaveChangesAsync();

        (await SilentCompanies(db)).Should().Equal(weighed ? [company.Id] : []);
    }

    // The US line took the company back because it trades again, so the public page follows the stored presentation; a
    // company the rule never moved still shows its home listing while its US line is over the counter.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompanyItsUsLineTookBack_ShowsItsUsLine(bool returned)
    {
        await using var db = NewDb();
        var company = UsPresented();
        var us = company.Presentation.Listing;
        db.AddRange(company, Observation("1001", "ABCF", "OTC", 500));
        if (returned)
        {
            var home = company
                .Securities.SelectMany(security => security.Listings)
                .Single(line => line.Ticker == "ABC");
            Move(company, Today.AddDays(-200), (us, []), (home, [0]));
            company.Presentation.Listing.Should().BeSameAs(home);
            Move(company, Today, (us, Enumerable.Range(0, 200).ToArray()), (home, [0]));
            company.Presentation.Listing.Should().BeSameAs(us);
        }
        await db.SaveChangesAsync();

        (await new EquityIssuerRepository(db).GetVenuePresentations())
            .ContainsKey(company.Id)
            .Should()
            .Be(!returned);
    }

    private static void Move(
        EquityIssuer company,
        DateOnly today,
        params (EquityListing Line, int[] DaysAgo)[] traded
    ) =>
        EquityPresentationRule
            .ApplySilentUs(
                [company],
                traded.ToDictionary(
                    line => line.Line.Id,
                    line =>
                        (IReadOnlyCollection<DateOnly>)
                            line.DaysAgo.Select(days => today.AddDays(-days)).ToList()
                ),
                [],
                today
            )
            .Should()
            .Be(1);

    private static Task<List<Guid>> SilentCompanies(EquiblesFinancialDbContext db) =>
        EquityPresentationReconciler.SilentUsCompanies(
            new EquityIssuerRepository(db),
            new EquityDailyStockPriceRepository(db),
            [],
            Today,
            CancellationToken.None
        );

    private static EquityIssuer HomePresented()
    {
        var company = EquityIssuerSeed.Create(Ticker: "ABCF", Cik: "1001", Name: "Abc");
        EquityIssuerSeed.PresentAtHome(company, "ABC");
        return company;
    }

    private static EquityIssuer UsPresented()
    {
        var company = HomePresented();
        company.StateOfIncorporation = "A1";
        company.Presentation.Listing = company.Presentation.PreviousListing;
        company.Presentation.EquityListingId = company.Presentation.Listing.Id;
        company.Presentation.PreviousListing = null;
        company.Presentation.PreviousEquityListingId = null;
        return company;
    }

    private static SecTickerDirectoryObservation Observation(
        string cik,
        string ticker,
        string exchange,
        int firstSeenDaysAgo
    ) =>
        new()
        {
            Cik = cik,
            Ticker = ticker,
            Exchange = exchange,
            FirstObservedOn = Today.AddDays(-firstSeenDaysAgo),
            LastObservedOn = Today,
        };

    private static InstitutionalHolding Holding(
        EquityIssuer company,
        InstitutionalHolder filer,
        string listedTicker,
        FilingType filingType
    ) =>
        new()
        {
            EquityIssuerId = company.Id,
            InstitutionalHolderId = filer.Id,
            ListedTicker = listedTicker,
            FilingDate = Quarter.AddDays(30),
            ReportDate = Quarter,
            FilingType = filingType,
            Shares = 100,
            Value = 1_000,
            ShareType = ShareType.Shares,
            AccessionNumber = $"acc-{filingType}",
        };

    private static EquiblesFinancialDbContext NewDb() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new PricesModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new FinraModuleConfiguration(),
            }
        );
}
