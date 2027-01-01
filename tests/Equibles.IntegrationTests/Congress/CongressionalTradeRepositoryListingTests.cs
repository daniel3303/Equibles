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

    // Many companies keep an ended duplicate of a dashed line, spelled as trades are filed.
    [Theory]
    [InlineData("DUAL-B", new[] { "DUALB", "" })]
    [InlineData("DUALB", new[] { "DUALB" })]
    public async Task EndedDuplicate_NeverStopsTheActiveLineFromMatching(
        string listedTicker,
        string[] expected
    )
    {
        await AssertFiledTickers(
            "DUAL-B",
            "DUALB",
            listedTicker,
            ["DUALB", ""],
            expected,
            ended: ["DUALB"]
        );
    }

    [Theory]
    [InlineData("HUBX", new[] { "HUBX", "" })]
    [InlineData("HUB-X", new string[0])]
    public async Task EndedDashedLine_LeavesTheTradesToTheActiveLineOfThatIdentity(
        string listedTicker,
        string[] expected
    )
    {
        await AssertFiledTickers(
            "HUBX",
            "HUB-X",
            listedTicker,
            ["HUBX", ""],
            expected,
            ended: ["HUB-X"]
        );
    }

    [Theory]
    [InlineData("AMB-C", new[] { "" })]
    [InlineData("AMBC", new[] { "AMBC" })]
    public async Task TwoActiveLinesOfOneIdentity_MatchOnlyTheirExactSpelling(
        string listedTicker,
        string[] expected
    )
    {
        await AssertFiledTickers("AMB-C", "AMBC", listedTicker, ["AMBC", ""], expected);
    }

    [Theory]
    [InlineData("GONE-A", new[] { "GONEA" })]
    [InlineData("GONEA", new[] { "GONEA" })]
    public async Task EndedLines_MatchTheirIdentityWhenNoActiveLineHasIt(
        string listedTicker,
        string[] expected
    )
    {
        await AssertFiledTickers(
            "GONE",
            "GONE-A",
            listedTicker,
            ["GONEA"],
            expected,
            ended: ["GONE", "GONE-A", "GONEA"]
        );
    }

    private async Task AssertFiledTickers(
        string mainTicker,
        string siblingTicker,
        string listedTicker,
        string[] filedTickers,
        string[] expected,
        string[] ended = null
    )
    {
        ended ??= [];
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: mainTicker,
            Name: "Example Holdings",
            SecondaryTickers: [.. ended.Append(siblingTicker).Where(ticker => ticker != mainTicker)]
        );
        foreach (
            var line in stock
                .Securities.SelectMany(security => security.Listings)
                .Where(line => ended.Contains(line.Ticker))
        )
        {
            line.Active = false;
        }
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

        // Without lazy loading, only the presented line is in the issuer's collection.
        DbContext.ChangeTracker.LazyLoadingEnabled = false;
        var partlyLoaded = await DbContext
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
                    .ThenInclude(row => row.Security)
            .SingleAsync(row => row.Id == stock.Id);
        var withPartOfItsLines = await new CongressionalTradeRepository(DbContext)
            .GetByListing(partlyLoaded, listedTicker)
            .Select(trade => trade.FiledTicker)
            .ToListAsync();
        DbContext.ChangeTracker.LazyLoadingEnabled = true;
        DbContext.ChangeTracker.Clear();

        var tracked = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == stock.Id);
        var listing = tracked
            .Securities.SelectMany(security => security.Listings)
            .Single(row => row.Ticker == listedTicker);
        var repository = new CongressionalTradeRepository(DbContext);

        var byTicker = await repository
            .GetByListing(tracked, listedTicker)
            .Select(trade => trade.FiledTicker)
            .ToListAsync();
        var byLine = await CongressionalTradeRepository
            .OfLine(repository.GetAll(), tracked, listing, UsListingDays.Open)
            .Select(trade => trade.FiledTicker)
            .ToListAsync();

        withPartOfItsLines.Should().BeEquivalentTo(expected);
        byTicker.Should().BeEquivalentTo(expected);
        byLine.Should().BeEquivalentTo(expected);
    }
}
