namespace Equibles.EquiblesApi.Data.Models;

// The whole-market sync's daily request budget; the install keeps one row at most. Each market's position is an
// EquiblesMarketCursor.
public class EquiblesMarketSync
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The requests spent on BudgetDay (UTC), kept across restarts so the daily budget holds.
    public DateOnly? BudgetDay { get; set; }
    public int RequestsSpent { get; set; }
}
