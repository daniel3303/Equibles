using System.Threading.Tasks;
using Equibles.Cboe.Data;
using Equibles.Cboe.Data.Models;
using Equibles.Cboe.Mcp.Captures;
using Equibles.Cboe.Mcp.Tools;
using Equibles.Cboe.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Cboe;

// GetVixHistory's interval parameter: daily keeps the existing contract, weekly and monthly roll
// the stored candles up so a long history fits in one small answer, and anything else is refused.
public class CboeToolsVixIntervalTests
{
    private static readonly InMemoryDatabaseRoot Root = new();

    [Fact]
    public async Task GetVixHistory_Weekly_RollsUpEachIsoWeek()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>()
            .AddRange(
                // Week of Monday 2026-11-09, then the week of Monday 2026-11-16.
                Day(new DateOnly(2026, 11, 9), open: 18m, high: 19m, low: 17m, close: 18.5m),
                Day(new DateOnly(2026, 11, 13), open: 19m, high: 24m, low: 16m, close: 22.25m),
                Day(new DateOnly(2026, 11, 16), open: 22m, high: 23m, low: 21m, close: 22.91m)
            );
        await ctx.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var text = await NewTools(ctx)
            .GetVixHistory("2026-11-09", "2026-11-22", interval: "weekly");

        text.Should().Contain("CBOE Volatility Index (VIX), weekly:");
        text.Should().Contain("| Date | Week of | Open | High | Low | Close |");
        text.Should().Contain("| 2026-11-13 | 2026-11-09 | 18.00 | 24.00 | 16.00 | 22.25 |");
        // The week of 2026-11-16 has no row after Monday stored, so it is not settled yet.
        text.Should().Contain("| 2026-11-16* | 2026-11-16 | 22.00 | 23.00 | 21.00 | 22.91 |");
        text.Should().NotContain("2026-11-09 | 2026-11-09");
        scope.Get<VixHistoryCapture>().Should().BeNull();
    }

    [Fact]
    public async Task GetVixHistory_Monthly_KeepsTheNewestBarsAndNotesTheCut()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>()
            .AddRange(
                Day(new DateOnly(2026, 8, 3), 15m, 16m, 14m, 15m),
                Day(new DateOnly(2026, 9, 1), 16m, 17m, 15m, 16m),
                Day(new DateOnly(2026, 10, 1), 17m, 18m, 16m, 17m)
            );
        await ctx.SaveChangesAsync();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-08-01", "2026-10-31", maxResults: 2, interval: "monthly");

        text.Should().Contain("| Month |");
        text.Should().Contain("| 2026-09 |");
        text.Should().Contain("| 2026-10 |");
        text.Should().NotContain("| 2026-08 |");
        text.Should().Contain("_Showing the newest 2 of 3 records in the range");
    }

    [Fact]
    public async Task GetVixHistory_AWindowCuttingAMonth_MarksThatBarPartial()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>().Add(Day(new DateOnly(2026, 9, 15), 16m, 17m, 15m, 16m));
        await ctx.SaveChangesAsync();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-09-10", "2026-09-30", interval: "monthly");

        text.Should().Contain("| 2026-09-15* | 2026-09 |");
        text.Should().Contain("_* The date range covers only part of this period");
    }

    [Fact]
    public async Task GetVixHistory_Weekly_ASaturdayCallBeforeFridaysRowIsStored_MarksTheWeekPartial()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>()
            .AddRange(
                Day(new DateOnly(2026, 12, 14), 16m, 17m, 15m, 16.5m),
                Day(new DateOnly(2026, 12, 17), 17m, 18m, 16m, 17.5m)
            );
        await ctx.SaveChangesAsync();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-12-14", "2026-12-19", interval: "weekly");

        text.Should().Contain("| 2026-12-17* | 2026-12-14 |");
        text.Should().Contain("or its last session is not stored yet");
    }

    [Fact]
    public async Task GetVixHistory_Weekly_ANewerSessionOutsideTheRange_SettlesTheWeek()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>()
            .AddRange(
                Day(new DateOnly(2026, 12, 14), 16m, 17m, 15m, 16.5m),
                Day(new DateOnly(2026, 12, 18), 17m, 18m, 16m, 17.5m),
                Day(new DateOnly(2026, 12, 21), 18m, 19m, 17m, 18.5m)
            );
        await ctx.SaveChangesAsync();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-12-14", "2026-12-18", interval: "weekly");

        text.Should().Contain("| 2026-12-18 | 2026-12-14 |");
        text.Should().NotContain("*");
    }

    [Fact]
    public async Task GetVixHistory_Daily_IsTheDefaultAndStillRecordsTheCapture()
    {
        await using var ctx = NewContext();
        ctx.Set<CboeVixDaily>().Add(Day(new DateOnly(2026, 11, 16), 22m, 23m, 21m, 22.91m));
        await ctx.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var text = await NewTools(ctx).GetVixHistory("2026-11-01", "2026-11-30");

        text.Should().Contain("| Date | Open | High | Low | Close |");
        text.Should().NotContain("Week of");
        scope.Get<VixHistoryCapture>().Should().NotBeNull();
    }

    [Fact]
    public async Task GetVixHistory_UnknownInterval_IsRefused()
    {
        await using var ctx = NewContext();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-11-01", "2026-11-30", interval: "hourly");

        text.Should().Be("Invalid interval 'hourly'. Use daily, weekly or monthly.");
    }

    [Fact]
    public async Task GetVixHistory_Weekly_EmptyRange_SaysSo()
    {
        await using var ctx = NewContext();

        var text = await NewTools(ctx)
            .GetVixHistory("2026-11-01", "2026-11-30", interval: "weekly");

        text.Should().Be("No VIX data found in the specified date range.");
    }

    private static CboeVixDaily Day(
        DateOnly date,
        decimal open,
        decimal high,
        decimal low,
        decimal close
    ) =>
        new()
        {
            Date = date,
            Open = open,
            High = high,
            Low = low,
            Close = close,
        };

    private static CboeTools NewTools(EquiblesFinancialDbContext ctx) =>
        new(
            new CboePutCallRatioRepository(ctx),
            new CboeVixDailyRepository(ctx),
            new ErrorManager(null),
            NullLogger<CboeTools>.Instance
        );

    private static EquiblesFinancialDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), Root)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CboeModuleConfiguration() }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }
}
