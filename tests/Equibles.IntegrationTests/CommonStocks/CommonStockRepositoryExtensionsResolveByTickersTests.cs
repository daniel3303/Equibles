using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// Contract: a ticker the list lookup answers names the company and the line the single lookup names. A ticker one read
/// cannot settle stays out, so that its caller asks the single lookup instead of showing a wrong company.
/// </summary>
public class CommonStockRepositoryExtensionsResolveByTickersTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _repository;

    public CommonStockRepositoryExtensionsResolveByTickersTests()
    {
        _dbContext = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _repository = new EquityIssuerRepository(_dbContext);
    }

    public void Dispose() => _dbContext.Dispose();

    private async Task Seed(params EquityIssuer[] companies)
    {
        _dbContext.AddRange(companies);
        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task ResolveByTickers_OneCompanyClaimsIt_NamesWhatTheSingleLookupNames()
    {
        var presentedAtHome = EquityIssuerSeed.Create(Ticker: "NTRF", Name: "Nutrients");
        EquityIssuerSeed.PresentAtHome(presentedAtHome, "NTR");
        await Seed(
            EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple"),
            EquityIssuerSeed.Create(
                Ticker: "BRK-B",
                Name: "Berkshire",
                SecondaryTickers: ["BRK-A"]
            ),
            EquityIssuerSeed.Create(Ticker: "GOOGL", Name: "Alphabet", SecondaryTickers: ["GOOG"]),
            EquityIssuerSeed.Create(Ticker: "PORT.U", Name: "Units"),
            presentedAtHome
        );
        string[] asked = [" aapl ", "BRK.B", "BRK-A", "GOOG", "PORT.U", "NTRF"];

        var resolved = await _repository.ResolveByTickers(asked);

        asked
            .Select(ticker => (resolved[ticker].Stock.Name, resolved[ticker].Line.Ticker))
            .Should()
            .Equal(
                ("Apple", "AAPL"),
                ("Berkshire", "BRK-B"),
                ("Berkshire", "BRK-A"),
                ("Alphabet", "GOOG"),
                ("Units", "PORT.U"),
                ("Nutrients", "NTRF")
            );
        foreach (var ticker in asked)
        {
            var (stock, _) = await _repository.ResolveByTicker(ticker);
            resolved[ticker].Stock.Should().BeSameAs(stock);
            resolved[ticker]
                .Line.Ticker.Should()
                .Be(SecondaryTickerPolicy.ResolveListedTicker(stock, ticker));
        }
    }

    [Theory]
    [InlineData("two companies claim it", "SAME")]
    [InlineData("the other company's main line carries no flag", "SAME")]
    [InlineData("the dash spelling presents another company", "SAME.B")]
    [InlineData("only a reference line carries it", "SAME")]
    [InlineData("its line no longer trades", "SAME")]
    [InlineData("two lines of one company carry it", "SAME")]
    [InlineData("it trades outside the US only", "SAME")]
    [InlineData("it names an exchange", "XTSE:SAME")]
    [InlineData("nobody holds it", "ZZZZ")]
    [InlineData("it is no ticker", "^SAME")]
    public async Task ResolveByTickers_OneReadCannotSettleIt_LeavesTheTickerOut(
        string reason,
        string ticker
    )
    {
        await Seed(Companies(reason));

        var resolved = await _repository.ResolveByTickers(["FRST", ticker]);

        resolved.Keys.Should().Equal("FRST");
    }

    private static EquityIssuer[] Companies(string reason)
    {
        var first = EquityIssuerSeed.Create(Ticker: "FRST", Name: "First");
        var second = EquityIssuerSeed.Create(Ticker: "SCND", Name: "Second");
        switch (reason)
        {
            case "two companies claim it":
                EquityIssuerSeed.SetReferenceTickers(first, ["SAME"]);
                EquityIssuerSeed.SetSecondaryTickers(second, ["SAME"]);
                break;
            case "the other company's main line carries no flag":
                EquityIssuerSeed.SetSecondaryTickers(first, ["SAME"]);
                second = EquityIssuerSeed.Create(Ticker: "SAME", Name: "Second");
                second.Presentation.Listing.IsDirectoryListed = false;
                break;
            case "the dash spelling presents another company":
                EquityIssuerSeed.SetSecondaryTickers(first, ["SAME.B"]);
                second = EquityIssuerSeed.Create(Ticker: "SAME-B", Name: "Second");
                break;
            case "only a reference line carries it":
                EquityIssuerSeed.SetReferenceTickers(first, ["SAME"]);
                break;
            case "its line no longer trades":
                EquityIssuerSeed.SetSecondaryTickers(first, ["SAME"]);
                var retired = UsEquityDirectory.GetOrAddListing(first, "SAME");
                retired.IsReferenceListed = true;
                retired.Active = false;
                break;
            case "two lines of one company carry it":
                EquityIssuerSeed.SetSecondaryTickers(first, ["SAME"]);
                var sibling = new EquitySecurity { Issuer = first, EquityIssuerId = first.Id };
                sibling.Listings.Add(
                    new EquityListing
                    {
                        Security = sibling,
                        EquitySecurityId = sibling.Id,
                        Ticker = "SAME",
                        MarketCountryCode = "US",
                        IsDirectoryListed = true,
                    }
                );
                first.Securities.Add(sibling);
                break;
            case "it trades outside the US only":
            case "it names an exchange":
                EquityIssuerSeed.PresentAtHome(first, "SAME");
                break;
        }
        return [first, second];
    }
}
