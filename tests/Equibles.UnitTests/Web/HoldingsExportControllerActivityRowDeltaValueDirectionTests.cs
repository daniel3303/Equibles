using System.Reflection;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories.Models;
using Equibles.Web.Controllers;

namespace Equibles.UnitTests.Web;

/// <summary>
/// ActivityRow computes DeltaValue inline as CurrentValue - PreviousValue
/// (column 8). The sibling test pins DeltaShares (column 7) but DeltaValue
/// is unpinned — a refactor that swaps the subtraction operands on the
/// value column would silently invert every buy/sell dollar delta in the
/// Activity CSV export without failing any existing test.
/// </summary>
public class HoldingsExportControllerActivityRowDeltaValueDirectionTests
{
    [Fact]
    public void ActivityRow_BuyWithCurrentValueGreaterThanPrevious_DeltaValueIsPositive()
    {
        var stockId = Guid.NewGuid();
        var activity = new MarketWideStockActivity
        {
            CommonStockId = stockId,
            CurrentShares = 1000,
            PreviousShares = 400,
            CurrentValue = 10_000,
            PreviousValue = 4_000,
            CurrentFilerCount = 5,
            PreviousFilerCount = 3,
        };

        var labels = new Dictionary<RankedSecurity, RankedSecurityLabel>
        {
            [new(stockId, null)] = new("AAPL", "Apple Inc."),
        };

        var activityRow = typeof(HoldingsExportController).GetMethod(
            "ActivityRow",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        var result = (string[])
            activityRow.Invoke(
                null,
                ["TopBuys", activity, new DateOnly(2024, 12, 31), new DateOnly(2024, 9, 30), labels]
            );

        // Column 8 = DeltaValue = 10_000 - 4_000 = 6_000
        result[8].Should().Be("6000");
    }
}
