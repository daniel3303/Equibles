using Equibles.CommonStocks.Data;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.CorporateActions;

/// <summary>
/// Pins the first release of the chart-feed rename: stored rows keep the legacy name, so a release
/// that still parses it reads every row this one writes, and this one reads rows stored under
/// either name.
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

    [Fact]
    public void ChartFeed_IsStoredUnderTheLegacyName()
    {
        ChartFeedSourceConversion
            .Write(CashDividendSource.ChartFeed, CashDividendSource.ChartFeed)
            .Should()
            .Be(ChartFeedSourceConversion.LegacyName);
        ChartFeedSourceConversion
            .Write(StockSplitSource.ChartFeed, StockSplitSource.ChartFeed)
            .Should()
            .Be(ChartFeedSourceConversion.LegacyName);
    }

    [Fact]
    public void OtherSources_AreStoredByName()
    {
        ChartFeedSourceConversion
            .Write(CashDividendSource.EquiblesApi, CashDividendSource.ChartFeed)
            .Should()
            .Be("EquiblesApi");
        ChartFeedSourceConversion
            .Write(StockSplitSource.SecFiling, StockSplitSource.ChartFeed)
            .Should()
            .Be("SecFiling");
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
    public void AFilterOnChartFeed_MatchesTheStoredLegacyName()
    {
        using var ctx = CreateContext();

        var dividends = ctx.Set<CashDividend>()
            .Where(dividend => dividend.Source == CashDividendSource.ChartFeed)
            .ToQueryString();
        var splits = ctx.Set<StockSplit>()
            .Where(split => split.Source == StockSplitSource.ChartFeed)
            .ToQueryString();

        dividends.Should().Contain("'Yahoo'").And.NotContain("'ChartFeed'");
        splits.Should().Contain("'Yahoo'").And.NotContain("'ChartFeed'");
    }
}
