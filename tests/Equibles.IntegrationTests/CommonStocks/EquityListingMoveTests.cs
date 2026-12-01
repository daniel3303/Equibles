using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class EquityListingMoveTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    // Airbus's US line, on a security of its own as the US directory builds it, moves into the Paris share's security
    // with the dividend and the split it records: the identity trigger would refuse the move with them in place.
    [Fact]
    public async Task ADividendAndASplitStayWithTheListingTheyMoveWith()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AIR",
            Name: "Airbus SE",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            Isin: "NL0000235190"
        );
        var line = UsEquityDirectory.GetOrAddListing(issuer, "EADSF");
        line.Active = true;
        line.TradingCurrency = "USD";
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var dividend = new CashDividend
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = line.Id,
            Currency = "USD",
            ExDate = new DateOnly(2025, 4, 17),
            AmountPerShare = 0.5m,
            Source = CashDividendSource.ChartFeed,
            CreationTime = new DateTime(2025, 4, 18, 0, 0, 0, DateTimeKind.Utc),
        };
        var split = new StockSplit
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = line.Id,
            PriceSeriesTicker = "EADSF",
            EffectiveDate = new DateOnly(2024, 1, 2),
            Numerator = 2,
            Denominator = 1,
            Source = StockSplitSource.ChartFeed,
            CreationTime = new DateTime(2024, 1, 3, 0, 0, 0, DateTimeKind.Utc),
        };
        DbContext.AddRange(dividend, split);
        await DbContext.SaveChangesAsync();
        var home = issuer.Presentation.Listing.EquitySecurityId;
        DbContext.ChangeTracker.Clear();

        await using (var transaction = await DbContext.Database.BeginTransactionAsync())
        {
            await new EquityListingRepository(DbContext).MoveToSecurity(
                [line.Id],
                home,
                CancellationToken.None
            );
            await transaction.CommitAsync();
        }

        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == line.Id))
            .EquitySecurityId.Should()
            .Be(home);
        var kept = await DbContext.Set<CashDividend>().SingleAsync();
        (kept.Id, kept.EquityListingId, kept.AmountPerShare, kept.ExDate)
            .Should()
            .Be((dividend.Id, line.Id, 0.5m, new DateOnly(2025, 4, 17)));
        var keptSplit = await DbContext.Set<StockSplit>().SingleAsync();
        (keptSplit.Id, keptSplit.EquityListingId, keptSplit.Numerator)
            .Should()
            .Be((split.Id, line.Id, 2m));
    }
}
