using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Mcp.Tools;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.FundOwnership;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>The tools, listings and rows the tests of a read by listing ID share. None of it needs a host.</summary>
public abstract class UsListingIdTestBase(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    protected EquityIssuerRepository Issuers() => new(DbContext);

    protected StockPriceTools Prices() =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>()
        );

    protected DividendTools Dividends() =>
        new(
            new CashDividendRepository(DbContext),
            Issuers(),
            ErrorManager,
            NullLogger<DividendTools>()
        );

    protected CongressTools Congress() =>
        new(
            new CongressionalTradeRepository(DbContext),
            new CongressMemberRepository(DbContext),
            new CongressionalAnnualDisclosureRepository(DbContext),
            new CongressMemberTermRepository(DbContext),
            Issuers(),
            ErrorManager,
            NullLogger<CongressTools>()
        );

    protected ShortDataTools ShortData() =>
        new(
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            Issuers(),
            null,
            new StockSplitRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            [],
            ErrorManager,
            NullLogger<ShortDataTools>()
        );

    protected OffExchangeVolumeTools OffExchangeVolumes() =>
        new(
            new OffExchangeVolumeRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<OffExchangeVolumeTools>()
        );

    protected FailToDeliverTools Fails() =>
        new(
            new FailToDeliverRepository(DbContext),
            Issuers(),
            new MemoryCache(new MemoryCacheOptions()),
            ErrorManager,
            NullLogger<FailToDeliverTools>()
        );

    protected InstitutionalHoldingsTools Institutions()
    {
        var holdings = new InstitutionalHoldingRepository(DbContext);
        return new(
            holdings,
            new InstitutionalHolderRepository(DbContext),
            Issuers(),
            new StockSplitRepository(DbContext),
            new StockCombinedQuarterService(holdings, new StockSplitRepository(DbContext)),
            ErrorManager,
            NullLogger<InstitutionalHoldingsTools>(),
            fundOwnershipReader: new FundOwnershipReader(
                new FundOwnershipRepository(DbContext),
                new StockSplitRepository(DbContext)
            )
        );
    }

    protected static string Opening(EquityListing ended) =>
        $"Listed again (BACK), delisted on 2009-03-02, listing ID {ended.Id}";

    // One company, one ticker, two lines: the first ended on 2009-03-02 and the second trades today.
    protected async Task<(
        EquityIssuer Issuer,
        EquityListing Ended,
        EquityListing Current
    )> SeedListedTwice()
    {
        var issuer = EquityIssuerSeed.Create(Ticker: "BACK", Name: "Listed again", Cik: "4401");
        issuer.Presentation.Listing.TradingCurrency = "USD";
        var ended = AddLine(issuer, "BACK", new DateOnly(2009, 3, 2));
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return (issuer, ended, issuer.Presentation.Listing);
    }

    protected EquityListing AddLine(EquityIssuer issuer, string ticker, DateOnly? delistedOn)
    {
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var line = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
            // A stored dividend must be in its listing's currency.
            TradingCurrency = "USD",
            Active = false,
            DelistedOn = delistedOn,
        };
        security.Listings.Add(line);
        issuer.Securities.Add(security);
        if (DbContext.Entry(issuer).State != EntityState.Detached)
            DbContext.Add(security);
        return line;
    }

    protected static StockSplit Split(EquityIssuer issuer, DateOnly effective, Guid? listingId) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = listingId,
            PriceSeriesTicker = "BACK",
            EffectiveDate = effective,
            Numerator = 2,
            Denominator = 1,
        };

    protected static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly reportDate,
        FilingType filingType = FilingType.Form13F
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            FilingType = filingType,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            Shares = 9_000,
            Value = 900_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = $"acc-{holder.Cik}-{reportDate:yyyyMMdd}-{filingType}",
        };

    protected static EquityDailyStockPrice Bar(EquityListing line, DateOnly day, decimal close) =>
        new()
        {
            EquityListingId = line.Id,
            Date = day,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = 1_000,
        };

    protected static CashDividend Dividend(
        EquityIssuer issuer,
        EquityListing line,
        DateOnly exDate,
        decimal amount
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = line.Id,
            Currency = "USD",
            ExDate = exDate,
            AmountPerShare = amount,
        };

    protected static CongressMember Member() =>
        new() { Name = "Jane Member", Position = CongressPosition.Senator };

    protected static CongressionalTrade Trade(
        CongressMember member,
        EquityIssuer issuer,
        DateOnly day,
        string asset
    ) =>
        new()
        {
            CongressMember = member,
            CongressMemberId = member.Id,
            EquityIssuerId = issuer.Id,
            FiledTicker = "BACK",
            TransactionDate = day,
            FilingDate = day.AddDays(30),
            TransactionType = CongressTransactionType.Purchase,
            OwnerType = "",
            AssetName = asset,
            AssetType = "ST",
            AmountFrom = 1_001,
            AmountTo = 15_000,
        };
}
