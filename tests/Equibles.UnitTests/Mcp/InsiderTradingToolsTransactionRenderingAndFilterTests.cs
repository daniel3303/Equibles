using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Captures;
using Equibles.InsiderTrading.Mcp.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.Mcp;
using Equibles.Media.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

/// <summary>
/// Pins the GetInsiderTransactions rendering and filter contract introduced by the MCP
/// audit: the Buy/Sell labels are reserved for the open-market Purchase/Sale codes and
/// every other SEC code renders its own meaning (a Conversion or Tax Payment reported
/// as "Buy"/"Sell" told the model an open-market trade happened that never did); the
/// Rule 10b5-1 plan flag is surfaced; degenerate zero-share/zero-balance rows are
/// dropped; and the date-range/transactionType arguments reject unparseable values
/// instead of silently ignoring them.
/// </summary>
public class InsiderTradingToolsTransactionRenderingAndFilterTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new InsiderTradingModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                // InsiderFiling navigates to Media's File (Content), so the model pulls the File
                // entity in and needs Media's configuration (the StorageProvider conversion) or
                // model finalization fails.
                new MediaModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static InsiderTradingTools Sut(EquiblesFinancialDbContext db) =>
        new(
            new InsiderTransactionRepository(db),
            new InsiderOwnerRepository(db),
            new Form144FilingRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InsiderTradingTools>>()
        );

    private static EquityIssuer NewStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );

    private static InsiderOwner NewOwner(string name = "John Doe", string cik = "0001234567") =>
        new()
        {
            OwnerCik = cik,
            Name = name,
            IsDirector = true,
        };

    private static InsiderTransaction NewTransaction(
        EquityIssuer stock,
        InsiderOwner owner,
        TransactionCode code,
        AcquiredDisposed acquiredDisposed,
        string accessionNumber,
        DateOnly? transactionDate = null,
        long shares = 1000,
        decimal pricePerShare = 100m,
        long sharesOwnedAfter = 5000,
        bool? isRule10b5One = null
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InsiderOwnerId = owner.Id,
            InsiderOwner = owner,
            TransactionDate = transactionDate ?? new DateOnly(2024, 6, 1),
            FilingDate = (transactionDate ?? new DateOnly(2024, 6, 1)).AddDays(2),
            TransactionCode = code,
            Shares = shares,
            PricePerShare = pricePerShare,
            AcquiredDisposed = acquiredDisposed,
            SharesOwnedAfter = sharesOwnedAfter,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            AccessionNumber = accessionNumber,
            IsRule10b5One = isRule10b5One,
        };

    [Fact]
    public async Task GetInsiderTransactions_ConversionRow_RendersConversionNotBuy()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Conversion,
                AcquiredDisposed.Acquired,
                "acc-1"
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("| Exercise/Conversion |");
        output.Should().NotContain("| Buy |");
    }

    [Fact]
    public async Task GetInsiderTransactions_RepeatedReport_ListsTheTradeOnce()
    {
        // The same sale filed under a second accession (a double submission) is stored and
        // marked as a repeat of the first; the answer counts it once.
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(stock, owner, TransactionCode.Sale, AcquiredDisposed.Disposed, "acc-1")
        );
        var repeat = NewTransaction(
            stock,
            owner,
            TransactionCode.Sale,
            AcquiredDisposed.Disposed,
            "acc-2"
        );
        repeat.RepeatOfAccessionNumber = "acc-1";
        db.Add(repeat);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Split("| 2024-06-01 |").Should().HaveCount(2, "one row prints the sale");
    }

    [Fact]
    public async Task GetInsiderTransactions_Row_ShowsFilingDateBesideTransactionDate()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        var transaction = NewTransaction(
            stock,
            owner,
            TransactionCode.Purchase,
            AcquiredDisposed.Acquired,
            "acc-1",
            transactionDate: new DateOnly(2024, 3, 14)
        );
        transaction.FilingDate = new DateOnly(2024, 3, 19);
        db.Add(transaction);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("| Date | Filed | Insider |");
        output.Should().Contain("| 2024-03-14 | 2024-03-19 | John Doe |");
    }

    [Fact]
    public async Task GetInsiderTransactions_Answer_RecordsTheRowsItPrintsForACard()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2024, 3, 14)
            )
        );
        await db.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var output = await Sut(db).GetInsiderTransactions("AAPL");

        // A card beside the answer reads the same row: its printed cells and the filed values behind them.
        var capture = scope.Get<InsiderTransactionsCapture>();
        capture.Ticker.Should().Be("AAPL");
        capture.Total.Should().Be(1);
        var row = capture.Rows.Should().ContainSingle().Subject;
        output
            .Should()
            .Contain(
                $"| {row.Date:yyyy-MM-dd} | {row.Filed:yyyy-MM-dd} | {row.Insider} | {row.Role} | {row.Type} | {row.SharesText} | {row.PriceText} | {row.ValueText} | {row.OwnedAfterText} | {row.Security} | {row.Ownership} | - | {row.Plan} |"
            );
        row.Should()
            .Match<InsiderTransactionRow>(r => r.OpenMarket && r.IsPurchase && r.Value == 100_000m);
    }

    [Fact]
    public async Task GetInsiderTransactions_FilingOfSeveralVehicles_RecordsEachRowsHoldingFromTheWholeFiling()
    {
        // Two funds buy under one stated vehicle, each citing its own footnotes, and only one buys on
        // the later day. The page holds that day alone, so only the filing's other rows show that the
        // vehicle holds two balances.
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        (int Order, int Day, long Shares, long After, string[] Footnotes)[] lines =
        [
            (0, 4, 8_742, 1_678_469, ["F1", "F2", "F3"]),
            (1, 4, 151_916, 20_343_130, ["F2", "F3", "F4"]),
            (2, 5, 4_703, 1_683_172, ["F1", "F2", "F3"]),
        ];
        foreach (var line in lines)
        {
            var filed = NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2026, 11, line.Day),
                shares: line.Shares,
                sharesOwnedAfter: line.After
            );
            filed.TransactionOrder = line.Order;
            filed.OwnershipNature = OwnershipNature.Indirect;
            filed.NatureOfOwnership = "See Footnotes";
            filed.OwnershipNatureFootnoteIds = [.. line.Footnotes];
            db.Add(filed);
        }
        await db.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var output = await Sut(db).GetInsiderTransactions("AAPL", maxResults: 1);

        var row = scope.Get<InsiderTransactionsCapture>().Rows.Should().ContainSingle().Subject;
        (row.OwnedAfter, row.Holding).Should().Be((1_683_172m, "See Footnotes (F1, F2, F3)"));
        output.Should().Contain("| Indirect | See Footnotes (F1, F2, F3) | - |");
    }

    [Fact]
    public async Task GetInsiderTransactions_ShareAndDerivativeRowsOfOneTitle_RecordEachRowsSecurityKind()
    {
        // Accession 0001126328-26-000208, as stored: an award of 113 shares and of 24 derivative
        // units on one day, both titled "Common Stock" and held directly, so only the Form 4 table
        // each came from tells their balances apart.
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        (int Order, long Shares, long After, InsiderSecurityKind Kind)[] lines =
        [
            (0, 113, 16_624, InsiderSecurityKind.NonDerivative),
            (1, 24, 3_303, InsiderSecurityKind.Derivative),
        ];
        foreach (var line in lines)
        {
            var filed = NewTransaction(
                stock,
                owner,
                TransactionCode.Award,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2026, 9, 25),
                shares: line.Shares,
                pricePerShare: 0m,
                sharesOwnedAfter: line.After
            );
            filed.TransactionOrder = line.Order;
            filed.SecurityKind = line.Kind;
            db.Add(filed);
        }
        await db.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        await Sut(db).GetInsiderTransactions("AAPL");

        scope
            .Get<InsiderTransactionsCapture>()
            .Rows.Select(row => (row.OwnedAfter, row.SecurityKind))
            .Should()
            .BeEquivalentTo([
                (16_624m, InsiderSecurityKind.NonDerivative),
                (3_303m, InsiderSecurityKind.Derivative),
            ]);
    }

    [Fact]
    public async Task GetInsiderTransactions_RelatedOwnersReportingOneTrade_ListItOnce()
    {
        // A fund (Indirect, through its general partner) and the partner (Direct) each file the
        // same purchase, so it is one trade. A day later two unrelated directors buy identical
        // lots directly; those are two trades.
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var fund = NewOwner("Value Fund LP", "0000000001");
        var partner = NewOwner("Value Partners GP LLC", "0000000002");
        var first = NewOwner("Ann Director", "0000000003");
        var second = NewOwner("Bob Director", "0000000004");
        db.AddRange(stock, fund, partner, first, second);
        var fundCopy = NewTransaction(
            stock,
            fund,
            TransactionCode.Purchase,
            AcquiredDisposed.Acquired,
            "acc-2",
            transactionDate: new DateOnly(2026, 9, 21)
        );
        fundCopy.OwnershipNature = OwnershipNature.Indirect;
        fundCopy.NatureOfOwnership = "By Value Partners GP LLC";
        db.AddRange(
            fundCopy,
            NewTransaction(
                stock,
                partner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2026, 9, 21)
            ),
            NewTransaction(
                stock,
                first,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-3",
                transactionDate: new DateOnly(2026, 9, 22)
            ),
            NewTransaction(
                stock,
                second,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-4",
                transactionDate: new DateOnly(2026, 9, 22)
            )
        );
        await db.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("Showing transactions 1-3 of 3");
        scope
            .Get<InsiderTransactionsCapture>()
            .Rows.Select(row => (row.Date, row.Insider, row.Ownership))
            .Should()
            .BeEquivalentTo([
                (new DateOnly(2026, 9, 21), "Value Partners GP LLC", "Direct"),
                (new DateOnly(2026, 9, 22), "Ann Director", "Direct"),
                (new DateOnly(2026, 9, 22), "Bob Director", "Direct"),
            ]);
    }

    [Fact]
    public async Task GetInsiderTransactions_UnrelatedInsidersEqualIndirectAwards_ListEveryOne()
    {
        // Three directors are each awarded the same 70 shares at no cost under a director plan,
        // each held through the director's own trust: three transactions that match on every
        // field the related-owner rule compares. Only open-market trades are merged, so all three
        // stay, while a fund's Indirect purchase behind its partner's Direct report still counts once.
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var fund = NewOwner("Value Fund LP", "0000000001");
        var partner = NewOwner("Value Partners GP LLC", "0000000002");
        var directors = new[]
        {
            NewOwner("Ann Director", "0000000003"),
            NewOwner("Bob Director", "0000000004"),
            NewOwner("Cy Director", "0000000005"),
        };
        db.AddRange(stock, fund, partner);
        db.AddRange(directors);
        var awardDate = new DateOnly(2026, 9, 22);
        var accession = 3;
        foreach (var director in directors)
        {
            var award = NewTransaction(
                stock,
                director,
                TransactionCode.Award,
                AcquiredDisposed.Acquired,
                $"acc-{accession++}",
                transactionDate: awardDate,
                shares: 70,
                pricePerShare: 0m,
                sharesOwnedAfter: 70
            );
            award.OwnershipNature = OwnershipNature.Indirect;
            award.NatureOfOwnership = "By Trust";
            db.Add(award);
        }
        var fundCopy = NewTransaction(
            stock,
            fund,
            TransactionCode.Purchase,
            AcquiredDisposed.Acquired,
            "acc-2",
            transactionDate: new DateOnly(2026, 9, 21)
        );
        fundCopy.OwnershipNature = OwnershipNature.Indirect;
        fundCopy.NatureOfOwnership = "By Value Partners GP LLC";
        db.AddRange(
            fundCopy,
            NewTransaction(
                stock,
                partner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2026, 9, 21)
            )
        );
        await db.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("Showing transactions 1-4 of 4");
        scope
            .Get<InsiderTransactionsCapture>()
            .Rows.Select(row => (row.Date, row.Insider))
            .Should()
            .BeEquivalentTo([
                (new DateOnly(2026, 9, 21), "Value Partners GP LLC"),
                (awardDate, "Ann Director"),
                (awardDate, "Bob Director"),
                (awardDate, "Cy Director"),
            ]);
    }

    [Fact]
    public async Task GetInsiderTransactions_TaxPaymentRow_RendersTaxPaymentNotSell()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.TaxPayment,
                AcquiredDisposed.Disposed,
                "acc-1"
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("| Tax Payment |");
        output.Should().NotContain("| Sell |");
    }

    [Fact]
    public async Task GetInsiderTransactions_Rule10b5OneFlag_RendersYesNoAndDash()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Sale,
                AcquiredDisposed.Disposed,
                "acc-1",
                transactionDate: new DateOnly(2024, 6, 3),
                isRule10b5One: true
            )
        );
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Sale,
                AcquiredDisposed.Disposed,
                "acc-2",
                transactionDate: new DateOnly(2024, 6, 2),
                isRule10b5One: false
            )
        );
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Sale,
                AcquiredDisposed.Disposed,
                "acc-3",
                transactionDate: new DateOnly(2024, 6, 1),
                isRule10b5One: null
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("| 10b5-1 |");
        output.Should().Contain("| Yes |");
        output.Should().Contain("| No |");
        output.Should().Contain("| - |");
    }

    [Fact]
    public async Task GetInsiderTransactions_ZeroShareZeroBalanceRow_IsDropped()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var real = NewOwner(name: "Real Trader", cik: "0000000001");
        var ghost = NewOwner(name: "Ghost Filer", cik: "0000000002");
        db.AddRange(stock, real, ghost);
        db.Add(
            NewTransaction(
                stock,
                real,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1"
            )
        );
        // A parser artifact / no-securities Form 3: zero shares, zero price, zero balance.
        db.Add(
            NewTransaction(
                stock,
                ghost,
                TransactionCode.Other,
                AcquiredDisposed.Acquired,
                "acc-2",
                shares: 0,
                pricePerShare: 0m,
                sharesOwnedAfter: 0
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().Contain("Real Trader");
        output.Should().NotContain("Ghost Filer");
        output.Should().Contain("Showing transactions 1-1 of 1");
    }

    [Fact]
    public async Task GetInsiderTransactions_InvalidFromDate_ReturnsStrictError()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        db.Add(stock);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL", fromDate: "June 2024");

        output.Should().Be("Unknown fromDate 'June 2024'. Accepted: yyyy-MM-dd.");
    }

    [Fact]
    public async Task GetInsiderTransactions_InvalidTransactionType_ListsAcceptedValues()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        db.Add(stock);
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL", transactionType: "Bought");

        output
            .Should()
            .Be(
                "Unknown transactionType 'Bought'. Accepted: Buy, Sell, Award, Conversion, Exercise, TaxPayment, Expiration, Gift, Inheritance, Discretionary, Other."
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_DateRange_LimitsToWindow()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1",
                transactionDate: new DateOnly(2024, 1, 15)
            )
        );
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-2",
                transactionDate: new DateOnly(2024, 3, 15)
            )
        );
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-3",
                transactionDate: new DateOnly(2024, 6, 15)
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db)
            .GetInsiderTransactions("AAPL", fromDate: "2024-02-01", toDate: "2024-05-01");

        output.Should().Contain("2024-03-15");
        output.Should().NotContain("2024-01-15");
        output.Should().NotContain("2024-06-15");
    }

    [Fact]
    public async Task GetInsiderTransactions_TransactionTypeBuy_FiltersToOpenMarketPurchases()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1"
            )
        );
        db.Add(
            NewTransaction(stock, owner, TransactionCode.Sale, AcquiredDisposed.Disposed, "acc-2")
        );
        db.Add(
            NewTransaction(stock, owner, TransactionCode.Award, AcquiredDisposed.Acquired, "acc-3")
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL", transactionType: "Buy");

        output.Should().Contain("| Buy |");
        output.Should().NotContain("| Sell |");
        output.Should().NotContain("| Award |");
    }

    [Fact]
    public async Task GetInsiderTransactions_Truncated_AppendsTruncationNote()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        for (var i = 0; i < 3; i++)
        {
            db.Add(
                NewTransaction(
                    stock,
                    owner,
                    TransactionCode.Purchase,
                    AcquiredDisposed.Acquired,
                    $"acc-{i}",
                    transactionDate: new DateOnly(2024, 1 + i, 1)
                )
            );
        }
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL", maxResults: 2);

        output
            .Should()
            .Contain(
                "Showing results 1-2 of 3 - raise maxResults (max 500) or pass offset=2 to continue."
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_NotTruncated_HasNoTruncationNote()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1"
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("AAPL");

        output.Should().NotContain("raise maxResults to see more");
    }

    [Fact]
    public async Task GetInsiderTransactions_LowercaseTicker_EchoesCanonicalTicker()
    {
        await using var db = NewDb();
        EquityIssuer stock = NewStock();
        var owner = NewOwner();
        db.AddRange(stock, owner);
        db.Add(
            NewTransaction(
                stock,
                owner,
                TransactionCode.Purchase,
                AcquiredDisposed.Acquired,
                "acc-1"
            )
        );
        await db.SaveChangesAsync();

        var output = await Sut(db).GetInsiderTransactions("aapl");

        output.Should().Contain("Apple Inc. (AAPL)");
        output.Should().NotContain("(aapl)");
    }
}
