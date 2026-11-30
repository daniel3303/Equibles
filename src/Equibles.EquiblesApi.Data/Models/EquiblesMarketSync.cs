namespace Equibles.EquiblesApi.Data.Models;

// Where this install's whole-market sync of US listings stands; the install keeps one row at most.
public class EquiblesMarketSync
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // The last session whose market file is stored, and the last day whose price adjustments were read.
    public DateOnly? BarsReadThrough { get; set; }
    public DateOnly? AdjustmentsReadThrough { get; set; }

    // The requests spent on BudgetDay (UTC), kept across restarts so the daily budget holds.
    public DateOnly? BudgetDay { get; set; }
    public int RequestsSpent { get; set; }
}
