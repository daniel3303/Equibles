using Equibles.CommonStocks.Data;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.CorporateActions;

/// <summary>
/// Pins the second release of the chart-feed rename: rows are stored under the new name, and a row
/// the previous release stored under the legacy name during the rollout still reads as the chart feed.
/// </summary>
public class ChartFeedSourceConversionTests
{
    private static EquiblesFinancialDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .EnableServiceProviderCaching(false)
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
    }

    [Theory]
    [InlineData(CashDividendSource.ChartFeed, "ChartFeed")]
    [InlineData(CashDividendSource.EquiblesApi, "EquiblesApi")]
    public void DividendSources_AreStoredByName(CashDividendSource source, string stored)
    {
        ChartFeedSourceConversion
            .For(CashDividendSource.ChartFeed)
            .ConvertToProvider(source)
            .Should()
            .Be(stored);
    }

    [Theory]
    [InlineData(StockSplitSource.ChartFeed, "ChartFeed")]
    [InlineData(StockSplitSource.SecFiling, "SecFiling")]
    public void SplitSources_AreStoredByName(StockSplitSource source, string stored)
    {
        ChartFeedSourceConversion
            .For(StockSplitSource.ChartFeed)
            .ConvertToProvider(source)
            .Should()
            .Be(stored);
    }

    [Theory]
    [InlineData("Yahoo", CashDividendSource.ChartFeed)]
    [InlineData("ChartFeed", CashDividendSource.ChartFeed)]
    [InlineData("Manual", CashDividendSource.Manual)]
    [InlineData("External", CashDividendSource.External)]
    [InlineData("EquiblesApi", CashDividendSource.EquiblesApi)]
    public void DividendSources_ReadUnderEitherName(string stored, CashDividendSource expected)
    {
        ChartFeedSourceConversion.Read(stored, CashDividendSource.ChartFeed).Should().Be(expected);
    }

    [Theory]
    [InlineData("Yahoo", StockSplitSource.ChartFeed)]
    [InlineData("ChartFeed", StockSplitSource.ChartFeed)]
    [InlineData("SecFiling", StockSplitSource.SecFiling)]
    [InlineData("Manual", StockSplitSource.Manual)]
    public void SplitSources_ReadUnderEitherName(string stored, StockSplitSource expected)
    {
        ChartFeedSourceConversion.Read(stored, StockSplitSource.ChartFeed).Should().Be(expected);
    }

    // The ordinal is the capture precedence, so the renamed member must stay the lowest.
    [Fact]
    public void ChartFeed_KeepsTheLowestSplitPrecedence()
    {
        Enum.GetValues<StockSplitSource>().Min().Should().Be(StockSplitSource.ChartFeed);
    }

    [Fact]
    public void AFilterOnChartFeed_MatchesTheNewName()
    {
        using var ctx = CreateContext();

        var dividends = ctx.Set<CashDividend>()
            .Where(dividend => dividend.Source == CashDividendSource.ChartFeed)
            .ToQueryString();
        var splits = ctx.Set<StockSplit>()
            .Where(split => split.Source == StockSplitSource.ChartFeed)
            .ToQueryString();

        dividends.Should().Contain("'ChartFeed'").And.NotContain("'Yahoo'");
        splits.Should().Contain("'ChartFeed'").And.NotContain("'Yahoo'");
    }
}
