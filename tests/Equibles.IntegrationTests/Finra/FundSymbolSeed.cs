using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

/// <summary>A fund under a ticker another company used first, and the rows both are filed.</summary>
public static class FundSymbolSeed
{
    public const string Ticker = "FNDX";
    public const string EarlierCusip = "123456109";

    public enum Table
    {
        DailyShortVolume,
        ShortInterest,
        OffExchangeVolume,
        FailToDeliver,
    }

    public static ReusedFundSymbolService Service(
        EquiblesFinancialDbContext db,
        bool acts = true,
        ILogger<ReusedFundSymbolService> logger = null
    ) =>
        new(
            db,
            new EquityIssuerRepository(db),
            new BackfillStateRepository(db),
            new FinraImportPartitionRepository(db),
            new FinraListingCoverageRepository(db),
            new ShortInterestSettlementRepository(db),
            Deriver(db),
            TimeProvider.System,
            Options.Create(new WorkerOptions { ReconcileReusedFundSymbols = acts }),
            logger ?? Substitute.For<ILogger<ReusedFundSymbolService>>()
        );

    public static ListingSymbolStartDeriver Deriver(EquiblesFinancialDbContext db) =>
        new(
            new EquityListingRepository(db),
            new EquityIssuerTickerEvidenceRepository(db),
            new DailyShortVolumeRepository(db)
        );

    public static ListingSymbolStartService SymbolStarts(
        EquiblesFinancialDbContext db,
        bool acts = true,
        bool companiesAct = false
    ) =>
        new(
            Deriver(db),
            new EquityListingSymbolStartRepository(db),
            new DailyShortVolumeRepository(db),
            new ShortInterestRepository(db),
            new OffExchangeVolumeRepository(db),
            new FinraImportPartitionRepository(db),
            new FinraListingCoverageRepository(db),
            Service(db, acts),
            CompanySymbolSeed.Service(db, companiesAct),
            TimeProvider.System,
            Substitute.For<ILogger<ListingSymbolStartService>>()
        );

    public static EquityListing Fund(EquiblesFinancialDbContext db, DateOnly firstTradedOn)
    {
        var fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970001",
            Ticker: Ticker,
            Name: "Sample Fund Trust",
            EntityType: "investment",
            ReferenceTickers: [Ticker],
            PriceHistoryBackfilledTickers: [Ticker]
        );
        db.Add(fund);
        Price(db, fund.Presentation.Listing.Id, firstTradedOn);
        return fund.Presentation.Listing;
    }

    public static EquityListing EarlierCompany(EquiblesFinancialDbContext db)
    {
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970002",
            Ticker: Ticker,
            Name: "Sample Earlier Co",
            Active: false,
            DelistedOn: new DateOnly(2020, 6, 30),
            Cusip: EarlierCusip
        );
        db.Add(company);
        return company.Presentation.Listing;
    }

    public static void Price(EquiblesFinancialDbContext db, Guid listingId, DateOnly date) =>
        db.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = listingId,
                SourceTicker = Ticker,
                Date = date,
                Open = 10,
                High = 10,
                Low = 10,
                Close = 10,
                AdjustedClose = 10,
                Volume = 100,
            }
        );

    public static void Settled(
        EquiblesFinancialDbContext db,
        DateOnly first,
        DateOnly last,
        string cusip = EarlierCusip
    ) =>
        db.Add(
            new FailToDeliverCusipSpan
            {
                Cusip = cusip,
                Symbol = Ticker,
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );

    /// <summary>The sweep that dates every pair of the archive has read all published files.</summary>
    public static void ArchiveRead(EquiblesFinancialDbContext db) =>
        db.Add(
            new BackfillState
            {
                Name = FailsArchive.SettlementSweepCursorName,
                Floor = FailsArchive.FrontierOf(
                    FailsArchive
                        .GetFileNames(FailsArchive.OldestFileDate)
                        .Last(file => !FailsArchive.IsRecentFile(file))
                ),
            }
        );

    public static void Row(
        EquiblesFinancialDbContext db,
        Table table,
        Guid listingId,
        DateOnly date,
        int figure = 5,
        string ticker = Ticker
    ) =>
        db.Add(
            table switch
            {
                Table.DailyShortVolume => new DailyShortVolume
                {
                    EquityListingId = listingId,
                    ListedTicker = ticker,
                    Date = date,
                    ShortVolume = figure,
                    TotalVolume = 100,
                },
                Table.ShortInterest => new ShortInterest
                {
                    EquityListingId = listingId,
                    ListedTicker = ticker,
                    SettlementDate = date,
                    CurrentShortPosition = figure,
                },
                Table.OffExchangeVolume => new OffExchangeVolume
                {
                    EquityListingId = listingId,
                    ListedTicker = ticker,
                    WeekStartDate = date,
                    AtsVolume = figure,
                },
                _ => (object)
                    new FailToDeliver
                    {
                        EquityListingId = listingId,
                        ListedTicker = ticker,
                        SettlementDate = date,
                        Quantity = figure,
                        Price = 1,
                    },
            }
        );

    public static async Task<List<(Guid Listing, string Ticker, DateOnly Date, long Figure)>> Rows(
        EquiblesFinancialDbContext db,
        Table table
    ) =>
        table switch
        {
            Table.DailyShortVolume => (
                await db.Set<DailyShortVolume>().AsNoTracking().ToListAsync()
            )
                .Select(row =>
                    (row.EquityListingId, row.ListedTicker, row.Date, (long)row.ShortVolume)
                )
                .ToList(),
            Table.ShortInterest => (await db.Set<ShortInterest>().AsNoTracking().ToListAsync())
                .Select(row =>
                    (
                        row.EquityListingId,
                        row.ListedTicker,
                        row.SettlementDate,
                        row.CurrentShortPosition
                    )
                )
                .ToList(),
            Table.OffExchangeVolume => (
                await db.Set<OffExchangeVolume>().AsNoTracking().ToListAsync()
            )
                .Select(row =>
                    (row.EquityListingId, row.ListedTicker, row.WeekStartDate, row.AtsVolume)
                )
                .ToList(),
            _ => (await db.Set<FailToDeliver>().AsNoTracking().ToListAsync())
                .Select(row =>
                    (row.EquityListingId, row.ListedTicker, row.SettlementDate, row.Quantity)
                )
                .ToList(),
        };

    /// <summary>Every column of every row outside the new table a pass could touch.</summary>
    public static async Task<string> Fingerprint(EquiblesFinancialDbContext db)
    {
        var tables = new[]
        {
            "DailyShortVolume",
            "ShortInterest",
            "OffExchangeVolume",
            "FailToDeliver",
            "FinraImportPartition",
            "BackfillState",
            "EquityListingSymbolStart",
        };
        var states = new List<string>();
        foreach (var table in tables)
            states.Add(
                await db
                    .Database.SqlQueryRaw<string>(
                        $"SELECT coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '') AS \"Value\" FROM \"{table}\" AS t"
                    )
                    .SingleAsync()
            );
        return string.Join("\n--\n", states);
    }
}
