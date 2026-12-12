namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// What one retired-line pass of one market did: the venue pages it asked, the lines it stored and the lines it refused
// (both marked), and why it stopped early, if it did.
public sealed record RetiredLinePass(int Requested, int Stored, int Refused, string Error)
{
    public static readonly RetiredLinePass Idle = new(0, 0, 0, null);
}
