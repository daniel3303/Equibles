using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// A settlement between stored ones is found by no request once it has no row left. The import still
/// returns to it when a start stops refusing it.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundShortInterestTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Other = "OTHR";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    // All older than the days the import reads again for corrections.
    private static readonly DateOnly First = Today.AddDays(-200);
    private static readonly DateOnly Interior = Today.AddDays(-150);
    private static readonly DateOnly StartsOn = Today.AddDays(-120);
    private static readonly DateOnly Last = Today.AddDays(-100);

    private EquityListing _fund;

    private static Dictionary<DateOnly, string[]> Published(string symbol = Ticker) =>
        new()
        {
            [First] = [Other],
            [Interior] = [symbol],
            [Last] = [Other, symbol],
        };

    private async Task Seed()
    {
        _fund = Fund(DbContext, StartsOn.AddDays(FundSymbolStartRule.GraceDays));
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000970010",
                Ticker: Other,
                Name: "Sample Other Co"
            )
        );
        ArchiveRead(DbContext);
        await Save();
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task Run(bool acts = true, int times = 1)
    {
        for (var run = 0; run < times; run++)
        {
            await using var db = Fixture.CreateDbContext();
            await Service(db, acts).Refresh(CancellationToken.None);
        }
    }

    private Task Import(
        bool acts = true,
        HashSet<DateOnly> failOnceOn = null,
        params string[] tickers
    ) =>
        FundImports.ImportShortInterest(
            Fixture,
            FundImports.Worker(acts, First, tickers),
            FundImports.ShortInterestSource(Published(), failOnceOn)
        );

    private async Task<List<DateOnly>> Filed(Guid listingId) =>
        (await Rows(DbContext, Table.ShortInterest))
            .Where(row => row.Listing == listingId)
            .Select(row => row.Date)
            .Order()
            .ToList();

    // The start goes, or moves before the interior settlement.
    private async Task Release(bool lifted)
    {
        if (lifted)
            await DbContext
                .Set<EquityListing>()
                .Where(listing => listing.Id == _fund.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.PriceHistoryBackfilled, false)
                );
        else
            Price(DbContext, _fund.Id, Interior.AddDays(10));
        await Save();
        await Run();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_AnInteriorSettlementsOnlyRowWasWithdrawn_FilesItAgainOnceReleased(
        bool lifted
    )
    {
        await Seed();
        await Import(acts: false);
        (await Filed(_fund.Id)).Should().Equal(Interior, Last);
        (await DbContext.Set<ShortInterestSettlement>().AnyAsync())
            .Should()
            .BeFalse("nothing is recorded with the setting off");
        await Run(times: 2);
        (await Filed(_fund.Id)).Should().Equal(Last);

        await Release(lifted);
        await Import();

        (await Filed(_fund.Id)).Should().Equal(Interior, Last);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_AnInteriorSettlementWasOnlyRefused_FilesItOnceTheStartMoves(
        bool filtered
    )
    {
        await Seed();
        await Run(times: 2);
        await Import();
        (await Filed(_fund.Id)).Should().Equal(Last);
        await Release(lifted: false);
        string[] tickers = filtered ? [Ticker] : [];

        await Import(failOnceOn: [Interior], tickers: tickers);
        (await Filed(_fund.Id)).Should().Equal([Last], "the source did not answer");
        await Import(tickers: tickers);

        (await Filed(_fund.Id)).Should().Equal(Interior, Last);
    }

    [Fact]
    public async Task Import_ACoverPageStartWithdrewTheOnlyRow_FilesItAgainOnceItLifts()
    {
        const string company = "COMP";
        await Seed();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970011",
            Ticker: company,
            Name: "Sample Company"
        );
        var earlier = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970012",
            Ticker: "COMQ",
            Name: "Sample Earlier Holder"
        );
        DbContext.AddRange(issuer, earlier);
        var listingId = issuer.Presentation.Listing.Id;
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = listingId,
                Ticker = company,
                StartsOn = StartsOn,
                EarlierHolderFrom = Interior.AddDays(-20),
                EarlierHolderThrough = Interior.AddDays(5),
                WithdrawnFrom = Interior,
                EvidenceSource = ListingSymbolStartService.EvidenceSource,
            }
        );
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = earlier.Id,
                Ticker = company,
                FiledDate = Interior,
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000970012-26-000001",
            }
        );
        Row(DbContext, Table.ShortInterest, listingId, Interior, ticker: company);
        Row(DbContext, Table.ShortInterest, listingId, Last, ticker: company);
        await Save();
        async Task RefreshSymbolStarts()
        {
            await using var db = Fixture.CreateDbContext();
            await SymbolStarts(db).Refresh(CancellationToken.None);
        }
        Task ImportCompany() =>
            FundImports.ImportShortInterest(
                Fixture,
                FundImports.Worker(true, First),
                FundImports.ShortInterestSource(Published(company))
            );

        await RefreshSymbolStarts();
        await ImportCompany();
        (await Filed(listingId)).Should().Equal(Last);
        await DbContext.Set<EquityIssuerTickerEvidence>().ExecuteDeleteAsync();
        await RefreshSymbolStarts();
        await ImportCompany();

        (await Filed(listingId)).Should().Equal(Interior, Last);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_ARowStoredUnderAnotherSymbol_KeepsItsFiguresOnlyWithTheSettingOn(
        bool acts
    )
    {
        // Inside the days the import reads again for corrections.
        await Seed();
        var date = Today.AddDays(-14);
        Row(DbContext, Table.ShortInterest, _fund.Id, date, 99, "OLDF");
        Row(DbContext, Table.ShortInterest, _fund.Id, date.AddDays(-14), 99);
        await Save();

        await FundImports.ImportShortInterest(
            Fixture,
            FundImports.Worker(acts, date.AddDays(-14)),
            FundImports.ShortInterestSource(
                new Dictionary<DateOnly, string[]>
                {
                    [date.AddDays(-14)] = [Ticker],
                    [date] = [Ticker],
                }
            )
        );

        (await Rows(DbContext, Table.ShortInterest))
            .Should()
            .BeEquivalentTo([
                (_fund.Id, "OLDF", date, acts ? 99L : 5L),
                (_fund.Id, Ticker, date.AddDays(-14), 5L),
            ]);
    }

    [Fact]
    public async Task Import_ASettlementEveryLineIsRefusedOn_IsNotAskedForAgain()
    {
        await Seed();
        await Run(times: 2);
        await Import();
        var source = FundImports.ShortInterestSource(Published());

        await FundImports.ImportShortInterest(
            Fixture,
            FundImports.Worker(true, First, Ticker),
            source
        );

        await source.DidNotReceive().GetShortInterest(Interior);
        await source.DidNotReceive().GetShortInterest(Interior, Arg.Any<List<string>>());
    }
}
