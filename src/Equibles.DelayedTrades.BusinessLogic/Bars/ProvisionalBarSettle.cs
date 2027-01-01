namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// The session's bars that were inserted provisionally, by price id, as one settle of it finds them.
public sealed record ProvisionalBarSettle(string MarketCode, IReadOnlySet<Guid> PriceIds);
