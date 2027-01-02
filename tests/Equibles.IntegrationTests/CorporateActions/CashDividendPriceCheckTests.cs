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
public partial class CashDividendPriceCheckTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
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
        decimal? inShares = null,
        CashDividendConversion conversion = null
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
                        Conversion = conversion,
                    },
                ]
            );

    // The closes contradict $15 and allow $1.
    private Task SeedTenDollarLine() =>
        Seed("LINE", "USD", 1m, ("2026-11-05", 10m, 2900), ("2026-11-06", 10.1m, 19600));

    private Task<int> CaptureConverted(string exDate, decimal amount) =>
        Capture(
            exDate,
            amount,
            CashDividendSource.External,
            conversion: new CashDividendConversion
            {
                FromCurrency = "JPY",
                FromAmountPerShare = amount * 150m,
                Rate = 0.00666667m,
                RateDate = DateOnly.Parse(exDate),
            }
        );

    private Task<int> RefuseStoredOfTheYear() =>
        Review().RefuseStored(new(2026, 1, 1), new(2026, 12, 31));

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

    // One source is refused, the other stores an amount the closes allow and then corrects it to the refused one. The
    // agreement holds the payment until either source corrects itself, and again once that source comes back to it.
    [Theory]
    [InlineData(CashDividendSource.External, CashDividendSource.ChartFeed, true)]
    [InlineData(CashDividendSource.External, CashDividendSource.ChartFeed, false)]
    [InlineData(CashDividendSource.ChartFeed, CashDividendSource.External, true)]
    [InlineData(CashDividendSource.ChartFeed, CashDividendSource.External, false)]
    public async Task Capture_StoredAmountCorrectedToTheRefusedOne_StandsWhileBothSourcesStateIt(
        CashDividendSource refused,
        CashDividendSource stored,
        bool storedSourceLeaves
    )
    {
        await SeedTenDollarLine();
        (await Capture("2026-11-06", 15m, refused)).Should().Be(0);
        (await Capture("2026-11-06", 1m, stored)).Should().Be(1);
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(15m);

        (await Capture("2026-11-06", 15m, stored)).Should().Be(1);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.AmountPerShare, row.SecondSourceAmountPerShare).Should().Be((15m, 15m));
        (await Refused()).Should().BeEmpty();

        var leaving = storedSourceLeaves ? stored : refused;
        var staying = storedSourceLeaves ? refused : stored;
        await Capture("2026-11-06", 45m, leaving);
        (await RefuseStoredOfTheYear()).Should().Be(1);
        (await Stored()).Should().BeEmpty();
        (await Refused())
            .Select(refusal => (refusal.Source, refusal.AmountPerShare))
            .Should()
            .BeEquivalentTo([(leaving, 45m), (staying, 15m)]);

        (await Capture("2026-11-06", 15m, leaving)).Should().Be(1);
        (await RefuseStoredOfTheYear()).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(15m);
    }

    // Once the agreement is on the row, no refusal is left to prove the amount when the row's source returns to it.
    [Fact]
    public async Task Capture_RowSourceReturnsToTheAgreedAmount_IsProvenByTheSecondAmount()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 15m, CashDividendSource.External);
        await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed);
        await Capture("2026-11-06", 1m, CashDividendSource.ChartFeed);
        (await Refused()).Should().BeEmpty();

        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(1);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        (await Refused()).Should().BeEmpty();
        // The other source leaves for an amount the closes allow, so $15 yields to it and proves nothing any more.
        await Capture("2026-11-06", 2m, CashDividendSource.External);
        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(2m);
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(15m);
    }

    // The reference's earlier $1 is in the row and its later $15 is refused: the chart that takes the row over agrees
    // with the later one.
    [Fact]
    public async Task Capture_ChartTakesOverARowWhoseSourceWasRefusedLater_KeepsTheLaterAmount()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 1m, CashDividendSource.External);
        (await Capture("2026-11-06", 15m, CashDividendSource.External)).Should().Be(0);

        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(1);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.Source, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((CashDividendSource.ChartFeed, 15m, 15m));
        (await Refused()).Should().BeEmpty();
    }

    // The same with an amount that disagrees: the later one is kept, and it proves nothing.
    [Fact]
    public async Task Capture_ChartTakesOverWithAnAmountTheReferenceDoesNotState_KeepsTheRefusal()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 1m, CashDividendSource.External);
        await Capture("2026-11-06", 15m, CashDividendSource.External);

        (await Capture("2026-11-06", 2m, CashDividendSource.ChartFeed)).Should().Be(1);
        (await Capture("2026-11-06", 20m, CashDividendSource.ChartFeed)).Should().Be(0);

        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.AmountPerShare, row.SecondSourceAmountPerShare).Should().Be((2m, 15m));
        (await Refused())
            .Select(refusal => (refusal.Source, refusal.AmountPerShare))
            .Should()
            .BeEquivalentTo([
                (CashDividendSource.External, 15m),
                (CashDividendSource.ChartFeed, 20m),
            ]);
    }

    // The reference may not restate the chart's row, but it proves the correction the chart was refused.
    [Fact]
    public async Task Capture_LowerSourceStatesTheRefusedCorrection_StoresItForTheRowsOwnSource()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 1m, CashDividendSource.ChartFeed);
        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(0);

        (await Capture("2026-11-06", 15m, CashDividendSource.External, "2026-11-09", 4m))
            .Should()
            .Be(1);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.Source, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((CashDividendSource.ChartFeed, 15m, 15m));
        row.RecordDate.Should().Be(new DateOnly(2026, 11, 9));
        (row.Kinds, row.ReturnOfCapitalPerShare)
            .Should()
            .Be((CashDividendKinds.CapitalReduction, 4m));
        (await Refused()).Should().BeEmpty();
    }

    // A converted amount is no statement: it leaves the chart's refusal, whether equal or not, on its day or near it.
    [Theory]
    [InlineData("2026-11-06", 15)]
    [InlineData("2026-11-06", 1)]
    [InlineData("2026-11-04", 15)]
    [InlineData("2026-11-04", 1)]
    public async Task Capture_StatedAmountReplacesAConvertedRow_KeepsTheAgreement(
        string convertedExDate,
        decimal converted
    )
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed);
        (await CaptureConverted(convertedExDate, converted)).Should().Be(1);
        (await Refused()).Should().ContainSingle();

        (await Capture("2026-11-06", 15m, CashDividendSource.External)).Should().Be(1);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.ExDate, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((new DateOnly(2026, 11, 6), 15m, 15m));
        row.ConvertedFromCurrency.Should().BeNull();
        (await Refused()).Should().BeEmpty();
    }

    [Fact]
    public async Task Capture_ConvertedRowOfTheSameAmount_ProvesNothing()
    {
        await SeedTenDollarLine();
        await CaptureConverted("2026-11-06", 15m);

        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(0);

        (await RefuseStoredOfTheYear()).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.ConvertedFromCurrency.Should().Be("JPY");
        (await Refused())
            .Should()
            .ContainSingle()
            .Which.Source.Should()
            .Be(CashDividendSource.ChartFeed);
    }

    // The chart's payment is a known copy of the declared one three days earlier, and the converted one sits beside a
    // stated payment: both are skipped, so neither takes the reference's refusal with it.
    [Theory]
    [InlineData(null)]
    [InlineData("2026-11-09")]
    public async Task Capture_AcceptedPaymentThatIsThenSkipped_LeavesTheRefusal(string recordDate)
    {
        await SeedTenDollarLine();
        await Store("2026-11-03", 15m, recordDate: "2026-11-04");
        await DbContext
            .Set<CashDividend>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.SupersededPriceExDate, new DateOnly(2026, 11, 6))
            );
        DbContext.ChangeTracker.Clear();
        await Capture("2026-11-06", 15m, CashDividendSource.External, recordDate);

        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(0);
        (await CaptureConverted("2026-11-06", 15m)).Should().Be(0);
        (await CaptureConverted("2026-11-06", 1m)).Should().Be(0);

        (await Stored())
            .Should()
            .ContainSingle()
            .Which.ExDate.Should()
            .Be(new DateOnly(2026, 11, 3));
        var refusal = (await Refused()).Should().ContainSingle().Subject;
        (refusal.Source, refusal.AmountPerShare).Should().Be((CashDividendSource.External, 15m));
    }

    // The reference's $20 was stored before the closes came, and its correction to $45 is refused after: the row that
    // yields to the chart does not put $20 back over it.
    [Fact]
    public async Task Capture_ContradictedRowYields_LeavesTheLaterStatementOfItsSource()
    {
        await Seed("LINE", "USD", 1m);
        await Capture("2026-11-06", 20m, CashDividendSource.External);
        await AddCloses(("2026-11-05", 10m, 2900), ("2026-11-06", 10.1m, 19600));
        await Capture("2026-11-06", 45m, CashDividendSource.External);

        (await Capture("2026-11-06", 1m, CashDividendSource.ChartFeed)).Should().Be(1);

        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.AmountPerShare, row.SecondSourceAmountPerShare).Should().Be((1m, 45m));
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(45m);
    }

    // The chart was refused first; once the reference confirms it, the chart's own amount and ownership are stored, so
    // a later reference correction puts the chart's payment back into the refusals until the closes restate.
    [Fact]
    public async Task Capture_ReferenceConfirmsRefusedChartPaymentAndThenLeaves_PreservesChartForRestoration()
    {
        await Seed("LINE", "USD", 1m, ("2026-11-05", 8.42m, 2900), ("2026-11-06", 8.75m, 19600));
        (await Capture("2026-11-06", 10.427464m, CashDividendSource.ChartFeed)).Should().Be(0);

        (await Capture("2026-11-06", 10.43m, CashDividendSource.External, "2026-11-09", 10.43m))
            .Should()
            .Be(1);

        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.Source, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((CashDividendSource.ChartFeed, 10.427464m, 10.43m));
        (row.RecordDate, row.Kinds, row.IncomePerShare)
            .Should()
            .Be((new DateOnly(2026, 11, 9), CashDividendKinds.CapitalReduction, 0m));

        (await Capture("2026-11-06", 0.104275m, CashDividendSource.External)).Should().Be(1);

        row = (await Stored()).Should().ContainSingle().Subject;
        (row.Source, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((CashDividendSource.External, 0.104275m, 10.427464m));
        (await Refused()).Should().ContainSingle().Which.AmountPerShare.Should().Be(10.427464m);

        await RestateCloses(10m);
        (await Review().RestoreAllowed()).Should().Be(1);

        row = (await Stored()).Should().ContainSingle().Subject;
        (row.Source, row.AmountPerShare, row.SecondSourceAmountPerShare)
            .Should()
            .Be((CashDividendSource.ChartFeed, 10.427464m, 0.104275m));
        (await Refused()).Should().BeEmpty();
    }

    // Precision refinement within the second source's rounding tolerance keeps corroboration; drifting past it does not.
    [Fact]
    public async Task Capture_CorroboratedRowRefinedWithinRounding_StandsUntilItDriftsPastTheSecondSource()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 15m, CashDividendSource.External);
        (await Capture("2026-11-06", 15.004m, CashDividendSource.ChartFeed)).Should().Be(1);

        (await Capture("2026-11-06", 15.003m, CashDividendSource.ChartFeed)).Should().Be(1);
        (await RefuseStoredOfTheYear()).Should().Be(0);
        (await Stored()).Should().ContainSingle().Which.AmountPerShare.Should().Be(15.003m);

        (await Capture("2026-11-06", 15.008m, CashDividendSource.ChartFeed)).Should().Be(0);
        (await RefuseStoredOfTheYear()).Should().Be(1);
        (await Stored()).Should().BeEmpty();
        (await Refused())
            .Select(refusal => (refusal.Source, refusal.AmountPerShare))
            .Should()
            .BeEquivalentTo([
                (CashDividendSource.ChartFeed, 15.008m),
                (CashDividendSource.External, 15m),
            ]);
    }

    // A row stored before the closes arrived does not confirm the other source once its own source has moved on.
    [Fact]
    public async Task Capture_StoredRowWhoseSourceWasRefusedForAnotherAmount_DoesNotConfirmTheSecondSource()
    {
        await Seed("LINE", "USD", 1m);
        await Capture("2026-11-06", 15m, CashDividendSource.External);
        await AddCloses(("2026-11-05", 10m, 2900), ("2026-11-06", 10.1m, 19600));
        (await Capture("2026-11-06", 45m, CashDividendSource.External)).Should().Be(0);

        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(0);

        (await RefuseStoredOfTheYear()).Should().Be(1);
        (await Stored()).Should().BeEmpty();
        (await Refused())
            .Select(refusal => (refusal.Source, refusal.AmountPerShare))
            .Should()
            .BeEquivalentTo([
                (CashDividendSource.External, 45m),
                (CashDividendSource.ChartFeed, 15m),
            ]);
    }

    // The reference states $15 paid in shares and the chart agrees. When the chart leaves, the reference's statement keeps
    // the form, and the chart, which states none, finds it there when it comes back.
    [Fact]
    public async Task RefuseStored_AgreementEnds_KeepsTheFormOfPaymentWithTheOtherStatement()
    {
        await SeedTenDollarLine();
        await Capture("2026-11-06", 1m, CashDividendSource.External);
        await Capture("2026-11-06", 15m, CashDividendSource.External, inShares: 15m);
        await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed);
        (await Stored()).Should().ContainSingle().Which.InKindPerShare.Should().Be(15m);

        await Capture("2026-11-06", 45m, CashDividendSource.ChartFeed);
        (await RefuseStoredOfTheYear()).Should().Be(1);
        (await Capture("2026-11-06", 15m, CashDividendSource.ChartFeed)).Should().Be(1);

        var row = (await Stored()).Should().ContainSingle().Subject;
        (row.Kinds, row.InKindPerShare).Should().Be((CashDividendKinds.DistributionInShares, 15m));
    }
}
