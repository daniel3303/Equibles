namespace Equibles.DelayedTrades.BusinessLogic.SessionResults;

// What one repair pass of one market did: the dates it asked, the dates it marked, and why it stopped early, if it did.
public sealed record SessionResultsRepairPass(int Requested, int Marked, string Error)
{
    public static readonly SessionResultsRepairPass Idle = new(0, 0, null);
}
