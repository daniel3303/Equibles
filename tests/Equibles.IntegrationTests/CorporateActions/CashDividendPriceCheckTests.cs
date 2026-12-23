using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CorporateActions;

/// <summary>
/// A payment is judged against the listing's own traded closes before it is stored, and again as those closes change.
/// Amounts, dates, closes and volumes are recorded ones of the lines each test names.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CashDividendPriceCheckTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private EquityIssuer _issuer;
    private EquityListing _listing;

    private CashDividendCaptureManager Manager() =>
        new(new CashDividendRepository(DbContext), new EquityIssuerRepository(DbContext));

    private CashDividendPriceReview Review() =>
        new(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            Manager()
        );

    private async Task Seed(
        string ticker,
        string currency,
        decimal unit,
        params (string Date, decimal Close, long Volume)[] closes
    )
    {
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: ticker);
        _listing = _issuer.Presentation.Listing;
        _listing.TradingCurrency = currency;
        _listing.QuoteUnitMultiplier = unit;
        DbContext.Add(_issuer);
        await DbContext.SaveChangesAsync();
        foreach (var (date, close, volume) in closes)
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = _listing.Id,
                    SourceTicker = ticker,
                    Date = DateOnly.Parse(date),
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = close,
                    Volume = volume,
                }
            );
        await DbContext.SaveChangesAsync();
    }

    private Task<int> Capture(
        string exDate,
        decimal amount,
        CashDividendSource source,
        string recordDate = null
    ) =>
        Manager()
            .CaptureForListing(
                _issuer.Id,
                _listing.Id,
                _listing.Ticker,
                [
                    new CapturedDividend
                    {
                        ExDate = DateOnly.Parse(exDate),
                        AmountPerShare = amount,
                        Currency = _listing.TradingCurrency,
                        Source = source,
                        RecordDate = recordDate == null ? null : DateOnly.Parse(recordDate),
                    },
                ]
            );

    private async Task Store(string exDate, decimal amount, string recordDate = null)
    {
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _listing.Id,
                Currency = _listing.TradingCurrency,
                ExDate = DateOnly.Parse(exDate),
                AmountPerShare = amount,
                Source = CashDividendSource.ChartFeed,
                RecordDate = recordDate == null ? null : DateOnly.Parse(recordDate),
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private Task<List<CashDividend>> Stored() =>
        DbContext.Set<CashDividend>().AsNoTracking().ToListAsync();

    private Task<List<CashDividendRefusal>> Refused() =>
        DbContext.Set<CashDividendRefusal>().AsNoTracking().ToListAsync();

    // AXICY, a reference feed's $10.43 on an $8.42 share that kept trading; AVZO, whose fall is smaller than the payout.
    [Theory]
    [InlineData("2026-11-05", 8.42, "2026-11-06", 8.75, 10.427464, CashDividendSource.External)]
    [InlineData("2026-11-20", 15.47, "2026-11-23", 4.19, 27.8, CashDividendSource.ChartFeed)]
    public async Task Capture_AmountNotBelowThePreviousClose_IsKeptAsEvidenceOnly(
        string before,
        decimal closeBefore,
        string exDate,
        decimal closeAfter,
        decimal amount,
        CashDividendSource source
    )
    {
        await Seed("LINE", "USD", 1m, (before, closeBefore, 2900), (exDate, closeAfter, 19600));

        (await Capture(exDate, amount, source)).Should().Be(0);
        (await Capture(exDate, amount, source)).Should().Be(0);

        (await Stored()).Should().BeEmpty();
        var refusal = (await Refused()).Should().ContainSingle().Subject;
        refusal.AmountPerShare.Should().Be(amount);
        refusal.Source.Should().Be(source);
        refusal.Reason.Should().Be(CashDividendRefusalReason.NotBelowPreviousClose);
        refusal.PreviousCloseDate.Should().Be(DateOnly.Parse(before));
        refusal.PreviousClose.Should().Be(closeBefore);
    }

    // RLYB's payment is most of its price, but below it; ADS and NOFIN paid more than their last close and lost most of it; DVIN paid
    // its closing value and never traded again.
    [Theory]
    [InlineData("2026-11-05", 15.69, "2026-11-06", 15.75, 13.56)]
    [InlineData("2021-02-19", 19.6872, "2021-02-22", 1.9936, 21.795538)]
    [InlineData("2024-09-11", 9.0041, "2024-09-12", 2.344, 12.233803)]
    [InlineData("2026-08-26", 20.34, "2026-08-31", null, 20.371468)]
    public async Task Capture_LiquidatingPayment_IsStored(
        string before,
        decimal closeBefore,
        string exDate,
        double? closeAfter,
        decimal amount
    )
    {
        (string, decimal, long)[] closes = closeAfter is { } after
            ? [(before, closeBefore, 500), (exDate, (decimal)after, 500)]
            : [(before, closeBefore, 500)];
        await Seed("LINE", "USD", 1m, closes);

        (await Capture(exDate, amount, CashDividendSource.External)).Should().Be(1);

        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(amount);
        (await Refused()).Should().BeEmpty();
    }

    // Central Garden handed out a new share class: the chart states its value as cash, and the closes carry it.
    [Fact]
    public async Task ShareDistributionStatedAsCash_PassesTheCaptureAndTheReviewUnchanged()
    {
        await Seed(
            "CENT",
            "USD",
            1m,
            ("2007-02-05", 34.4949m, 739000),
            ("2007-02-06", 11.5035m, 5177724)
        );

        (await Capture("2007-02-06", 22.866093m, CashDividendSource.ChartFeed)).Should().Be(1);
        var captured = await Stored();
        (await Review().RefuseStored(new(2007, 1, 1), new(2007, 12, 31))).Should().Be(0);

        captured.Should().ContainSingle().Which.AmountPerShare.Should().Be(22.866093m);
        (await Stored())
            .Should()
            .BeEquivalentTo(
                captured,
                options => options.Excluding(row => row.Issuer).Excluding(row => row.Listing)
            );
        (await Refused()).Should().BeEmpty();
    }

    // TAPARIA pays more than its quote; nobody traded at that quote, so it proves nothing.
    [Fact]
    public async Task Capture_QuoteNobodyTradedOn_IsNoEvidence()
    {
        await Seed("TAPARIA", "INR", 1m, ("2025-11-18", 14.03m, 0), ("2025-11-19", 10.5m, 201));

        (await Capture("2025-11-19", 32.5m, CashDividendSource.ChartFeed)).Should().Be(1);

        (await Refused()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(CashDividendSource.ChartFeed, CashDividendSource.External)]
    [InlineData(CashDividendSource.External, CashDividendSource.ChartFeed)]
    public async Task Capture_SecondSourceStatesTheSameAmount_StoresThePayment(
        CashDividendSource first,
        CashDividendSource second
    )
    {
        await Seed("TAPARIA", "INR", 1m, ("2025-11-18", 14.03m, 90), ("2025-11-19", 10.5m, 201));

        (await Capture("2025-11-19", 32.5m, first)).Should().Be(0);
        (await Capture("2025-11-19", 32.5m, second)).Should().Be(1);

        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(32.5m);
        (await Refused()).Should().BeEmpty();
    }

    // JEGP states pence as pounds: 24.78 "GBP" beside a close of 2,009.25 pence.
    [Fact]
    public async Task Capture_CloseQuotedInAMinorUnit_IsComparedInMajorUnits()
    {
        await Seed(
            "JEGP",
            "GBP",
            0.01m,
            ("2025-06-11", 2009.25m, 33916),
            ("2025-06-12", 1988.2m, 22620)
        );

        (await Capture("2025-06-12", 24.782026m, CashDividendSource.ChartFeed)).Should().Be(0);

        (await Refused()).Should().ContainSingle().Which.PreviousClose.Should().Be(20.0925m);
    }

    // BOLD: the chart states $2.25 on the basis of a 1:30 split of the next day while the closes are still on the old one.
    [Fact]
    public async Task Capture_ChartAheadOfThePricesWithASplit_YieldsUntilTheClosesAreRestated()
    {
        await Seed(
            "BOLD",
            "USD",
            1m,
            ("2026-12-18", 2.66m, 355681),
            ("2026-12-21", 0.4311m, 44100023)
        );
        await Store("2026-12-21", 67.5m, recordDate: "2026-12-14");

        (await Capture("2026-12-21", 2.25m, CashDividendSource.External)).Should().Be(1);
        (await Capture("2026-12-21", 67.5m, CashDividendSource.ChartFeed)).Should().Be(0);

        var stored = (await Stored()).Should().ContainSingle().Subject;
        stored.AmountPerShare.Should().Be(2.25m);
        stored.Source.Should().Be(CashDividendSource.External);
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(67.5m);

        await DbContext
            .Set<EquityDailyStockPrice>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(price => price.Close, price => price.Close * 30m)
            );
        DbContext.ChangeTracker.Clear();
        (await Review().RestoreAllowed()).Should().Be(1);

        stored = (await Stored()).Should().ContainSingle().Subject;
        stored.AmountPerShare.Should().Be(67.5m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        (await Refused()).Should().BeEmpty();
    }

    [Fact]
    public async Task Capture_SourceCorrectsItsAmount_StoresTheCorrectionAndDropsTheRefusal()
    {
        await Seed("AXICY", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));

        await Capture("2026-11-06", 10.427464m, CashDividendSource.External);
        (await Capture("2026-11-06", 0.104275m, CashDividendSource.External)).Should().Be(1);

        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(0.104275m);
        (await Refused()).Should().BeEmpty();
    }

    // VHI: a chart's $1,000 on a $21 share. A second row, dated by another source, waits for that source's amount.
    [Fact]
    public async Task RefuseStored_MovesOnlyTheContradictedPaymentsOfTheSpan()
    {
        await Seed(
            "VHI",
            "USD",
            1m,
            ("2001-06-08", 20.5m, 2190),
            ("2001-06-11", 20.4m, 1800),
            ("2001-09-10", 21.1203m, 2190),
            ("2001-09-17", 21.0216m, 400),
            ("2001-12-10", 21.5m, 900),
            ("2001-12-11", 21.4m, 900)
        );
        await Store("2001-06-11", 0.06m);
        await Store("2001-09-12", 1000m);
        await Store("2001-12-11", 1000m, recordDate: "2001-12-13");

        (await Review().RefuseStored(new(2001, 1, 1), new(2001, 8, 31))).Should().Be(0);
        (await Review().RefuseStored(new(2001, 1, 1), new(2001, 12, 31))).Should().Be(1);

        (await Stored())
            .Select(row => row.ExDate)
            .Should()
            .BeEquivalentTo([new DateOnly(2001, 6, 11), new DateOnly(2001, 12, 11)]);
        var refusal = (await Refused()).Should().ContainSingle().Subject;
        refusal.ExDate.Should().Be(new DateOnly(2001, 9, 12));
        refusal.PreviousClose.Should().Be(21.1203m);
        (await Review().RestoreAllowed()).Should().Be(0);
        (await Refused()).Should().ContainSingle();
    }

    // 3,000 yen beside a close of 20 dollars: the numbers do not compare, so the close says nothing of the payment. The
    // database's own guard keeps such a row out today and is off here while the row is stored.
    [Fact]
    public async Task PaymentInAnotherCurrencyThanTheLine_IsNeverJudgedAgainstItsClose()
    {
        await Seed("LINE", "USD", 1m, ("2026-06-26", 20m, 900), ("2026-06-29", 19.8m, 900));
        await using (var transaction = await DbContext.Database.BeginTransactionAsync())
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                "SET LOCAL session_replication_role = 'replica'"
            );
            DbContext.Add(
                new CashDividend
                {
                    EquityIssuerId = _issuer.Id,
                    EquityListingId = _listing.Id,
                    Currency = "JPY",
                    ExDate = new DateOnly(2026, 6, 29),
                    AmountPerShare = 3000m,
                    Source = CashDividendSource.ChartFeed,
                }
            );
            await DbContext.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        (await Review().RefuseStored(new(2026, 1, 1), new(2026, 12, 31))).Should().Be(0);
        (await Capture("2026-06-29", 0.2m, CashDividendSource.External)).Should().Be(0);

        var stored = (await Stored()).Should().ContainSingle().Subject;
        (stored.Currency, stored.AmountPerShare).Should().Be(("JPY", 3000m));
        (await Refused()).Should().BeEmpty();
    }
}
