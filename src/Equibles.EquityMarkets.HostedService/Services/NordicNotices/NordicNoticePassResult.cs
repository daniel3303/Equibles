namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// What one pass over a market changed, and what it could not explain or finish, each named by ISIN with its reason.
public sealed class NordicNoticePassResult
{
    public int Admitted { get; set; }
    public int Withdrawn { get; set; }
    public int Renamed { get; set; }

    // Lines that trade on under a new ISIN, each stored in the same write that ended the old one.
    public int Renumbered { get; set; }

    // Notices whose event is not applied yet, or never can be as stated.
    public List<string> Pending { get; } = [];

    // Shares the register shows starting on a board, or ending on one, that no notice and no line explains.
    public List<string> UnexplainedStarts { get; } = [];
    public List<string> UnexplainedEnds { get; } = [];
}
