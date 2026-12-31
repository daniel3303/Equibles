using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Congress;

[Collection(ParadeDbCollection.Name)]
public class CongressionalTradeRepositoryListingTests : ParadeDbMcpTestBase
{
    public CongressionalTradeRepositoryListingTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData("DUAL-B", new[] { "DUALB", "" })]
    [InlineData("DUAL-A", new[] { "DUALA" })]
    public async Task DashedClass_ReturnsOnlyItsOwnTrades(string listedTicker, string[] expected)
    {
        await AssertFiledTickers(
            "DUAL-B",
            "DUAL-A",
            listedTicker,
            ["DUALB", "DUALA", "DUALP", ""],
            expected
        );
    }

    [Theory]
    [InlineData("PLAIN", new[] { "PLAIN", "" })]
    [InlineData("PLAINW", new[] { "PLAINW" })]
    public async Task UndashedTicker_KeepsItsTradesAndTheMainLineKeepsUntickeredOnes(
        string listedTicker,
        string[] expected
    )
    {
        await AssertFiledTickers(
            "PLAIN",
            "PLAINW",
            listedTicker,
            ["PLAIN", "PLAINW", ""],
            expected
        );
    }

    private async Task AssertFiledTickers(
        string mainTicker,
        string siblingTicker,
        string listedTicker,
        string[] filedTickers,
        string[] expected
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: mainTicker,
            Name: "Example Holdings",
            SecondaryTickers: [siblingTicker]
        );
        var member = new CongressMember
        {
            Name = "Test, Member",
            Position = CongressPosition.Senator,
        };
        DbContext.Add(stock);
        DbContext.AddRange(
            filedTickers.Select(filedTicker => new CongressionalTrade
            {
                Issuer = stock,
                CongressMember = member,
                FiledTicker = filedTicker,
                TransactionDate = new DateOnly(2024, 12, 1),
                FilingDate = new DateOnly(2024, 12, 11),
                TransactionType = CongressTransactionType.Purchase,
                OwnerType = "Self",
                AssetName = "Example Holdings",
                AmountFrom = 1_001,
                AmountTo = 15_000,
            })
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var tracked = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == stock.Id);
        var line = tracked
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == listedTicker);
        var repository = new CongressionalTradeRepository(DbContext);

        var byTicker = await repository
            .GetByListing(tracked, listedTicker)
            .Select(trade => trade.FiledTicker)
            .ToListAsync();
        var byLine = await CongressionalTradeRepository
            .OfLine(repository.GetAll(), tracked, line, UsListingDays.Open)
            .Select(trade => trade.FiledTicker)
            .ToListAsync();

        byTicker.Should().BeEquivalentTo(expected);
        byLine.Should().BeEquivalentTo(expected);
    }
}
