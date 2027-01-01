using System.Reflection;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories.Models;
using Equibles.Web.Controllers;

namespace Equibles.UnitTests.Web;

public class HoldingsExportControllerChurnRowColumnOrderTests
{
    // The Activity CSV header declares: ..., NewFilerCount(col 9), SoldOutFilerCount(col 10).
    // ChurnRow's last two emit calls populate exactly those columns; a refactor that
    // swaps the order of `Format(NewFilerCount)` and `Format(SoldOutFilerCount)` — easy
    // to do, since both are `(long)`-cast `int` properties — would silently mislabel
    // every "new positions" / "sold-out positions" board in the analyst export.
    // Pin distinct values so the swap is observably wrong on column 9 alone.
    [Fact]
    public void ChurnRow_PopulatesNewFilerCountInColumn9AndSoldOutFilerCountInColumn10()
    {
        var stockId = Guid.NewGuid();
        var churn = new MarketWideStockChurn
        {
            CommonStockId = stockId,
            NewFilerCount = 42,
            SoldOutFilerCount = 99,
        };

        var labels = new Dictionary<RankedSecurity, RankedSecurityLabel>
        {
            [new(stockId, null)] = new("AAPL", "Apple Inc."),
        };

        var churnRow = typeof(HoldingsExportController).GetMethod(
            "ChurnRow",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        var result = (string[])
            churnRow.Invoke(
                null,
                [
                    "NewPositions",
                    churn,
                    new DateOnly(2024, 12, 31),
                    new DateOnly(2024, 9, 30),
                    labels,
                ]
            );

        result[9].Should().Be("42");
        result[10].Should().Be("99");
    }
}
