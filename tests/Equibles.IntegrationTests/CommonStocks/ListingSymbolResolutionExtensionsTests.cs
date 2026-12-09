using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;

namespace Equibles.IntegrationTests.CommonStocks;

// Contract: a bare ticker keeps its US meaning, MIC:TICKER names one verified venue listing, and a
// provider suffix is read only after the US lookup misses. US-only readers answer a venue symbol
// with the US-only notice rather than "not found".
public class ListingSymbolResolutionExtensionsTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _repository;

    public ListingSymbolResolutionExtensionsTests()
    {
        _dbContext = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _repository = new EquityIssuerRepository(_dbContext);
    }

    public void Dispose() => _dbContext.Dispose();

    private EquityIssuer Venue(
        string ticker,
        string mic,
        string country,
        string name,
        EquityIdentityState state = EquityIdentityState.Verified
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: state,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        _dbContext.Add(issuer);
        return issuer;
    }

    private EquityIssuer Us(string ticker, string name)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: Random.Shared.Next(1, 9_999_999).ToString()
        );
        _dbContext.Add(issuer);
        return issuer;
    }

    [Fact]
    public async Task BareTickerStaysUs_VenueSymbolReachesTheVenue()
    {
        Us("AIR", "AAR Corp");
        Venue("AIR", "XPAR", "FR", "Airbus");
        await _dbContext.SaveChangesAsync();

        var us = await _repository.ResolveListing("AIR");
        us.Stock.Name.Should().Be("AAR Corp");
        us.Venue.Should().BeNull();

        var paris = await _repository.ResolveListing(" xpar:air ");
        paris.Stock.Name.Should().Be("Airbus");
        EquityListingSymbol.Display(paris.Venue).Should().Be("XPAR:AIR");
        paris.Error.Should().BeNull();
    }

    // A short ticker abroad can be two companies, so each spelling carries its issuer; an unverified or after-hours
    // line is never named, and any reply other than a plain US miss passes through.
    [Fact]
    public async Task NameVenueSpellingsAfterUsMiss_NamesEachVerifiedLineWithItsCompany()
    {
        Venue("BCP", "XLIS", "PT", "Banco Comercial Portugues");
        Venue("BCP", "XBOM", "IN", "B.C. Power Controls");
        Venue("BCP", "XAMS", "NL", "Unverified line", EquityIdentityState.Legacy);
        Venue("UCG", "MTAH", "IT", "UniCredit after hours");
        await _dbContext.SaveChangesAsync();

        (
            await _repository.NameVenueSpellingsAfterUsMiss(
                "bcp",
                CommonStockRepositoryExtensions.NotFound("bcp")
            )
        )
            .Should()
            .Be(
                "Stock 'bcp' not found. A bare ticker reads US listings; outside the US 'bcp' is listed as "
                    + "XBOM:BCP (B.C. Power Controls), XLIS:BCP (Banco Comercial Portugues). "
                    + "Pass the MIC:TICKER spelling of the one you mean."
            );
        (
            await _repository.NameVenueSpellingsAfterUsMiss(
                "BCP",
                "Listed security 'BCP' is ambiguous."
            )
        )
            .Should()
            .Be("Listed security 'BCP' is ambiguous.");
        (await _repository.FindVenuesForBareTicker("UCG")).Venues.Should().BeEmpty();
        (await _repository.FindVenuesForBareTicker("XLIS:BCP")).Venues.Should().BeEmpty();
        (
            await _repository.FindVenuesForBareTicker(
                "BCP",
                listing => Task.FromResult(listing.MarketIdentifierCode == "XLIS")
            )
        )
            .Venues.Select(venue => venue.Symbol)
            .Should()
            .Equal("XLIS:BCP");
    }

    // Milan stores its lines under segment codes, and an after-hours line repeats the share's ticker.
    [Fact]
    public async Task OperatingOrSiblingCode_ReachesTheMarketsRegularLine()
    {
        Venue("UCG", "MTAA", "IT", "UniCredit");
        Venue("UCG", "MTAH", "IT", "UniCredit after hours");
        Venue("ALCLS", "ALXP", "FR", "Cellectis Growth");
        Venue("SAP", "XETR", "DE", "SAP");
        Venue("CW8", "ETFP", "IT", "Amundi MSCI World Swap UCITS ETF");
        await _dbContext.SaveChangesAsync();

        var milan = await _repository.ResolveListing("XMIL:UCG");
        milan.Stock.Name.Should().Be("UniCredit");
        EquityListingSymbol.Display(milan.Venue).Should().Be("MTAA:UCG");
        // Milan's funds trade on its ETFplus segment, which the operating code reaches like any regular line.
        EquityListingSymbol
            .Display((await _repository.ResolveListing("XMIL:CW8")).Venue)
            .Should()
            .Be("ETFP:CW8");

        (await _repository.ResolveListing("XPAR:ALCLS")).Stock.Name.Should().Be("Cellectis Growth");
        (await _repository.ResolveListing("MTAH:UCG"))
            .Stock.Name.Should()
            .Be("UniCredit after hours");

        var otherMarket = await _repository.ResolveListing("XMIL:SAP");
        otherMarket.Stock.Should().BeNull();
        otherMarket.Error.Should().StartWith("Listing 'XMIL:SAP' not found.");
    }

    // A sibling segment answers only for a ticker nobody claims on the typed code.
    [Fact]
    public async Task RefusedClaimOrExtendedSessionCode_NeverFallsThroughToASibling()
    {
        Venue("TAKEN", "XPAR", "FR", "Unverified Paris line", EquityIdentityState.Legacy);
        Venue("TAKEN", "ALXP", "FR", "Growth line");
        Venue("ENI", "MTAA", "IT", "Eni");
        Venue("DUP", "ALXP", "FR", "Growth duplicate");
        Venue("DUP", "XMLI", "FR", "Access duplicate");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XPAR:TAKEN")).Stock.Should().BeNull();
        (await _repository.ResolveListing("MTAH:ENI")).Stock.Should().BeNull();
        (await _repository.ResolveListing("XPAR:DUP")).Error.Should().Contain("ambiguous");
    }

    [Fact]
    public async Task ProviderSuffix_ResolvesTheMarketOnlyAfterTheUsLookupMisses()
    {
        Venue("MC", "XPAR", "FR", "LVMH");
        Us("ABC-L", "US Class L");
        Venue("ABC", "XLON", "GB", "London ABC");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("MC.PA")).Stock.Name.Should().Be("LVMH");

        var usWins = await _repository.ResolveListing("ABC.L");
        usWins.Stock.Name.Should().Be("US Class L");
        usWins.Venue.Should().BeNull();
    }

    // B3's ".SA" reaches its venue listings like any other market's suffix.
    [Fact]
    public async Task SymbolSuffix_ReachesB3VenueListings()
    {
        Venue("PETR4", "BVMF", "BR", "Petrobras");
        await _dbContext.SaveChangesAsync();

        var result = await _repository.ResolveListing("petr4.sa");

        result.Stock.Name.Should().Be("Petrobras");
        result.Venue.MarketIdentifierCode.Should().Be("BVMF");
        (await _repository.ResolveListing("VALE3.SA")).Error.Should().Contain("not found");
    }

    // NSE spells a few companies with an ampersand; the venue symbol and the market suffix reach it.
    [Fact]
    public async Task AmpersandSpelling_ReachesTheStoredVenueTicker()
    {
        Venue("M&M", "XNSE", "IN", "Mahindra & Mahindra Limited");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XNSE:m&m"))
            .Stock.Name.Should()
            .Be("Mahindra & Mahindra Limited");
        (await _repository.ResolveListing("M&M.NS"))
            .Stock.Name.Should()
            .Be("Mahindra & Mahindra Limited");
    }

    [Fact]
    public async Task NumericAndSeparatorSpellings_ReachTheStoredVenueTicker()
    {
        Venue("00005", "XHKG", "HK", "HSBC Holdings");
        Venue("BT-A", "XLON", "GB", "BT Group");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XHKG:5")).Stock.Name.Should().Be("HSBC Holdings");
        (await _repository.ResolveListing("0005.HK")).Stock.Name.Should().Be("HSBC Holdings");
        (await _repository.ResolveListing("XLON:BT.A")).Stock.Name.Should().Be("BT Group");
    }

    [Fact]
    public async Task UnverifiedOrDuplicatedVenueClaims_FailClosed()
    {
        Venue("OLD", "XPAR", "FR", "Legacy", EquityIdentityState.Legacy);
        Venue("TWO", "XAMS", "NL", "First");
        Venue("TWO", "XAMS", "NL", "Second");
        await _dbContext.SaveChangesAsync();

        var legacy = await _repository.ResolveListing("XPAR:OLD");
        legacy.Stock.Should().BeNull();
        legacy.Error.Should().Contain("not found");

        var duplicate = await _repository.ResolveListing("XAMS:TWO");
        duplicate.Stock.Should().BeNull();
        duplicate.Error.Should().Contain("ambiguous");
    }

    [Fact]
    public async Task UsOnlyReaders_AnswerAVenueSymbolWithTheUsOnlyNotice()
    {
        Venue("AIR", "XPAR", "FR", "Airbus");
        await _dbContext.SaveChangesAsync();

        var (stock, error) = await _repository.ResolveByTicker("XPAR:AIR");
        stock.Should().BeNull();
        error.Should().Be(EquityListingSymbol.UsOnlyNotice("XPAR:AIR"));

        (await _repository.ResolveByTickerIncludingDelisted("XPAR:AIR"))
            .Error.Should()
            .Be(EquityListingSymbol.UsOnlyNotice("XPAR:AIR"));
    }

    [Fact]
    public async Task IssuerReaders_AcceptAVenueSymbol()
    {
        Venue("SAP", "XETR", "DE", "SAP SE");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveIssuerIncludingDelisted("XETR:SAP"))
            .Stock.Name.Should()
            .Be("SAP SE");
        (await _repository.ResolveIssuerIncludingDelisted("SAP.DE"))
            .Stock.Name.Should()
            .Be("SAP SE");
        (await _repository.ResolveIssuerIncludingDelisted("SAP")).Stock.Should().BeNull();
    }

    [Fact]
    public async Task VerifiedAlias_ResolvesButAnInactiveListingDoesNot()
    {
        var renamed = Venue("NEWT", "XAMS", "NL", "Renamed NV");
        renamed.Presentation.Listing.TickerAliases.Add(
            new EquityListingTickerAlias
            {
                Ticker = "OLDT",
                Listing = renamed.Presentation.Listing,
                EvidenceSource = "test",
            }
        );
        var retired = Venue("GONE", "XAMS", "NL", "Retired NV");
        retired.Presentation.Listing.Active = false;
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XAMS:OLDT")).Stock.Name.Should().Be("Renamed NV");
        (await _repository.ResolveListing("XAMS:GONE")).Stock.Should().BeNull();
    }

    // A US claim that fails closed stays an error; the provider suffix is read only on a plain miss.
    [Fact]
    public async Task AmbiguousUsTicker_NeverFallsThroughToTheSuffix()
    {
        Us("MC-PA", "First US Claimant");
        Us("MC-PA", "Second US Claimant");
        Venue("MC", "XPAR", "FR", "LVMH");
        await _dbContext.SaveChangesAsync();

        var result = await _repository.ResolveListing("MC.PA");

        result.Stock.Should().BeNull();
        result.Error.Should().Contain("ambiguous");
    }
}
