using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;

namespace Equibles.IntegrationTests.Finra;

/// <summary>The US listings, foreign over-the-counter lines and rows the rule about them reads.</summary>
internal static class OverTheCounterLineSeed
{
    private static int _next;

    /// <summary>The rule as a service registration, which every short-interest import resolves.</summary>
    public static (Type, object) Registration(EquiblesFinancialDbContext db) =>
        (typeof(OverTheCounterLineRule), Rule(db));

    public static OverTheCounterLineRule Rule(EquiblesFinancialDbContext db) =>
        new(
            new EquityListingRepository(db),
            new FailToDeliverCusipSpanRepository(db),
            new ShortInterestRepository(db)
        );

    public static Guid Us(EquiblesFinancialDbContext db, string ticker, bool active = true)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: $"{Next():D10}",
            Ticker: ticker,
            Name: ticker,
            Active: active
        );
        db.Add(issuer);
        return issuer.Presentation.Listing.Id;
    }

    // The company's home line keeps the presentation; the over-the-counter line is a second security.
    // Its identifier settles under its symbol through every date of these tests, unless the test
    // names the identifier and states the spans itself.
    public static Guid Line(
        EquiblesFinancialDbContext db,
        string ticker,
        EquityIdentityState state = EquityIdentityState.Verified,
        string cusip = null,
        bool active = true
    )
    {
        if (cusip == null)
        {
            cusip = $"{Next():D9}";
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            Settled(db, cusip, ticker, today.AddDays(-2000), today);
        }
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: $"H{Next()}",
            Name: $"{ticker} home company",
            MarketCountryCode: "CH",
            MarketIdentifierCode: "XSWX"
        );
        var security = new EquitySecurity
        {
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
            Isin = $"US{cusip}0",
        };
        var listing = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "QY",
            MarketIdentifierCode = "OTCM",
            Active = active,
            IdentityState = state,
            TradingCurrency = "USD",
            QuoteUnitMultiplier = 1m,
            IdentitySourceUrl = "https://venue.test/listing",
        };
        security.Listings.Add(listing);
        issuer.Securities.Add(security);
        db.Add(issuer);
        return listing.Id;
    }

    public static void Settled(
        EquiblesFinancialDbContext db,
        string cusip,
        string symbol,
        DateOnly first,
        DateOnly last
    ) =>
        db.Add(
            new FailToDeliverCusipSpan
            {
                Cusip = cusip,
                Symbol = TickerNormalizer.ArchiveSymbol(symbol),
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );

    public static void Row(
        EquiblesFinancialDbContext db,
        Guid listingId,
        string ticker,
        DateOnly date
    ) =>
        db.Add(
            new ShortInterest
            {
                EquityListingId = listingId,
                ListedTicker = ticker,
                SettlementDate = date,
                CurrentShortPosition = 1,
            }
        );

    private static int Next() => Interlocked.Increment(ref _next);
}
