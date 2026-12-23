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
        await AddCloses(closes);
    }

    private async Task AddCloses(params (string Date, decimal Close, long Volume)[] closes)
    {
        foreach (var (date, close, volume) in closes)
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = _listing.Id,
                    SourceTicker = _listing.Ticker,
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
        string recordDate = null,
        decimal? capital = null,
        decimal? inShares = null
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
                        Kinds =
                            capital != null ? CashDividendKinds.CapitalReduction
                            : inShares > 0m ? CashDividendKinds.DistributionInShares
                            : CashDividendKinds.None,
                        ReturnOfCapitalPerShare = capital ?? (inShares > 0m ? 0m : null),
                        InKindPerShare = inShares,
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

    private async Task RestateCloses(decimal factor)
    {
        await DbContext
            .Set<EquityDailyStockPrice>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(price => price.Close, price => price.Close * factor)
            );
        DbContext.ChangeTracker.Clear();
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

        // Neither source gave a date, and the closes still contradict the amount: the agreement alone keeps it.
        (await Review().RefuseStored(new(2025, 1, 1), new(2025, 12, 31)))
            .Should()
            .Be(0);
        await Capture("2025-11-19", 32.5m, first);
        await Capture("2025-11-19", 32.5m, second);
        (await Review().RefuseStored(new(2025, 1, 1), new(2025, 12, 31))).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(32.5m);

        // The agreement ends with the first source's correction, though the closes contradict that one too.
        var other = (await Stored()).Single().Source == first ? second : first;
        await Capture("2025-11-19", 45m, other);
        (await Review().RefuseStored(new(2025, 1, 1), new(2025, 12, 31))).Should().Be(1);
        (await Stored()).Should().BeEmpty();
        (await Refused()).Select(row => row.AmountPerShare).Should().BeEquivalentTo([32.5m, 45m]);
    }

    // The declaration's date and capital part came with the refused statement; the chart that confirms it states neither.
    [Fact]
    public async Task Capture_ConfirmedRefusal_PassesItsDateAndCapitalPartToThePayment()
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));

        await Capture("2026-11-06", 10.43m, CashDividendSource.External, "2026-11-09", 10.43m);
        (await Capture("2026-11-06", 10.427464m, CashDividendSource.ChartFeed)).Should().Be(1);

        var stored = (await Stored()).Should().ContainSingle().Subject;
        stored.RecordDate.Should().Be(new DateOnly(2026, 11, 9));
        stored.Kinds.Should().Be(CashDividendKinds.CapitalReduction);
        stored.IncomePerShare.Should().Be(0m);
    }

    // The closes arrive after both statements: the reference gave the chart's row its date but another amount.
    [Fact]
    public async Task RefuseStored_DateFromASourceThatStatesAnotherAmount_IsNoConfirmation()
    {
        await Seed("VHI", "USD", 1m);
        await Capture("2001-09-12", 1000m, CashDividendSource.ChartFeed);
        await Capture("2001-09-12", 0.06m, CashDividendSource.External, "2001-09-14");
        (await Stored())
            .Should()
            .ContainSingle()
            .Which.RecordDate.Should()
            .Be(new DateOnly(2001, 9, 14));
        await AddCloses(("2001-09-10", 21.1203m, 2190), ("2001-09-17", 21.0216m, 400));

        (await Review().RefuseStored(new(2001, 1, 1), new(2001, 12, 31))).Should().Be(1);

        (await Stored()).Should().BeEmpty();
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(1000m);
    }

    // The source classifies the same amount later, and repeats it once more without the classification.
    [Fact]
    public async Task RestoreAllowed_SourceClassifiedTheRefusedAmountLater_KeepsItsCapitalPart()
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));
        await Capture("2026-11-06", 10.4m, CashDividendSource.External, "2026-11-09");
        await Capture("2026-11-06", 10.4m, CashDividendSource.External, capital: 4m);
        await Capture("2026-11-06", 10.4m, CashDividendSource.External, capital: 9m);
        await Capture("2026-11-06", 10.4m, CashDividendSource.External);
        await RestateCloses(10m);

        (await Review().RestoreAllowed()).Should().Be(1);

        var stored = (await Stored()).Should().ContainSingle().Subject;
        stored.RecordDate.Should().Be(new DateOnly(2026, 11, 9));
        (stored.Kinds, stored.IncomePerShare)
            .Should()
            .Be((CashDividendKinds.CapitalReduction, 1.4m));
    }

    // The form of a refused payment is established after the refusal: all in shares, or all cash of unknown kind. It
    // outlives the source's next plain statement, the restoration, and a second refusal of the stored row.
    [Theory]
    [InlineData(10.4, 0)]
    [InlineData(0, 10.4)]
    public async Task RestoreAllowed_FormOfPaymentEstablishedAfterTheRefusal_IsKept(
        decimal inShares,
        decimal income
    )
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));
        await Capture("2026-11-06", 10.4m, CashDividendSource.External);
        await Capture("2026-11-06", 10.4m, CashDividendSource.External, inShares: inShares);
        await Capture("2026-11-06", 10.4m, CashDividendSource.External);
        await RestateCloses(10m);
        (await Review().RestoreAllowed()).Should().Be(1);
        await RestateCloses(0.1m);
        (await Review().RefuseStored(new(2026, 1, 1), new(2026, 12, 31))).Should().Be(1);
        await RestateCloses(10m);

        (await Review().RestoreAllowed()).Should().Be(1);

        var stored = (await Stored()).Should().ContainSingle().Subject;
        stored.InKindPerShare.Should().Be(inShares);
        stored.IncomePerShare.Should().Be(income);
    }

    // The closes allow the refused amount by now, but its source corrects it while the restoration waits for the lock.
    [Fact]
    public async Task RestoreAllowed_SourceCorrectsTheAmountMeanwhile_KeepsTheCorrection()
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));
        await Capture("2026-11-06", 10.427464m, CashDividendSource.External);
        await RestateCloses(10m);

        await using var correcting = Fixture.CreateDbContext();
        await using var transaction = await correcting.Database.BeginTransactionAsync();
        await correcting.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "EquityIssuer" WHERE "Id" = {_issuer.Id} FOR UPDATE"""
        );
        var restoring = Review().RestoreAllowed();
        await using var observer = Fixture.CreateDbContext();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (
            !await observer
                .Database.SqlQuery<bool>(
                    $"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted) AS \"Value\""
                )
                .SingleAsync(limit.Token)
        )
            await Task.Delay(20, limit.Token);
        await correcting.Set<CashDividendRefusal>().ExecuteDeleteAsync();
        correcting.Add(
            new CashDividend
            {
                EquityIssuerId = _issuer.Id,
                EquityListingId = _listing.Id,
                Currency = "USD",
                ExDate = new DateOnly(2026, 11, 6),
                AmountPerShare = 0.104275m,
                Source = CashDividendSource.External,
            }
        );
        await correcting.SaveChangesAsync();
        await transaction.CommitAsync();

        (await restoring).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(0.104275m);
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

        await RestateCloses(30m);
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

    // VHI: a chart's $1,000 on a $21 share. A second row, dated before second amounts were
    // kept, waits until a source states its amount again.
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
