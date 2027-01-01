using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;

namespace Equibles.UnitTests.Holdings.Signals;

public class HolderSignalsFloatNoteTests
{
    private static readonly DateOnly Current = new(2026, 9, 30);
    private static readonly DateOnly Previous = new(2026, 6, 30);

    [Fact]
    public void RenderSignals_TheComparisonQuartersFloatIsWithheld_SaysWhy()
    {
        var withheld = Row(Previous);
        withheld.InsiderShares = null;
        withheld.FreeFloatUnavailableReason = FreeFloatUnavailableReason.InsiderHoldingsUnresolved;

        var text = Render(Row(Current), withheld, countsOnce: true);

        text.Should()
            .Contain(
                "No estimated free float for 2026-06-30: insiders may report the same shares more than once"
            );
    }

    [Theory]
    [InlineData(true, "each holding once")]
    // The quarter still shows the sum over insiders.
    [InlineData(false, "as each insider reports them")]
    public void RenderSignals_SaysHowTheQuarterCountsInsiders(bool countsOnce, string expected) =>
        Render(Row(Current), null, countsOnce).Should().Contain(expected);

    private static string Render(
        StockQuarterlyHolderSignals current,
        StockQuarterlyHolderSignals previous,
        bool countsOnce
    ) =>
        HolderSignalsTools.RenderSignals(
            "Acme (ACME)",
            new StockHolderSignalsView
            {
                Current = current,
                Previous = previous,
                CountsInsiderHoldingsOnce = countsOnce,
            },
            0
        );

    private static StockQuarterlyHolderSignals Row(DateOnly quarter) =>
        new()
        {
            ReportDate = quarter,
            Filers = 1,
            Shares = 100,
            SharesOutstanding = 1_000,
            SharesOutstandingAsOf = quarter,
            SharesOutstandingBasis = SharesOutstandingBasis.Consolidated,
            InsiderShares = 400,
        };
}
