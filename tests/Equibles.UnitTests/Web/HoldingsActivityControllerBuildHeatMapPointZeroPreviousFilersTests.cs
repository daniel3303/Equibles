using System.Reflection;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories.Models;
using Equibles.Web.Controllers;
using Equibles.Web.ViewModels.Holdings;

namespace Equibles.UnitTests.Web;

public class HoldingsActivityControllerBuildHeatMapPointZeroPreviousFilersTests
{
    // Retention = share of PRIOR-quarter filers not sold out, dividing by
    // PreviousFilerCount. For a stock with no prior filers there is no base to
    // retain, so the documented guard yields 0 — never a divide-by-zero. The
    // existing score pin only exercises PreviousFilerCount > 0; this pins the
    // == 0 guard, which a dropped check would turn into -Infinity (soldOut/0).
    [Fact]
    public void BuildHeatMapPoint_ZeroPreviousFilersWithSoldOuts_RetentionIsZeroNotNegativeInfinity()
    {
        var method = typeof(HoldingsActivityController).GetMethod(
            "BuildHeatMapPoint",
            BindingFlags.NonPublic | BindingFlags.Static
        );

        var activity = new MarketWideStockActivity
        {
            CommonStockId = Guid.NewGuid(),
            CurrentFilerCount = 10,
            PreviousFilerCount = 0,
            CurrentValue = 1_000_000,
        };

        var churn = new MarketWideStockChurn
        {
            CommonStockId = activity.CommonStockId,
            NewFilerCount = 10,
            SoldOutFilerCount = 5,
        };

        var point = (HeatMapPoint)
            method!.Invoke(
                null,
                [activity, churn, 1000, new Dictionary<RankedSecurity, RankedSecurityLabel>()]
            );

        point.RetentionPct.Should().Be(0.0);
    }
}
