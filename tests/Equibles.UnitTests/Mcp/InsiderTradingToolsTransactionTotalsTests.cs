using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.Media.Data;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

/// <summary>
/// The totals GetInsiderTransactions states above its rows: a day's prints per insider, side and
/// security with holdings combined, each insider's value and each type's count over every matching transaction.
/// </summary>
public class InsiderTradingToolsTransactionTotalsTests
{
    private const string TypesHeading = "Each type over every matching transaction";
    private const string DaysHeading = "Days with several prints";
    private const string InsidersHeading = "Each insider over all matching dates";
    private static readonly DateOnly Day = new(2026, 9, 21);

    private readonly EquityIssuer _stock = EquityIssuerSeed.Create(
        Ticker: "AAPL",
        Name: "Apple Inc.",
        Cik: "0000320193"
    );
    private readonly InsiderOwner _ann = Owner("Ann Director", "0000000001");
    private readonly InsiderOwner _bob = Owner("Bob Officer", "0000000002");
    private int _order;

    private static InsiderOwner Owner(string name, string cik) =>
        new()
        {
            OwnerCik = cik,
            Name = name,
            IsDirector = true,
        };

    private InsiderTransaction Print(
        InsiderOwner owner,
        long shares,
        decimal price,
        DateOnly? day = null,
        TransactionCode code = TransactionCode.Sale
    )
    {
        var date = day ?? Day;
        return new InsiderTransaction
        {
            EquityIssuerId = _stock.Id,
            InsiderOwnerId = owner.Id,
            InsiderOwner = owner,
            TransactionDate = date,
            FilingDate = date.AddDays(2),
            TransactionCode = code,
            Shares = shares,
            PricePerShare = price,
            AcquiredDisposed =
                code == TransactionCode.Purchase
                    ? AcquiredDisposed.Acquired
                    : AcquiredDisposed.Disposed,
            SharesOwnedAfter = 1_000_000 - _order,
            OwnershipNature = OwnershipNature.Direct,
            SecurityTitle = "Common Stock",
            SecurityKind = InsiderSecurityKind.NonDerivative,
            AccessionNumber = "acc-1",
            TransactionOrder = _order++,
            IsPriceValid = true,
            IsRule10b5One = true,
        };
    }

    private async Task<string> Ask(
        IEnumerable<InsiderTransaction> transactions,
        int maxResults = 50,
        string transactionType = null,
        string fromDate = null,
        StockSplit split = null
    )
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        await using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new InsiderTradingModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.AddRange(_stock, _ann, _bob);
        db.AddRange(transactions);
        if (split != null)
            db.Add(split);
        await db.SaveChangesAsync();
        var tools = new InsiderTradingTools(
            new InsiderTransactionRepository(db),
            new InsiderOwnerRepository(db),
            new Form144FilingRepository(db),
            new EquityIssuerRepository(db),
            new StockSplitRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<InsiderTradingTools>>()
        );
        return await tools.GetInsiderTransactions(
            "AAPL",
            maxResults,
            fromDate,
            transactionType: transactionType
        );
    }

    // The bullet lines under one of the block's two headings.
    private static List<string> Lines(string answer, string heading) =>
        answer
            .ReplaceLineEndings("\n")
            .Split('\n')
            .SkipWhile(line => !line.StartsWith(heading, StringComparison.Ordinal))
            .Skip(1)
            .TakeWhile(line => line.StartsWith("- ", StringComparison.Ordinal))
            .ToList();

    [Fact]
    public async Task GetInsiderTransactions_OneDayAcrossSeveralHoldings_StatesOneExactTotal()
    {
        (long Shares, decimal Price, string Vehicle)[] filed =
        [
            (1_250, 18.40m, null),
            (75, 18.465m, null),
            (3_100, 18.52m, "By Spouse"),
            (640, 18.37m, "By LLC"),
            (12, 19.01m, "By LLC"),
        ];
        var prints = filed
            .Select(line =>
            {
                var print = Print(_ann, line.Shares, line.Price, code: TransactionCode.Purchase);
                if (line.Vehicle != null)
                {
                    print.OwnershipNature = OwnershipNature.Indirect;
                    print.NatureOfOwnership = line.Vehicle;
                }
                return print;
            })
            .ToList();

        var answer = await Ask(prints);

        // $93,781.795 over 5,077 shares: weighted by shares, not the mean of five prices.
        Lines(answer, DaysHeading)
            .Should()
            .Equal(
                "- 2026-09-21, Ann Director, Buy, Common Stock: 5 prints, 5,077 shares, $93,782, average $18.4719; 10b5-1 checked 5, not checked 0, not recorded 0"
            );
        Lines(answer, InsidersHeading).Should().Equal("- Ann Director, Buy: 5 prints, $93,782");
    }

    [Fact]
    public async Task GetInsiderTransactions_AmountsJustUnderARoundingEdge_AreRoundedOnce()
    {
        // Ann sold $100,001.499999999 on one day, Bob a hair under $0.50 over two: rounding an
        // amount before it is divided or added pushes each figure up.
        var answer = await Ask([
            Print(_ann, 9_999, 10m),
            Print(_ann, 1, 11.499999999m),
            Print(_bob, 1, 0.2499999999999999999999999999m),
            Print(_bob, 1, 0.2499999999999999999999999999m, Day.AddDays(-1)),
        ]);

        Lines(answer, DaysHeading)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("2 prints, 10,000 shares, $100,001, average $10.0001;");
        Lines(answer, InsidersHeading)
            .Should()
            .Equal("- Ann Director, Sell: 2 prints, $100,001", "- Bob Officer, Sell: 2 prints, $0");
    }

    [Fact]
    public async Task GetInsiderTransactions_TwoInsidersOnOneDay_StatesEachAndNoCombinedTotal()
    {
        var answer = await Ask([
            Print(_ann, 100, 10m),
            Print(_ann, 300, 20m),
            Print(_bob, 200, 10m),
            Print(_bob, 200, 11m),
        ]);

        Lines(answer, DaysHeading)
            .Should()
            .Equal(
                "- 2026-09-21, Ann Director, Sell, Common Stock: 2 prints, 400 shares, $7,000, average $17.50; 10b5-1 checked 2, not checked 0, not recorded 0",
                "- 2026-09-21, Bob Officer, Sell, Common Stock: 2 prints, 400 shares, $4,200, average $10.50; 10b5-1 checked 2, not checked 0, not recorded 0"
            );
        Lines(answer, InsidersHeading)
            .Should()
            .Equal(
                "- Ann Director, Sell: 2 prints, $7,000",
                "- Bob Officer, Sell: 2 prints, $4,200"
            );
        Lines(answer, TypesHeading)
            .Should()
            .Equal("- Sell: 4 transactions, 2 insiders, value per insider below");
        answer.Should().NotContain("$11,200");
    }

    [Fact]
    public async Task GetInsiderTransactions_TwoInsidersOfOneName_KeepsThemApart()
    {
        _bob.Name = _ann.Name;

        var answer = await Ask([Print(_ann, 100, 10m), Print(_bob, 200, 10m)]);

        Lines(answer, DaysHeading).Should().BeEmpty();
        Lines(answer, InsidersHeading)
            .Should()
            .Equal(
                "- Ann Director, Sell: 1 print, $2,000",
                "- Ann Director, Sell: 1 print, $1,000"
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_BuyAndSellOnOneDay_AreTwoLines()
    {
        var answer = await Ask([
            Print(_ann, 100, 10m),
            Print(_ann, 100, 12m),
            Print(_ann, 50, 10m, code: TransactionCode.Purchase),
            Print(_ann, 50, 14m, code: TransactionCode.Purchase),
        ]);

        Lines(answer, DaysHeading)
            .Should()
            .Equal(
                "- 2026-09-21, Ann Director, Sell, Common Stock: 2 prints, 200 shares, $2,200, average $11.00; 10b5-1 checked 2, not checked 0, not recorded 0",
                "- 2026-09-21, Ann Director, Buy, Common Stock: 2 prints, 100 shares, $1,200, average $12.00; 10b5-1 checked 2, not checked 0, not recorded 0"
            );
        Lines(answer, InsidersHeading)
            .Should()
            .Equal(
                "- Ann Director, Sell: 2 prints, $2,200",
                "- Ann Director, Buy: 2 prints, $1,200"
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_PrintsWithoutAValidPrice_AreCountedButNotValued()
    {
        var implausible = Print(_ann, 100, 9_000m);
        implausible.IsPriceValid = false;
        var unverified = Print(_ann, 100, 10m);
        unverified.IsPriceValid = null;

        var answer = await Ask([
            unverified,
            Print(_ann, 300, 20m),
            implausible,
            Print(_ann, 100, 0m),
            Print(_bob, 100, 0m),
        ]);

        Lines(answer, DaysHeading)
            .Should()
            .Equal(
                "- 2026-09-21, Ann Director, Sell, Common Stock: 4 prints, 600 shares, $7,000 (2 prints without a valid price left out), average $17.50; 10b5-1 checked 4, not checked 0, not recorded 0"
            );
        Lines(answer, InsidersHeading)
            .Should()
            .Equal(
                "- Ann Director, Sell: 4 prints, $7,000 (2 prints without a valid price left out)",
                "- Bob Officer, Sell: 1 print, no valid price"
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_DerivativesAndOtherTypes_StayOutOfTheTotals()
    {
        var option = Print(_ann, 500, 3m);
        option.SecurityKind = InsiderSecurityKind.Derivative;

        var answer = await Ask([
            Print(_ann, 100, 10m),
            option,
            Print(_ann, 700, 10m, code: TransactionCode.TaxPayment),
            Print(_ann, 700, 10m, code: TransactionCode.TaxPayment),
        ]);

        answer.Should().Contain("Showing transactions 1-4 of 4");
        Lines(answer, DaysHeading).Should().BeEmpty();
        Lines(answer, InsidersHeading).Should().Equal("- Ann Director, Sell: 1 print, $1,000");
        Lines(answer, TypesHeading)
            .Should()
            .Equal(
                "- Sell: 1 transaction, 1 insider, value per insider below",
                "- Tax Payment: 2 transactions, 1 insider, $14,000",
                "- Sell, derivative securities: 1 transaction, 1 insider, $1,500"
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_EveryOtherType_StatesItsTransactionsInsidersAndPricedValue()
    {
        var implausible = Print(_bob, 100, 9_000m, code: TransactionCode.Award);
        implausible.IsPriceValid = false;
        var option = Print(_ann, 500, 0m, code: TransactionCode.Conversion);
        option.SecurityKind = InsiderSecurityKind.Derivative;

        var answer = await Ask([
            Print(_ann, 100, 10.10m, code: TransactionCode.TaxPayment),
            Print(_ann, 100, 10.20m, Day.AddDays(-40), TransactionCode.TaxPayment),
            Print(_bob, 200, 10.30m, code: TransactionCode.TaxPayment),
            Print(_ann, 100, 20m, code: TransactionCode.Award),
            Print(_bob, 100, 0m, code: TransactionCode.Award),
            implausible,
            Print(_ann, 500, 4m, code: TransactionCode.Conversion),
            option,
            Print(_bob, 900, 0m, code: TransactionCode.Gift),
        ]);

        Lines(answer, TypesHeading)
            .Should()
            .Equal(
                "- Award: 3 transactions, 2 insiders, $2,000 for the 1 with a valid price",
                "- Tax Payment: 3 transactions, 2 insiders, $4,090",
                "- Exercise/Conversion: 1 transaction, 1 insider, $2,000",
                "- Exercise/Conversion, derivative securities: 1 transaction, 1 insider, none with a valid price",
                "- Gift: 1 transaction, 1 insider, none with a valid price"
            );
        answer.Should().NotContain(InsidersHeading).And.NotContain("Buy and Sell totals");
    }

    [Fact]
    public async Task GetInsiderTransactions_OtherTypesPastThePage_AreCountedInFull()
    {
        var payments = Enumerable
            .Range(0, 40)
            .Select(i =>
                Print(
                    i % 2 == 0 ? _ann : _bob,
                    100,
                    10m,
                    Day.AddDays(-i),
                    TransactionCode.TaxPayment
                )
            )
            .ToList();

        var answer = await Ask(payments, maxResults: 5);

        answer.Should().Contain("Showing transactions 1-5 of 40");
        Lines(answer, TypesHeading)
            .Should()
            .Equal("- Tax Payment: 40 transactions, 2 insiders, $40,000");
    }

    [Fact]
    public async Task GetInsiderTransactions_NoBuyOrSell_StatesNoTotalsPerInsider()
    {
        var answer = await Ask([Print(_ann, 700, 10m, code: TransactionCode.TaxPayment)]);

        answer.Should().Contain("| Tax Payment |").And.NotContain(InsidersHeading);
    }

    [Fact]
    public async Task GetInsiderTransactions_TwoSecuritiesOnOneDay_AreNotAddedTogether()
    {
        var receipts = new[] { Print(_ann, 10, 100m), Print(_ann, 10, 102m) };
        foreach (var print in receipts)
            print.SecurityTitle = "American Depositary Shares";

        var answer = await Ask([Print(_ann, 100, 10m), Print(_ann, 100, 12m), .. receipts]);

        Lines(answer, DaysHeading)
            .Should()
            .SatisfyRespectively(
                line => line.Should().Contain("Common Stock: 2 prints, 200 shares, $2,200"),
                line =>
                    line.Should().Contain("American Depositary Shares: 2 prints, 20 shares, $2,020")
            );
    }

    [Fact]
    public async Task GetInsiderTransactions_PlanCheckbox_CountsPrintsOfEachState()
    {
        bool?[] states = [true, true, true, false, false, null];
        var prints = states
            .Select(state =>
            {
                var print = Print(_ann, 100, 10m);
                print.IsRule10b5One = state;
                return print;
            })
            .ToList();

        var answer = await Ask(prints);

        Lines(answer, DaysHeading)
            .Should()
            .ContainSingle()
            .Which.Should()
            .EndWith("10b5-1 checked 3, not checked 2, not recorded 1");
    }

    [Fact]
    public async Task GetInsiderTransactions_MoreRowsThanAPage_TotalsCoverEveryMatch()
    {
        // The second day lies wholly past the page.
        var prints = Enumerable
            .Range(0, 40)
            .Select(i => Print(_ann, 100, 10m, i < 20 ? Day : Day.AddDays(-1)))
            .ToList();

        var answer = await Ask(prints, maxResults: 5);

        answer.Should().Contain("Showing transactions 1-20 of 40");
        Lines(answer, DaysHeading).Should().HaveCount(2);
        Lines(answer, InsidersHeading).Should().Equal("- Ann Director, Sell: 40 prints, $40,000");
    }

    [Fact]
    public async Task GetInsiderTransactions_SplitInsideTheWindow_AddsValueButNoShares()
    {
        var split = new StockSplit
        {
            EquityIssuerId = _stock.Id,
            PriceSeriesTicker = "AAPL",
            EffectiveDate = Day,
            Numerator = 10,
            Denominator = 1,
            Source = StockSplitSource.ChartFeed,
        };

        var answer = await Ask(
            [Print(_ann, 100, 200m, Day.AddDays(-1)), Print(_ann, 1_000, 20m)],
            split: split
        );

        Lines(answer, DaysHeading).Should().BeEmpty();
        Lines(answer, InsidersHeading).Should().Equal("- Ann Director, Sell: 2 prints, $40,000");
    }

    [Theory]
    [InlineData("Buy", null, "- Ann Director, Buy: 1 print, $3,000")]
    [InlineData(
        "Sell",
        "2026-09-21",
        "- Bob Officer, Sell: 1 print, $5,000",
        "- Ann Director, Sell: 1 print, $1,000"
    )]
    public async Task GetInsiderTransactions_TypeAndDateFilters_NarrowTheTotals(
        string transactionType,
        string fromDate,
        params string[] insiders
    )
    {
        var answer = await Ask(
            [
                Print(_ann, 100, 10m),
                Print(_ann, 100, 10m, Day.AddDays(-30)),
                Print(_ann, 100, 30m, code: TransactionCode.Purchase),
                Print(_bob, 100, 50m),
            ],
            transactionType: transactionType,
            fromDate: fromDate
        );

        Lines(answer, InsidersHeading).Should().Equal(insiders);
    }

    [Fact]
    public async Task GetInsiderTransactions_MoreLinesThanTheBound_KeepsTheNewestAndLargestAndSaysHowMany()
    {
        var owners = Enumerable
            .Range(1, 13)
            .Select(i => Owner($"Insider {i:00}", $"00000001{i:00}"))
            .ToList();
        // Insider 13 sold most, on the oldest day.
        var prints = owners
            .SelectMany(
                (owner, i) =>
                    new[]
                    {
                        Print(owner, 100 * (i + 1), 10m, Day.AddDays(-i)),
                        Print(owner, 100 * (i + 1), 10m, Day.AddDays(-i)),
                    }
            )
            .ToList();

        var answer = await Ask(prints);

        var days = Lines(answer, DaysHeading);
        days.Should().HaveCount(11);
        days[0].Should().StartWith("- 2026-09-21, Insider 01,");
        days[^1]
            .Should()
            .Be(
                "- 3 more, older or smaller; narrow with fromDate/toDate, insiderName or transactionType to see them."
            );
        var insiders = Lines(answer, InsidersHeading);
        insiders.Should().HaveCount(11);
        insiders[0].Should().Be("- Insider 13, Sell: 2 prints, $26,000");
        insiders[^1].Should().StartWith("- 3 more, smaller by value; narrow with");
    }
}
