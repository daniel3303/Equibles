namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The verified last trading day of one exact listing. <paramref name="RenamedTo"/> is set when the
/// company only changed ticker: the old line states no later close, but nothing ended for its holder.
/// </summary>
public sealed record BacktestListingEnd(
    string ListedTicker,
    DateOnly EndedOn,
    string RenamedTo = null
);
