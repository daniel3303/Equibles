using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Holdings;

public class HeldShareTotalsTests
{
    [Fact]
    public void PercentOfOutright_StockWithManyOptions_DividesByTheSharesHeldOutright()
    {
        (long Shares, OptionType? Option)[] rows =
        [
            (600, null),
            (200, null),
            (5_000, OptionType.Call),
            (4_200, OptionType.Put),
        ];

        var totals = HeldShareTotals.Of(rows, row => row.Shares, row => row.Option);

        totals.Should().Be(new HeldShareTotals(10_000, 5_000, 4_200));
        totals.OutrightShares.Should().Be(800);
        rows.Select(row => totals.PercentOfOutright(row.Shares, row.Option))
            .Should()
            .Equal(75d, 25d, null, null);
    }

    [Theory]
    [InlineData(300, 0)]
    [InlineData(0, 0)]
    public void PercentOfOutright_NothingHeldOutright_IsNullOnEveryRow(long calls, long shares)
    {
        var totals = new HeldShareTotals(calls + shares, calls, 0);

        totals.PercentOfOutright(calls, OptionType.Call).Should().BeNull();
        totals.PercentOfOutright(shares, null).Should().BeNull();
    }
}
