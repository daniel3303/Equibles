using System.Text.RegularExpressions;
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
/// Pins GetInsiderTransactions' whole-day pages: whether a caller pages by the offset each answer
/// states or by a fixed step, every transaction shows exactly once and every trade day on one page,
/// whole; only a day longer than a page can finish runs across pages, and the answer says so.
/// </summary>
public class InsiderTradingToolsWholeDayPagingTests
{
    private static readonly Regex StatedOffset = new(@"pass offset=(\d+) to continue");

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var ctx = new EquiblesFinancialDbContext(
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

    // Seeds one sale per row, newest day first, each day its own filing; a row's share count is
    // its place in the history plus one, so a page's rows name which transactions it showed.
    private static async Task<List<DateOnly>> Seed(EquiblesFinancialDbContext db, int[] daySizes)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NVDA",
            Name: "NVIDIA Corp",
            Cik: "0001045810"
        );
        var owner = new InsiderOwner
        {
            OwnerCik = "0001197649",
            Name = "Huang Jen Hsun",
            IsDirector = true,
        };
        db.AddRange(stock, owner);
        var history = new List<DateOnly>();
        var day = new DateOnly(2026, 12, 2);
        foreach (var size in daySizes)
        {
            for (var order = 0; order < size; order++)
            {
                history.Add(day);
                db.Add(
                    new InsiderTransaction
                    {
                        EquityIssuerId = stock.Id,
                        InsiderOwnerId = owner.Id,
                        InsiderOwner = owner,
                        TransactionDate = day,
                        FilingDate = day.AddDays(2),
                        TransactionCode = TransactionCode.Sale,
                        AcquiredDisposed = AcquiredDisposed.Disposed,
                        Shares = history.Count,
                        PricePerShare = 100m,
                        SharesOwnedAfter = 1_000_000,
                        OwnershipNature = OwnershipNature.Direct,
                        SecurityTitle = "Common Stock",
                        AccessionNumber = $"acc-{day:yyyyMMdd}",
                        TransactionOrder = order,
                    }
                );
            }
            day = day.AddDays(-1);
        }
        await db.SaveChangesAsync();
        return history;
    }

    // Pages from the top by the offset each answer states, or by a fixed step, and returns each
    // page's rows; a page asked inside a day an earlier page finished holds none.
    private static async Task<List<IReadOnlyList<InsiderTransactionRow>>> Walk(
        InsiderTradingTools sut,
        int total,
        int size,
        int? step
    )
    {
        var pages = new List<IReadOnlyList<InsiderTransactionRow>>();
        var offset = 0;
        while (offset < total)
        {
            using var scope = McpResultCapture.Begin();
            var answer = await sut.GetInsiderTransactions("NVDA", maxResults: size, offset: offset);
            pages.Add(scope.Get<InsiderTransactionsCapture>()?.Rows ?? []);
            var stated = StatedOffset.Match(answer);
            if (step is { } fixedStep)
            {
                offset += fixedStep;
                continue;
            }
            if (!stated.Success)
                break;
            var next = int.Parse(stated.Groups[1].Value);
            next.Should().BeGreaterThan(offset);
            offset = next;
        }
        return pages;
    }

    private static void EveryTransactionOnceAndEveryDayWhole(
        List<DateOnly> history,
        List<IReadOnlyList<InsiderTransactionRow>> pages,
        int longestWholeDay = int.MaxValue
    )
    {
        pages
            .SelectMany(page => page.Select(row => (int)row.Shares))
            .Order()
            .Should()
            .Equal(Enumerable.Range(1, history.Count));
        var sizes = history.GroupBy(day => day).ToDictionary(day => day.Key, day => day.Count());
        var shownDays = pages.SelectMany(page =>
            page.GroupBy(row => row.Date).Where(day => sizes[day.Key] <= longestWholeDay)
        );
        foreach (var day in shownDays)
        {
            day.Count().Should().Be(sizes[day.Key], $"{day.Key} shows whole on its page");
        }
    }

    // NVIDIA's history has 2,646 matching rows and a trade day across rows 200 and 201, which a
    // fixed step of 200 cuts; a 120-row day makes a step of 50 land wholly inside a finished day.
    [Fact]
    public async Task GetInsiderTransactions_PagingByStatedOffsetsOrFixedSteps_ShowsEveryTransactionOnceInWholeDays()
    {
        int[] pattern = [1, 3, 2, 1, 7, 1, 1, 12, 2, 4, 1, 30, 1, 2, 5, 1, 1, 9];
        var sizes = new List<int>();
        for (var rows = 0; rows < 2_646; )
        {
            var size = sizes.Count == 60 ? 120 : pattern[sizes.Count % pattern.Length];
            size = Math.Min(size, 2_646 - rows);
            sizes.Add(size);
            rows += size;
        }
        await using var db = NewDb();
        var history = await Seed(db, [.. sizes]);
        history[199].Should().Be(history[200]);
        var sut = Sut(db);

        foreach (
            var (size, step) in new (int, int?)[] { (200, null), (200, 200), (50, 50), (50, null) }
        )
        {
            EveryTransactionOnceAndEveryDayWhole(
                history,
                await Walk(sut, history.Count, size, step)
            );
        }
    }

    [Fact]
    public async Task GetInsiderTransactions_DayLongerThanAPageCanFinish_RunsAcrossPagesAndSaysSo()
    {
        await using var db = NewDb();
        var history = await Seed(db, [3, 350, 4]);
        var sut = Sut(db);

        using (var first = McpResultCapture.Begin())
        {
            var answer = await sut.GetInsiderTransactions("NVDA", maxResults: 100);
            var capture = first.Get<InsiderTransactionsCapture>();
            (capture.Rows.Count, capture.StartsMidDay, capture.EndsMidDay)
                .Should()
                .Be((100, false, true));
            answer
                .Should()
                .Contain("2026-12-01 continues on the next")
                .And.Contain("pass offset=100");
        }
        using (var second = McpResultCapture.Begin())
        {
            var answer = await sut.GetInsiderTransactions("NVDA", maxResults: 100, offset: 100);
            var capture = second.Get<InsiderTransactionsCapture>();
            (capture.Offset, capture.Rows.Count, capture.StartsMidDay, capture.EndsMidDay)
                .Should()
                .Be((100, 253, true, false));
            answer
                .Should()
                .Contain("2026-12-01 began on an earlier page")
                .And.Contain("pass offset=353");
        }
        // Rows 201 to 300 lie inside the day the page asked at 100 finished.
        (await sut.GetInsiderTransactions("NVDA", maxResults: 100, offset: 200))
            .Should()
            .Contain(
                "_Rows 201-300 fall inside 2026-12-01, a trade day an earlier page shows whole; pass offset=353 to continue._"
            );

        foreach (var step in new int?[] { null, 100 })
        {
            EveryTransactionOnceAndEveryDayWhole(
                history,
                await Walk(sut, history.Count, 100, step),
                longestWholeDay: 200
            );
        }
    }

    [Fact]
    public async Task GetInsiderTransactions_OffsetInsideTheLastDayAPageFinished_SaysNoLaterTransactionsMatch()
    {
        await using var db = NewDb();
        await Seed(db, [2, 5]);
        var sut = Sut(db);

        using var scope = McpResultCapture.Begin();
        (await sut.GetInsiderTransactions("NVDA", maxResults: 3))
            .Should()
            .Contain("Showing transactions 1-7 of 7");
        scope.Get<InsiderTransactionsCapture>().Rows.Should().HaveCount(7);

        (await sut.GetInsiderTransactions("NVDA", maxResults: 3, offset: 3))
            .Should()
            .Contain(
                "_Rows 4-6 fall inside 2026-12-01, a trade day an earlier page shows whole; no later transactions match._"
            );
    }
}
