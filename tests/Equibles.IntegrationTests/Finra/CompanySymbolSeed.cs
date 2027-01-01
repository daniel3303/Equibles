using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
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

/// <summary>A company under a ticker a closed company used before it. Every name and number is made up.</summary>
public static class CompanySymbolSeed
{
    public const string Ticker = "NEWC";
    public const string ActiveCusip = "900000109";
    public const string ClosedCusip = "100000108";
    public const string UnknownCusip = "500000502";

    public static ReusedCompanySymbolService Service(
        EquiblesFinancialDbContext db,
        bool acts,
        TimeProvider clock = null
    ) =>
        new(
            db,
            new EquityIssuerRepository(db),
            new BackfillStateRepository(db),
            new FinraImportPartitionRepository(db),
            new FinraListingCoverageRepository(db),
            new ShortInterestSettlementRepository(db),
            FundSymbolSeed.Deriver(db),
            clock ?? TimeProvider.System,
            Options.Create(new WorkerOptions { ReconcileReusedCompanySymbols = acts }),
            Substitute.For<ILogger<ReusedCompanySymbolService>>()
        );

    public static EquityListing ActiveCompany(EquiblesFinancialDbContext db)
    {
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000980001",
            Ticker: Ticker,
            Name: "Sample New Co",
            EntityType: "operating",
            Cusip: ActiveCusip
        );
        db.Add(company);
        return company.Presentation.Listing;
    }

    public static EquityListing ClosedCompany(
        EquiblesFinancialDbContext db,
        DateOnly delistedOn,
        string cusip = ClosedCusip,
        string cik = "0000980002"
    )
    {
        var company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: cik,
            Ticker: Ticker,
            Name: "Sample Closed Co " + cik,
            Active: false,
            DelistedOn: delistedOn,
            Cusip: cusip
        );
        db.Add(company);
        return company.Presentation.Listing;
    }

    public static void Settled(
        EquiblesFinancialDbContext db,
        string cusip,
        DateOnly first,
        DateOnly last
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

    public static void Row(
        EquiblesFinancialDbContext db,
        FundSymbolSeed.Table table,
        Guid listingId,
        DateOnly date,
        int figure = 5,
        string ticker = Ticker
    ) => FundSymbolSeed.Row(db, table, listingId, date, figure, ticker);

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

    /// <summary>Every column of every row of every table but the three this rule keeps its own findings in.</summary>
    public static async Task<Dictionary<string, string>> EveryOtherTable(
        EquiblesFinancialDbContext db
    )
    {
        var tables = await db
            .Database.SqlQuery<string>(
                $"""
                SELECT tablename::text AS "Value" FROM pg_tables
                WHERE schemaname = 'public'
                  AND tablename NOT IN ('EquityListingCompanySymbolStart',
                                        'EquityListingCompanySymbolRows', 'CompanySymbolCheck')
                ORDER BY tablename
                """
            )
            .ToListAsync();
        tables
            .Should()
            .Contain(["DailyShortVolume", "ShortInterest", "OffExchangeVolume", "FailToDeliver"]);
        var contents = new Dictionary<string, string>();
        foreach (var table in tables)
            contents[table] = await db
                .Database.SqlQueryRaw<string>(
                    $"SELECT coalesce(string_agg(t::text, E'\\n' ORDER BY t::text), '') AS \"Value\" FROM \"{table}\" AS t"
                )
                .SingleAsync();
        return contents;
    }

    /// <summary>
    /// Every row this rule stores with the transaction that last wrote it, so a row written again with the
    /// same values shows too.
    /// </summary>
    public static async Task<string> Findings(EquiblesFinancialDbContext db)
    {
        var findings = new List<string>();
        foreach (
            var table in new[]
            {
                "EquityListingCompanySymbolStart",
                "EquityListingCompanySymbolRows",
            }
        )
            findings.Add(
                await db
                    .Database.SqlQueryRaw<string>(
                        $"SELECT coalesce(string_agg(t.xmin::text || ' ' || t::text, E'\n' ORDER BY t::text), '') AS \"Value\" FROM \"{table}\" AS t"
                    )
                    .SingleAsync()
            );
        return string.Join("\n--\n", findings);
    }
}
