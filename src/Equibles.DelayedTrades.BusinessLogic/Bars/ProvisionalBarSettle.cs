namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// The session's bars that were inserted provisionally, by price id, as one settle of it finds them, and whether the
// file being settled is the venue's own previous-session file.
public sealed record ProvisionalBarSettle(
    string MarketCode,
    IReadOnlySet<Guid> PriceIds,
    bool IsAuthoritative
);
