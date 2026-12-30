using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.CommonStocks;

// A departed company whose ticker another company trades now is read by the ticker and the day its line was delisted.
public class DatedUsSymbolResolutionTests : IDisposable
{
    private static readonly DateOnly LorillardDelistedOn = new(2015, 6, 15);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _repository;

    public DatedUsSymbolResolutionTests()
    {
        _dbContext = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _repository = new EquityIssuerRepository(_dbContext);
    }

    public void Dispose() => _dbContext.Dispose();

    private static EquityIssuer Departed(
        string ticker,
        string name,
        string cik,
        DateOnly? delistedOn
    ) =>
        EquityIssuerSeed.Create(
            Ticker: ticker,
            Active: false,
            DelistedOn: delistedOn,
            Name: name,
            Cik: cik
        );

    private async Task Seed(params EquityIssuer[] issuers)
    {
        _dbContext.AddRange(issuers);
        await _dbContext.SaveChangesAsync();
    }

    // LO was Lorillard's until 2015-06-15 and is an exchange-traded fund's now.
    private Task SeedLorillardAndTheFund() =>
        Seed(
            Departed("LO", "Lorillard, Inc.", "1424847", LorillardDelistedOn),
            EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust", Cik: "1722388")
        );

    [Theory]
    [InlineData("LO@2015-06-15")]
    [InlineData(" lo@2015-06-15 ")]
    [InlineData("LO@2015")]
    public async Task DatedSymbol_ReachesTheDepartedCompanyBehindAReusedTicker(string symbol)
    {
        await SeedLorillardAndTheFund();

        var (stock, line, error) = await _repository.ResolveDatedUsLine(symbol);
        var (historyStock, readTicker, _) = await _repository.ResolveByTickerForHistory(symbol);

        error.Should().BeNull();
        stock!.Name.Should().Be("Lorillard, Inc.");
        line.DelistedOn.Should().Be(LorillardDelistedOn);
        (await _repository.ResolveByTickerIncludingDelisted(symbol)).Stock.Should().BeSameAs(stock);
        (await _repository.ResolveIssuerIncludingDelisted(symbol)).Stock.Should().BeSameAs(stock);
        historyStock.Should().BeSameAs(stock);
        readTicker.Should().Be("LO");
        (await _repository.DisplaySymbol(line)).Should().Be("LO@2015-06-15");
    }

    [Fact]
    public async Task BareTicker_KeepsItsCurrentOwnerAndSaysNothingOfTheEarlierCompany()
    {
        await SeedLorillardAndTheFund();

        var (current, currentError) = await _repository.ResolveByTicker("LO");
        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("LO");

        current!.Name.Should().Be("Fund trust");
        currentError.Should().BeNull();
        stock.Should().BeSameAs(current);
        error.Should().BeNull();
        (await _repository.DisplaySymbol(UsEquityDirectory.MainLine(stock))).Should().Be("LO");
    }

    [Fact]
    public async Task LiveRead_RefusesADatedSymbolAsItRefusesADelistedTicker()
    {
        await SeedLorillardAndTheFund();
        await Seed(Departed("GONE", "Gone Corp", "9", new DateOnly(2019, 4, 1)));

        var (stock, error) = await _repository.ResolveByTicker("LO@2015-06-15");
        var (_, _, listingError) = await _repository.ResolveListing("LO@2015-06-15");
        var described = await _repository.DescribeRetiredUsTicker("LO@2015-06-15");

        stock.Should().BeNull();
        error.Should().Be("Stock 'LO@2015-06-15' not found.");
        listingError.Should().Be(error);
        (await _repository.ResolveByTicker("GONE")).Error.Should().Be("Stock 'GONE' not found.");
        described.AnyRetired.Should().BeTrue();
        described
            .Note.Should()
            .Be("US listing 'LO@2015-06-15' (Lorillard, Inc.) was delisted on 2015-06-15.");
        (await _repository.DescribeRetiredUsTicker("GONE"))
            .Note.Should()
            .Be("US listing 'GONE' (Gone Corp) was delisted on 2019-04-01.");
    }

    [Fact]
    public async Task TwoFormerOwners_BareTickerFailsClosedNamingTheirDatedSymbols()
    {
        await Seed(
            Departed("TWICE", "First owner", "4201", new DateOnly(2004, 5, 6)),
            Departed("TWICE", "Second owner", "4202", new DateOnly(2010, 1, 4))
        );

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("TWICE");
        var described = await _repository.DescribeRetiredUsTicker("TWICE");

        const string forms = "TWICE@2004-05-06 (First owner), TWICE@2010-01-04 (Second owner)";
        stock.Should().BeNull();
        error.Should().StartWith("Listed security 'TWICE' is ambiguous.").And.Contain(forms);
        described.Note.Should().Contain("held by more than one company").And.Contain(forms);
        (await _repository.ResolveByTickerIncludingDelisted("TWICE@2010-01-04"))
            .Stock!.Name.Should()
            .Be("Second owner");
        (await _repository.ResolveByTickerIncludingDelisted("TWICE@2004"))
            .Stock!.Name.Should()
            .Be("First owner");
    }

    [Fact]
    public async Task YearForm_TwoLinesDelistedThatYear_NamesBothAndReadsNeither()
    {
        await Seed(
            Departed("TWICE", "First owner", "4201", new DateOnly(2010, 1, 4)),
            Departed("TWICE", "Second owner", "4202", new DateOnly(2010, 11, 30)),
            EquityIssuerSeed.Create(Ticker: "TWICE", Name: "Current owner", Cik: "4203")
        );

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("TWICE@2010");

        stock.Should().BeNull();
        error
            .Should()
            .StartWith("Listed security 'TWICE@2010' is ambiguous.")
            .And.Contain("TWICE@2010-01-04 (First owner), TWICE@2010-11-30 (Second owner)");
    }

    [Theory]
    [InlineData("LO@2014")]
    [InlineData("LO@2015-06-16")]
    public async Task DateNoLineEndedOn_IsNotFoundAndNamesTheDatesThatExist(string symbol)
    {
        await SeedLorillardAndTheFund();

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted(symbol);

        stock.Should().BeNull();
        error
            .Should()
            .StartWith($"Stock '{symbol}' not found.")
            .And.Contain("LO@2015-06-15 (Lorillard, Inc.)");
        (await _repository.DescribeRetiredUsTicker(symbol))
            .Note.Should()
            .Contain("LO@2015-06-15 (Lorillard, Inc.)");
    }

    [Fact]
    public async Task TwoLinesOfOneTickerDelistedOnOneDay_NameNeither()
    {
        var day = new DateOnly(2010, 1, 4);
        await Seed(
            Departed("TWICE", "First owner", "4201", day),
            Departed("TWICE", "Second owner", "4202", day)
        );

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("TWICE@2010-01-04");
        var (_, bareError) = await _repository.ResolveByTickerIncludingDelisted("TWICE");

        stock.Should().BeNull();
        error.Should().Be("Listed security 'TWICE@2010-01-04' is ambiguous.");
        // A symbol that reads nothing back is never offered.
        bareError.Should().Be("Listed security 'TWICE' is ambiguous.");
    }

    [Fact]
    public async Task RetiredLineWithoutADelistingDate_GetsNoDatedSymbol()
    {
        await Seed(
            Departed("OLD", "Undated owner", "4301", null),
            EquityIssuerSeed.Create(Ticker: "OLD", Name: "Current owner", Cik: "4302"),
            Departed("LONE", "Undated and alone", "4303", null)
        );
        var undated = _dbContext
            .Set<EquityListing>()
            .Single(listing => listing.Ticker == "OLD" && !listing.Active);

        var (stock, error) = await _repository.ResolveByTickerIncludingDelisted("OLD@2015");

        stock.Should().BeNull();
        error.Should().Be("Stock 'OLD@2015' not found.");
        (await _repository.DisplaySymbol(undated)).Should().Be("OLD");
        (await _repository.ResolveByTickerIncludingDelisted("LONE"))
            .Stock!.Name.Should()
            .Be("Undated and alone");
    }

    [Fact]
    public async Task TickerNeverReused_ReadsTheSameLineBothWaysAndPrintsBare()
    {
        await Seed(Departed("GONE", "Gone Corp", "9", new DateOnly(2019, 4, 1)));

        var (bare, _) = await _repository.ResolveByTickerIncludingDelisted("GONE");
        var (stock, line, error) = await _repository.ResolveDatedUsLine("GONE@2019-04-01");

        error.Should().BeNull();
        stock.Should().BeSameAs(bare);
        (await _repository.DisplaySymbol(line)).Should().Be("GONE");
    }

    // A company that lists again under its old ticker keeps the ended line apart, so the bare ticker names the new one.
    [Fact]
    public async Task OneCompanysTwoLinesOfOneTicker_AreToldApartByDate()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "BACK", Name: "Listed again", Cik: "4401");
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var ended = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = "BACK",
            MarketCountryCode = "US",
            Active = false,
            DelistedOn = new DateOnly(2009, 3, 2),
        };
        security.Listings.Add(ended);
        issuer.Securities.Add(security);
        await Seed(issuer);

        var (_, line, _) = await _repository.ResolveDatedUsLine("BACK@2009-03-02");

        line.Id.Should().Be(ended.Id);
        (await _repository.DisplaySymbol(line)).Should().Be("BACK@2009-03-02");
        (await _repository.DisplaySymbol(issuer.Presentation.Listing)).Should().Be("BACK");
    }

    // A warrant is not its company's stock, and a company history read takes the company's main line alone.
    [Fact]
    public async Task ResolveByTickerForHistory_ADatedSiblingLineStaysNotFound()
    {
        var company = Departed("GONE", "Gone Corp", "9", new DateOnly(2019, 4, 1));
        var warrant = UsEquityDirectory.GetOrAddListing(company, "GONE-WT");
        warrant.Active = false;
        warrant.DelistedOn = new DateOnly(2018, 2, 1);
        await Seed(company);

        var (stock, _, error) = await _repository.ResolveByTickerForHistory("GONE-WT@2018-02-01");

        stock.Should().BeNull();
        error.Should().Be("Stock 'GONE-WT@2018-02-01' not found.");
    }

    // The company trades on under another ticker, so its former one is told where it went, dated or bare.
    [Fact]
    public async Task DescribeRetiredUsTicker_DatedFormerTickerOfACompanyThatTrades_NamesTheTickerItTradesAs()
    {
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed Co", Cik: "4601");
        var former = UsEquityDirectory.GetOrAddListing(renamed, "OLDT");
        former.Active = false;
        former.DelistedOn = new DateOnly(2020, 6, 1);
        await Seed(renamed);

        (await _repository.DescribeRetiredUsTicker("OLDT@2020"))
            .Note.Should()
            .Be("US listing 'OLDT@2020-06-01' is now listed as 'NEWT' (Renamed Co).");
        (await _repository.DescribeRetiredUsTicker("OLDT"))
            .Note.Should()
            .Be("US listing 'OLDT' is now listed as 'NEWT' (Renamed Co).");
    }

    [Fact]
    public async Task DottedClassShare_ReadsTheStoredDashForm()
    {
        await Seed(
            Departed("OLD-B", "Class B", "4501", new DateOnly(2012, 7, 9)),
            EquityIssuerSeed.Create(Ticker: "OLD-B", Name: "Current owner", Cik: "4502")
        );

        var (stock, line, _) = await _repository.ResolveDatedUsLine("OLD.B@2012-07-09");

        stock!.Name.Should().Be("Class B");
        (await _repository.DisplaySymbol(line)).Should().Be("OLD-B@2012-07-09");
    }
}
