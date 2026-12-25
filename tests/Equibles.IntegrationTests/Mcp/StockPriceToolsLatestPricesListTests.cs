using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Contract: GetLatestClosingPrices reads the companies, newest bars and trailing years of a whole list together, and
/// each ticker still gets the row and the note it gets when it is asked alone.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsLatestPricesListTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Newest = new(2026, 12, 18);
    private static readonly DateOnly Before = new(2026, 12, 17);
    private static readonly DateOnly YearAgo = new(2025, 12, 18);

    private StockPriceTools Sut(
        EquiblesFinancialDbContext context = null,
        DailyBarHold hold = null,
        IRetiredTickerSource retired = null
    ) =>
        new(
            new EquityDailyStockPriceRepository(context ?? DbContext),
            new EquityIssuerRepository(context ?? DbContext),
            new StockSplitRepository(context ?? DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)],
            retiredTickers: retired
        );

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    private EquityIssuer Company(string ticker, params string[] secondary)
    {
        var company = EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Inc",
            Cik: ticker.PadLeft(10, '0'),
            SecondaryTickers: [.. secondary]
        );
        DbContext.Add(company);
        return company;
    }

    private EquityIssuer Venue(string ticker, string mic, string country, string currency)
    {
        var company = EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} abroad",
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: currency,
            QuoteUnitMultiplier: 1m
        );
        company.Presentation.Listing.IdentitySourceUrl = "https://example.test/directory";
        DbContext.Add(company);
        return company;
    }

    private void Bars(EquityListing listing, params (DateOnly Date, decimal Close)[] bars) =>
        DbContext.AddRange(bars.Select(bar => Bar(listing, bar.Date, bar.Close)));

    private static EquityDailyStockPrice Bar(
        EquityListing listing,
        DateOnly date,
        decimal close,
        long volume = 1_000_000
    ) =>
        new()
        {
            Listing = listing,
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = volume,
        };

    private static EquityListing Line(EquityIssuer company, string ticker) =>
        company
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == ticker);

    private void Split(EquityIssuer company, bool restated) =>
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = company.Id,
                EquityListingId = company.Presentation.Listing.Id,
                PriceSeriesTicker = company.Presentation.Listing.Ticker,
                EffectiveDate = new DateOnly(2026, 6, 15),
                Numerator = 1m,
                Denominator = 5m,
                Source = StockSplitSource.ChartFeed,
                PriceAdjustmentAppliedTime = restated
                    ? new DateTime(2026, 8, 6, 0, 0, 0, DateTimeKind.Utc)
                    : null,
            }
        );

    private static List<string> Rows(string answer) =>
        answer
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("| ") && !line.StartsWith("| Ticker |"))
            .ToList();

    [Fact]
    public async Task GetLatestClosingPrices_MixedList_GivesEachTickerTheRowItGetsAlone()
    {
        // The 2025-12-17 close is a day before its own year, and inside the year of the stock that stopped trading;
        // a close of zero is no price, so it is never the low.
        Bars(
            Company("PLAN").Presentation.Listing,
            (new DateOnly(2025, 12, 17), 900m),
            (YearAgo, 90m),
            (new DateOnly(2026, 2, 2), 0m),
            (new DateOnly(2026, 3, 2), 140m),
            (Before, 100m),
            (Newest, 101m)
        );
        var classes = Company("SHR-B", "SHR-A");
        Bars(Line(classes, "SHR-B"), (YearAgo, 28m), (Before, 30m), (Newest, 31m));
        Bars(Line(classes, "SHR-A"), (YearAgo, 42000m), (Before, 45000m), (Newest, 45100m));
        // Stopped trading: its year ends on its own last session, so the 2023 close is outside it.
        Bars(
            Company("OLDY").Presentation.Listing,
            (new DateOnly(2023, 5, 1), 900m),
            (new DateOnly(2024, 3, 5), 25m),
            (new DateOnly(2024, 6, 3), 40m),
            (new DateOnly(2024, 9, 3), 15m),
            (new DateOnly(2025, 3, 3), 19m),
            (new DateOnly(2025, 3, 4), 20m)
        );
        Bars(
            Company("TIES").Presentation.Listing,
            (YearAgo, 30m),
            (new DateOnly(2026, 4, 1), 55m),
            (new DateOnly(2026, 5, 1), 55m),
            (new DateOnly(2026, 7, 1), 20m),
            (new DateOnly(2026, 8, 3), 20m),
            (Before, 29m),
            (Newest, 30m)
        );
        foreach (var (ticker, restated) in new[] { ("SPLT", false), ("CERT", true) })
        {
            var company = Company(ticker);
            Split(company, restated);
            Bars(
                company.Presentation.Listing,
                (YearAgo, 70m),
                (new DateOnly(2026, 7, 1), 60m),
                (Before, 50m),
                (Newest, 52m)
            );
        }
        var paris = Venue("AIRV", "XPAR", "FR", "EUR").Presentation.Listing;
        Bars(paris, (YearAgo, 150m), (new DateOnly(2026, 12, 16), 200m), (Newest, 202m));
        DbContext.Add(Bar(paris, Before, 210m, volume: 0));
        Bars(
            Venue("LNDN", "XLON", "GB", "GBP").Presentation.Listing,
            (YearAgo, 9m),
            (Before, 10m),
            (Newest, 11m)
        );
        var gone = Company("GONE").Presentation.Listing;
        gone.Active = false;
        gone.DelistedOn = new DateOnly(2025, 6, 30);
        var renamed = Company("NEWT");
        Bars(renamed.Presentation.Listing, (YearAgo, 7m), (Before, 8m), (Newest, 9m));
        Company("NODT");
        var halted = Company("HALT").Presentation.Listing;
        Bars(halted, (YearAgo, 5m), (new DateOnly(2026, 12, 16), 6m), (Before, 7m));
        DbContext.Add(Bar(halted, Newest, 7m, volume: 0));
        await DbContext.SaveChangesAsync();
        var retired = Substitute.For<IRetiredTickerSource>();
        retired
            .Resolve("OLDT", RetiredTickerRead.LatestPrice)
            .Returns(
                new RetiredTickerMatch(renamed, renamed.Presentation.Listing, "NEWT", "renamed")
            );
        string[] asked =
        [
            "PLAN",
            "SHR.B",
            "SHR-A",
            "OLDY",
            "TIES",
            "SPLT",
            "CERT",
            "XPAR:AIRV",
            "LNDN",
            "ZZZZ",
            "GONE",
            "OLDT",
            "NODT",
            "HALT",
        ];

        var list = await Sut(retired: retired).GetLatestClosingPrices([.. asked, "PLAN"]);

        var alone = new List<string>();
        foreach (var ticker in asked)
            alone.Add(await Sut(retired: retired).GetLatestClosingPrices([ticker]));
        Rows(list).Should().HaveCount(asked.Length).And.Equal(alone.SelectMany(Rows));
        list.Should()
            .Contain(
                "| PLAN | 2026-12-18 | 101.00 | +1.00 | +1.00% | 1,000,000 | 140.00 | 90.00 | -27.86% | +12.22% | 2026-03-02 | 2025-12-18 |"
            )
            .And.Contain(
                "| OLDY | 2025-03-04 | 20.00 | +1.00 | +5.26% | 1,000,000 | 40.00 | 15.00 | -50.00% | +33.33% | 2024-06-03 | 2024-09-03 |"
            )
            .And.Contain(
                "| TIES | 2026-12-18 | 30.00 | +1.00 | +3.45% | 1,000,000 | 55.00 | 20.00 | -45.45% | +50.00% | 2026-05-01 | 2026-08-03 |"
            )
            .And.Contain("| SPLT | 2026-12-18 | 52.00 | +2.00 | +4.00% | 1,000,000 | 60.00\\*")
            .And.Contain("| CERT | 2026-12-18 | 52.00 | +2.00 | +4.00% | 1,000,000 | 70.00 |")
            .And.Contain(
                "| XPAR:AIRV | 2026-12-18 | 202.00 | — | — | 1,000,000 | 202.00 | 150.00 |"
            )
            .And.Contain("| HALT | 2026-12-17 | 7.00 |")
            .And.Contain("LNDN → XLON:LNDN (LNDN abroad)")
            .And.Contain("OLDT → NEWT (NEWT Inc)")
            .And.Contain("GONE → ");
    }

    [Fact]
    public async Task GetLatestClosingPrices_HeldSessionInAList_ShowsEachPriorSessionAndTheNoteOnce()
    {
        const string note = "_The 2026-12-18 session is released later on this plan._";
        Bars(
            Company("HLDA").Presentation.Listing,
            (new DateOnly(2026, 12, 16), 100m),
            (Before, 105m),
            (Newest, 120m)
        );
        Bars(
            Company("HLDB").Presentation.Listing,
            (new DateOnly(2026, 12, 15), 50m),
            (new DateOnly(2026, 12, 16), 51m),
            (Newest, 60m)
        );
        Bars(Company("HLDC").Presentation.Listing, (Newest, 70m));
        await DbContext.SaveChangesAsync();

        var list = await Sut(hold: new DailyBarHold(Newest, note))
            .GetLatestClosingPrices(["HLDA", "HLDB", "HLDC"]);

        Rows(list).Should().HaveCount(3);
        list.Should()
            .Contain("| HLDA | 2026-12-17 | 105.00 | +5.00 | +5.00% | 1,000,000 | 105.00")
            .And.Contain("| HLDB | 2026-12-16 | 51.00 | +1.00 | +2.00% | 1,000,000 | 51.00")
            .And.Contain("| HLDC | — | No data |")
            .And.NotContain("120.00")
            .And.NotContain("60.00")
            .And.NotContain("70.00");
        list.Split(note).Should().HaveCount(2);
    }

    [Fact]
    public async Task GetLatestClosingPrices_FullList_AsksTheDatabaseAsOftenAsOneTicker()
    {
        var tickers = Enumerable.Range(1, 25).Select(number => $"T{number:00}").ToArray();
        foreach (var ticker in tickers)
            Bars(
                Company(ticker).Presentation.Listing,
                (YearAgo, 10m),
                (Before, 11m),
                (Newest, 12m)
            );
        await DbContext.SaveChangesAsync();

        var one = await Reads([tickers[0]]);
        var all = await Reads(tickers);

        one.Rows.Should().ContainSingle();
        all.Rows.Should().HaveCount(25).And.OnlyContain(row => row.Contains("| 12.00 | +1.00 |"));
        all.Statements.Should().Be(one.Statements);
    }

    private async Task<(List<string> Rows, int Statements)> Reads(string[] tickers)
    {
        var counter = new StatementCounter();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(counter)
        );
        var answer = await Sut(context).GetLatestClosingPrices(tickers);
        return (Rows(answer), counter.Statements);
    }

    // A navigation loaded lazily reads synchronously, so both ways count.
    private sealed class StatementCounter : DbCommandInterceptor
    {
        public int Statements { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Statements++;
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Statements++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
