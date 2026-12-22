using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.UnitTests.InsiderTrading;

public class InsiderTradingQueryOrderExtensionsTests
{
    [Fact]
    public void OrderCurrentPositionFirst_LoadedRows_OrdersThemAsTheQueryDoes()
    {
        // Two values of every key, so each key decides some pairs and the row id decides the last ones.
        DateOnly[] days = [new(2026, 3, 2), new(2026, 3, 3)];
        string[] accessions = ["0000000000-26-000001", "0000000000-26-000002"];
        var rows = (
            from traded in days
            from filed in days
            from accession in accessions
            from order in new[] { 0, 1 }
            from id in new byte[] { 1, 2 }
            select new InsiderTransaction
            {
                Id = new Guid(id, 0, 0, new byte[8]),
                TransactionDate = traded,
                FilingDate = filed,
                AccessionNumber = accession,
                TransactionOrder = order,
            }
        ).ToArray();
        new Random(7).Shuffle(rows);

        rows.OrderCurrentPositionFirst()
            .Should()
            .Equal(rows.AsQueryable().OrderCurrentPositionFirst());
    }
}
