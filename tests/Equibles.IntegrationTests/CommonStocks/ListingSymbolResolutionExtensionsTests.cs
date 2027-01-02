using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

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

    // Callers write an over-the-counter receipt as a US ticker, so a bare ticker no US listing holds names it; a US listing of
    // the same ticker, or two US claims on it, keeps the ticker.
    [Fact]
    public async Task BareTicker_NoUsListingHolds_NamesTheOverTheCounterLine()
    {
        Venue("RHHBY", "OTCM", "QY", "Roche Holding AG");
        Venue("RYCEY", "OTCM", "QY", "Unverified line", EquityIdentityState.Legacy);
        Venue("DTEGY", "OTCM", "QY", "Receipt");
        Us("DTEGY", "Registrant");
        Venue("NTDOY", "OTCM", "QY", "Receipt");
        Us("NTDOY", "First US Claimant");
        Us("NTDOY", "Second US Claimant");
        await _dbContext.SaveChangesAsync();

        foreach (var symbol in new[] { "RHHBY", " rhhby ", "OTCM:RHHBY" })
        {
            var receipt = await _repository.ResolveListing(symbol);
            receipt.Stock.Name.Should().Be("Roche Holding AG");
            EquityListingSymbol.Display(receipt.Venue).Should().Be("OTCM:RHHBY");
            receipt.Error.Should().BeNull();
        }
        (await _repository.ResolveIssuerIncludingDelisted("RHHBY"))
            .Stock.Name.Should()
            .Be("Roche Holding AG");
        (await _repository.ResolveListing("RYCEY"))
            .Error.Should()
            .Be(CommonStockRepositoryExtensions.NotFound("RYCEY"));
        var registrant = await _repository.ResolveListing("DTEGY");
        registrant.Stock.Name.Should().Be("Registrant");
        registrant.Venue.Should().BeNull();
        var ambiguous = await _repository.ResolveListing("NTDOY");
        ambiguous.Stock.Should().BeNull();
        ambiguous.Error.Should().NotBe(CommonStockRepositoryExtensions.NotFound("NTDOY"));
        (
            await _repository.NameVenueSpellingsAfterUsMiss(
                "RHHBY",
                CommonStockRepositoryExtensions.NotFound("RHHBY")
            )
        )
            .Should()
            .Contain("over the counter in the US 'RHHBY' is listed as OTCM:RHHBY");
    }

    // No symbol reaches a line of a market whose prices are unproven, and no reply hints at one, even where the line is
    // stored verified; a market without a price provider (KONEX) answers as ever.
    [Fact]
    public async Task ResolveListing_OpensHoseAndKeepsAwaitingMarketsHidden()
    {
        Venue("AAA", "XIDX", "ID", "An Indonesian issuer");
        Venue("GONE", "XIDX", "ID", "Withdrawn line").Presentation.Listing.Active = false;
        Venue("064850", "XKON", "KR", "FnGuide");
        Venue("VNM", "XSTC", "VN", "Vietnam Dairy Products");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XIDX:AAA")).Stock.Should().BeNull();
        (await _repository.ResolveListing("XIDX:AAA")).Error.Should().NotContain("Indonesian");
        (await _repository.ResolveListingIncludingRetired("XIDX:GONE")).Stock.Should().BeNull();
        (await _repository.FindVenuesForBareTicker("AAA")).Venues.Should().BeEmpty();
        (await _repository.ResolveListing("XPAR:AAA")).Error.Should().NotContain("XIDX");
        (await _repository.ResolveListing("XKON:064850")).Stock.Name.Should().Be("FnGuide");
        (await _repository.ResolveListing("XSTC:VNM"))
            .Stock.Name.Should()
            .Be("Vietnam Dairy Products");
        (await _repository.ResolveListing("VNM.VN"))
            .Stock.Name.Should()
            .Be("Vietnam Dairy Products");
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
        otherMarket
            .Error.Should()
            .Be(
                "Listing 'XMIL:SAP' not found. 'SAP' is listed as XETR:SAP (SAP). Pass that spelling to read it."
            );
    }

    // A MIC:TICKER nobody holds on that exchange names where the bare ticker is listed, in the US and abroad;
    // a ticker listed nowhere keeps the generic advice.
    [Fact]
    public async Task WrongExchangeCode_NamesTheListingsTheTickerHasElsewhere()
    {
        Us("SHEL", "Shell plc ADR");
        Venue("SHEL", "XAMS", "NL", "Shell plc");
        Us("AAPL", "Apple Inc.");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XPAR:SHEL"))
            .Error.Should()
            .Be(
                "Listing 'XPAR:SHEL' not found. 'SHEL' is listed in the US as SHEL (Shell plc ADR), "
                    + "and outside the US as XAMS:SHEL (Shell plc). Pass that spelling to read it."
            );
        (await _repository.ResolveListing("XETR:aapl"))
            .Error.Should()
            .Be(
                "Listing 'XETR:aapl' not found. 'AAPL' is listed in the US as AAPL (Apple Inc.). Pass that spelling to read it."
            );
        (await _repository.ResolveListing("XPAR:ZZZZ"))
            .Error.Should()
            .StartWith("Listing 'XPAR:ZZZZ' not found. Use a bare ticker for a US listing");
    }

    // A numeric market pads its codes, so a bare 700 names Hong Kong's 00700 but never a padded code on a market
    // without that width; a verified alias names its listing once, under the listing's current ticker.
    [Fact]
    public async Task FindVenuesForBareTicker_PadsNumericCodesAndReadsVerifiedAliases()
    {
        Venue("00700", "XHKG", "HK", "Tencent Holdings");
        Venue("00700", "XPAR", "FR", "Padded elsewhere");
        Venue("00005", "XHKG", "HK", "HSBC Holdings");
        var renamed = Venue("NEWT", "XAMS", "NL", "Renamed NV");
        renamed.Presentation.Listing.TickerAliases.Add(
            new EquityListingTickerAlias
            {
                Ticker = "OLDT",
                Listing = renamed.Presentation.Listing,
                EvidenceSource = "test",
            }
        );
        var same = Venue("DUAL", "XAMS", "NL", "Dual NV");
        same.Presentation.Listing.TickerAliases.Add(
            new EquityListingTickerAlias
            {
                Ticker = "DUAL",
                Listing = same.Presentation.Listing,
                EvidenceSource = "test",
            }
        );
        await _dbContext.SaveChangesAsync();

        (await _repository.FindVenuesForBareTicker("700"))
            .Venues.Select(venue => venue.Symbol)
            .Should()
            .Equal("XHKG:00700");
        (await _repository.FindVenuesForBareTicker("5"))
            .Venues.Select(venue => venue.Symbol)
            .Should()
            .Equal("XHKG:00005");
        (await _repository.FindVenuesForBareTicker("oldt"))
            .Venues.Select(venue => venue.Symbol)
            .Should()
            .Equal("XAMS:NEWT");
        (await _repository.FindVenuesForBareTicker("DUAL"))
            .Venues.Select(venue => venue.Symbol)
            .Should()
            .Equal("XAMS:DUAL");
    }

    // A ticker a retired US listing carried is described by where its one former issuer went; two former issuers
    // still count as retired, and a ticker nothing retired carried describes nothing.
    [Fact]
    public async Task DescribeRetiredUsTicker_NamesTheRenameOrTheDelisting()
    {
        _dbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "FL",
                Name: "Foot Locker, Inc.",
                Cik: "0000850209",
                Active: false,
                DelistedOn: new DateOnly(2025, 9, 8)
            )
        );
        var meta = Us("META", "Meta Platforms, Inc.");
        meta.Presentation.Listing.Security.Listings.Add(
            new EquityListing
            {
                Security = meta.Presentation.Listing.Security,
                EquitySecurityId = meta.Presentation.Listing.Security.Id,
                Ticker = "FB",
                MarketCountryCode = "US",
                Active = false,
            }
        );
        foreach (var name in new[] { "First Old Co", "Second Old Co" })
            _dbContext.Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: "OLD",
                    Name: name,
                    Cik: Random.Shared.Next(1, 9_999_999).ToString(),
                    Active: false
                )
            );
        await _dbContext.SaveChangesAsync();

        (await _repository.DescribeRetiredUsTicker("fl"))
            .Should()
            .Be(
                new RetiredUsTickerInfo(
                    true,
                    "US listing 'fl' (Foot Locker, Inc.) was delisted on 2025-09-08."
                )
            );
        (await _repository.DescribeRetiredUsTicker("FB"))
            .Should()
            .Be(
                new RetiredUsTickerInfo(
                    true,
                    "US listing 'FB' is now listed as 'META' (Meta Platforms, Inc.)."
                )
            );
        (await _repository.DescribeRetiredUsTicker("OLD")).AnyRetired.Should().BeTrue();
        (await _repository.DescribeRetiredUsTicker("ZZZZ")).Should().Be(RetiredUsTickerInfo.None);
        (await _repository.DescribeRetiredUsTicker("XPAR:FL"))
            .Should()
            .Be(RetiredUsTickerInfo.None);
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
        (await _repository.ResolveListing("XPAR:DUP"))
            .Error.Should()
            .Be(
                "Listing 'XPAR:DUP' is ambiguous. Pass the MIC:TICKER spelling of the one you mean: "
                    + "ALXP:DUP (Growth duplicate); XMLI:DUP (Access duplicate)."
            );
        (await _repository.ResolveListing("ALXP:DUP")).Stock.Name.Should().Be("Growth duplicate");
    }

    // An unverified line's own spelling is refused, so it makes a symbol ambiguous but is never offered.
    [Fact]
    public async Task AmbiguousVenueSymbol_OffersOnlyVerifiedLines()
    {
        Venue("MIX", "ALXP", "FR", "Unverified line", EquityIdentityState.Legacy);
        Venue("MIX", "XMLI", "FR", "Verified line");
        Venue("RAW", "ALXP", "FR", "First unverified", EquityIdentityState.Legacy);
        Venue("RAW", "XMLI", "FR", "Second unverified", EquityIdentityState.Legacy);
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XPAR:MIX"))
            .Error.Should()
            .Be(
                "Listing 'XPAR:MIX' is ambiguous. Pass the MIC:TICKER spelling of the one you mean: "
                    + "XMLI:MIX (Verified line)."
            );
        (await _repository.ResolveListing("XPAR:RAW"))
            .Error.Should()
            .Be("Listing 'XPAR:RAW' is ambiguous.");
    }

    // Several lines can keep one former ticker; each is offered under the ticker it trades by now.
    [Fact]
    public async Task AmbiguousVenueAlias_MoreThanFiveLines_NamesTheFirstFiveInOrder()
    {
        foreach (var index in Enumerable.Range(1, 6).Reverse())
        {
            var listing = Venue(
                $"NOW{index}",
                "XAMS",
                "NL",
                $"Renamed {index}"
            ).Presentation.Listing;
            listing.TickerAliases.Add(
                new EquityListingTickerAlias
                {
                    Ticker = "OLDT",
                    Listing = listing,
                    EvidenceSource = "test",
                }
            );
        }
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XAMS:OLDT"))
            .Error.Should()
            .Be(
                "Listing 'XAMS:OLDT' is ambiguous. Pass the MIC:TICKER spelling of the one you mean: "
                    + "XAMS:NOW1 (Renamed 1); XAMS:NOW2 (Renamed 2); XAMS:NOW3 (Renamed 3); "
                    + "XAMS:NOW4 (Renamed 4); XAMS:NOW5 (Renamed 5), among others."
            );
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

    // Several Asian exchanges give companies the same four digits, so only the suffix tells their lines apart.
    [Theory]
    [InlineData("1155.KL", "Malayan Banking Berhad", "XKLS")]
    [InlineData("1155.kl", "Malayan Banking Berhad", "XKLS")]
    [InlineData("XKLS:1155", "Malayan Banking Berhad", "XKLS")]
    [InlineData("XKLS:1155.KL", "Malayan Banking Berhad", "XKLS")]
    [InlineData("1155.T", "Tokyo Company", "XTKS")]
    [InlineData("1155.HK", "Hong Kong Company", "XHKG")]
    [InlineData("1155.TW", "Taiwan Company", "XTAI")]
    public async Task SymbolSuffix_TellsKualaLumpurFromTheMarketsThatShareItsCounter(
        string symbol,
        string company,
        string mic
    )
    {
        Venue("1155", "XKLS", "MY", "Malayan Banking Berhad");
        Venue("1155", "XTKS", "JP", "Tokyo Company");
        Venue("01155", "XHKG", "HK", "Hong Kong Company");
        Venue("1155", "XTAI", "TW", "Taiwan Company");
        await _dbContext.SaveChangesAsync();

        var result = await _repository.ResolveListing(symbol);

        result.Stock.Name.Should().Be(company);
        result.Venue.MarketIdentifierCode.Should().Be(mic);
        (await _repository.ResolveListing("1155")).Stock.Should().BeNull();
        (await _repository.ResolveListing("9999.KL")).Error.Should().Contain("not found");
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

    // Common caller spellings (XETRA: alias, space-separated share class, duplicate exchange suffix)
    // resolve at the lookup layer while canonical EquityListingSymbol.TryParse stays strict.
    [Fact]
    public async Task CallerVenueSpellings_ResolveXetraAliasSpacedClassAndDuplicateSuffix()
    {
        Venue("SAP", "XETR", "DE", "SAP SE");
        Venue("CARL-B", "XCSE", "DK", "Carlsberg B");
        Venue("TOU", "XTSE", "CA", "Tourmaline Oil");
        Venue("AIR", "XPAR", "FR", "Airbus");
        await _dbContext.SaveChangesAsync();

        EquityListingSymbol.TryParse("XETRA:SAP", out _, out _).Should().BeFalse();
        EquityListingSymbol.TryParse("XCSE:CARL B", out _, out _).Should().BeFalse();

        (await _repository.ResolveListing("XETRA:SAP")).Stock.Name.Should().Be("SAP SE");
        (await _repository.ResolveListing("XETRA:SAP.DE")).Stock.Name.Should().Be("SAP SE");
        (await _repository.ResolveListing("XCSE:CARL B")).Stock.Name.Should().Be("Carlsberg B");
        (await _repository.ResolveListing("XTSE:TOU.TO")).Stock.Name.Should().Be("Tourmaline Oil");
        (await _repository.ResolveListing("XPAR:AIR.PA")).Stock.Name.Should().Be("Airbus");
        (await _repository.ResolveIssuerIncludingDelisted("XETRA:SAP"))
            .Stock.Name.Should()
            .Be("SAP SE");
        (await _repository.ResolveIssuerIncludingDelisted("XTSE:TOU.TO"))
            .Stock.Name.Should()
            .Be("Tourmaline Oil");
    }

    // A line its exchange directory withdrew: no longer active or directory-listed, its stored history kept.
    private EquityIssuer Withdrawn(string ticker, string mic, string country, string name)
    {
        var issuer = Venue(ticker, mic, country, name);
        issuer.Presentation.Listing.Active = false;
        issuer.Presentation.Listing.IsDirectoryListed = false;
        return issuer;
    }

    private async Task<string[]> ReadableRetired() =>
        [
            .. (await _repository.GetReadableRetiredVenueListings().ToListAsync()).Select(listing =>
                EquityListingSymbol.Display(listing)
            ),
        ];

    [Fact]
    public async Task WithdrawnLine_ResolvesOnlyThroughTheOptInResolution()
    {
        Withdrawn("ABCD", "XLON", "GB", "Withdrawn plc");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListing("XLON:ABCD")).Stock.Should().BeNull();
        var retired = await _repository.ResolveListingIncludingRetired(" xlon:abcd ");
        retired.Stock.Name.Should().Be("Withdrawn plc");
        retired.Venue.Active.Should().BeFalse();
        retired.Error.Should().BeNull();
        (await ReadableRetired()).Should().Equal("XLON:ABCD");
    }

    [Fact]
    public async Task ActiveLineOnTheSameCodeAndTicker_ShadowsTheWithdrawnLine()
    {
        Withdrawn("ABCD", "XLON", "GB", "Withdrawn plc");
        Venue("ABCD", "XLON", "GB", "Current holder plc");
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListingIncludingRetired("XLON:ABCD"))
            .Stock.Name.Should()
            .Be("Current holder plc");
        (await ReadableRetired()).Should().BeEmpty();
    }

    [Fact]
    public async Task ActiveAliasOnTheSameCode_ShadowsTheWithdrawnLine()
    {
        Withdrawn("ABCD", "XLON", "GB", "Withdrawn plc");
        var renamed = Venue("NEWC", "XLON", "GB", "Renamed plc");
        renamed.Presentation.Listing.TickerAliases.Add(
            new EquityListingTickerAlias
            {
                Ticker = "ABCD",
                Listing = renamed.Presentation.Listing,
                EvidenceSource = "test",
            }
        );
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListingIncludingRetired("XLON:ABCD"))
            .Stock.Name.Should()
            .Be("Renamed plc");
        (await ReadableRetired()).Should().BeEmpty();
    }

    [Fact]
    public async Task TwoWithdrawnLinesWithOneTickerOnOneCode_ResolveToNeither()
    {
        Withdrawn("ABCD", "XLON", "GB", "First withdrawn plc");
        Withdrawn("ABCD", "XLON", "GB", "Second withdrawn plc");
        await _dbContext.SaveChangesAsync();

        var result = await _repository.ResolveListingIncludingRetired("XLON:ABCD");
        result.Stock.Should().BeNull();
        result.Error.Should().Contain("not found");
        (await ReadableRetired()).Should().BeEmpty();
    }

    // A company still trading on another exchange is read there, never through a line it left.
    [Fact]
    public async Task IssuerStillListedElsewhere_KeepsItsWithdrawnLineUnreadable()
    {
        var issuer = Withdrawn("ABCD", "XLON", "GB", "Moved plc");
        var security = issuer.Securities[0];
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                EquitySecurityId = security.Id,
                Ticker = "ABCD",
                MarketCountryCode = "DE",
                MarketIdentifierCode = "XETR",
                IdentityState = EquityIdentityState.Verified,
                TradingCurrency = "EUR",
            }
        );
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListingIncludingRetired("XLON:ABCD")).Stock.Should().BeNull();
        (await ReadableRetired()).Should().BeEmpty();
    }

    [Fact]
    public async Task WithdrawnExchangeTradedProductOrUsLine_StaysUnreadable()
    {
        var fund = Withdrawn("ABCF", "XLON", "GB", "Withdrawn fund");
        fund.Presentation.Listing.Security.SecurityType = EquitySecurityKind.ExchangeTradedFund;
        var note = Withdrawn("ABCN", "XLON", "GB", "Withdrawn note");
        note.Presentation.Listing.Security.SecurityType = EquitySecurityKind.ExchangeTradedNote;
        // The seed builds a US line through the US directory, so the venue code and verification are set here.
        var us = Withdrawn("ABCU", "XNAS", "US", "Withdrawn US line").Presentation.Listing;
        us.MarketIdentifierCode = "XNAS";
        us.IdentityState = EquityIdentityState.Verified;
        await _dbContext.SaveChangesAsync();

        (await _repository.ResolveListingIncludingRetired("XLON:ABCF")).Stock.Should().BeNull();
        (await _repository.ResolveListingIncludingRetired("XLON:ABCN")).Stock.Should().BeNull();
        (await _repository.ResolveListingIncludingRetired("XNAS:ABCU")).Stock.Should().BeNull();
        (await ReadableRetired()).Should().BeEmpty();
    }

    // Milan stores its lines under segment codes; a caller typing the operating code reaches a withdrawn one too.
    [Fact]
    public async Task SiblingCodeFallback_ReachesAWithdrawnLineUnderAnotherRegularCode()
    {
        Withdrawn("ABCD", "MTAA", "IT", "Withdrawn SpA");
        await _dbContext.SaveChangesAsync();

        EquityListingSymbol
            .Display((await _repository.ResolveListingIncludingRetired("XMIL:ABCD")).Venue)
            .Should()
            .Be("MTAA:ABCD");
    }

    [Fact]
    public async Task BareTicker_NeverReachesAWithdrawnLine()
    {
        Withdrawn("ABCD", "XLON", "GB", "Withdrawn plc");
        await _dbContext.SaveChangesAsync();

        var bare = await _repository.ResolveListingIncludingRetired("ABCD");
        bare.Stock.Should().BeNull();
        bare.Venue.Should().BeNull();
        (await _repository.ResolveListingIncludingRetired("ABCD.L")).Stock.Should().BeNull();
    }

    // A line a new ISIN replaced under another symbol, with the line of the same company that trades on.
    private EquityListing Replaced(
        string ticker,
        string successor,
        string mic,
        string country,
        string name
    )
    {
        var issuer = Venue(successor, mic, country, name);
        var now = issuer.Presentation.Listing;
        now.Security.Isin = Guid.NewGuid().ToString("N")[..12];
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                EquitySecurityId = security.Id,
                Ticker = ticker,
                MarketCountryCode = country,
                MarketIdentifierCode = mic,
                IdentityState = EquityIdentityState.Verified,
                Active = false,
            }
        );
        issuer.Securities.Add(security);
        _dbContext.Add(
            new EquityListingSuccession
            {
                MarketIdentifierCode = mic,
                ReplacedIsin = Guid.NewGuid().ToString("N")[..12],
                Ticker = ticker,
                Listing = now,
                EquityListingId = now.Id,
                SuccessorIsin = now.Security.Isin,
                EquityIssuerId = issuer.Id,
                Evidence = EquityListingSuccessionEvidence.ExchangeNotice,
                EvidenceSource = "test",
                EffectiveOn = new DateOnly(2026, 9, 17),
            }
        );
        return now;
    }

    private async Task<string> Successor(string symbol) =>
        (await _repository.FindReplacedListing(symbol))?.Successor;

    // Only a caller that asks for the replacement by name learns of it; every resolver keeps answering "not found".
    [Fact]
    public async Task ReplacedSymbol_NamesTheLineThatTradesOnToACallerThatAsksForIt()
    {
        Replaced("OLDS", "NEWS", "XETR", "DE", "Renumbered AG");
        Replaced("OLDM", "NEWM", "MTAA", "IT", "Renumbered SpA");
        await _dbContext.SaveChangesAsync();

        foreach (var symbol in new[] { "XETR:OLDS", "XETRA:olds", "OLDS.DE" })
        {
            (await _repository.FindReplacedListing(symbol))
                .Should()
                .Be(
                    new ReplacedListing(
                        symbol.ToUpperInvariant(),
                        "XETR:NEWS",
                        new DateOnly(2026, 9, 17)
                    )
                );
            (await _repository.ResolveListing(symbol)).Stock.Should().BeNull(symbol);
            (await _repository.ResolveListingIncludingRetired(symbol)).Stock.Should().BeNull();
        }
        (await Successor("XMIL:OLDM")).Should().Be("MTAA:NEWM");
        (await _repository.FindVenuesForBareTicker("OLDS")).Venues.Should().BeEmpty();
        foreach (var symbol in new[] { "OLDS", "XPAR:OLDS", "XETR:NEWS", "NEWS.DE", "", null })
            (await Successor(symbol)).Should().BeNull(symbol);
    }

    [Fact]
    public async Task ReplacedSymbolSomethingElseHasOrHad_NamesNothing()
    {
        Replaced("LIVE", "NEW1", "XETR", "DE", "Renumbered one");
        Venue("LIVE", "XETR", "DE", "Current holder");
        Replaced("HELD", "NEW2", "XETR", "DE", "Renumbered two");
        Venue("HELD", "XETR", "DE", "Unverified holder", EquityIdentityState.Legacy);
        Replaced("NAMED", "NEW3", "XETR", "DE", "Renumbered three");
        var renamed = Venue("NOW", "XETR", "DE", "Renamed holder").Presentation.Listing;
        renamed.TickerAliases.Add(
            new EquityListingTickerAlias
            {
                Ticker = "NAMED",
                Listing = renamed,
                EvidenceSource = "test",
            }
        );
        Replaced("SEG", "NEW4", "MTAA", "IT", "Renumbered four");
        Venue("SEG", "BGEM", "IT", "Holder on a sibling board");
        Replaced("GONE", "NEW5", "XETR", "DE", "Renumbered five");
        Venue("GONE", "XETR", "DE", "Withdrawn holder").Presentation.Listing.Active = false;
        Replaced("TWICE", "NEW6", "XETR", "DE", "Renumbered six");
        Replaced("TWICE", "NEW7", "XETR", "DE", "Renumbered seven");
        Replaced("US", "NEW8", "XETR", "DE", "Renumbered eight");
        Us("US.DE", "Holder of the dotted US ticker");
        await _dbContext.SaveChangesAsync();

        foreach (var ticker in new[] { "LIVE", "HELD", "NAMED", "GONE", "TWICE" })
        {
            (await Successor($"XETR:{ticker}")).Should().BeNull(ticker);
            (await Successor($"{ticker}.DE")).Should().BeNull(ticker);
        }
        (await Successor("MTAA:SEG")).Should().BeNull();
        (await Successor("US.DE")).Should().BeNull();
        (await Successor("XETR:US")).Should().Be("XETR:NEW8");
        (await _repository.ResolveListing("XETR:LIVE")).Stock.Name.Should().Be("Current holder");
    }

    [Fact]
    public async Task ASuccessorThatNoLongerTradesOrIsUnverifiedOrASecondLine_NamesNothing()
    {
        Replaced("OLD1", "NEW1", "XETR", "DE", "Ended since").Active = false;
        Replaced("OLD2", "NEW2", "XETR", "DE", "Unverified since").IdentityState =
            EquityIdentityState.Legacy;
        Replaced("OLD3", "NEW3", "XETR", "DE", "A second line since").IsSecondLine = true;
        await _dbContext.SaveChangesAsync();

        (await Successor("XETR:OLD1")).Should().BeNull();
        (await Successor("XETR:OLD2")).Should().BeNull();
        (await Successor("XETR:OLD3")).Should().BeNull();
    }
}
