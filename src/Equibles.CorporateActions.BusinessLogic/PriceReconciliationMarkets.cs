namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// The markets a reconciler fetches price histories for: listings in one of <paramref name="CountryCodes"/> or on one of
/// <paramref name="MarketIdentifierCodes"/>. Another market's pending actions are never selected for it, since no fetch
/// of that reconciler can stamp them and each would take a slot of every cycle.
/// </summary>
public sealed record PriceReconciliationMarkets(
    IReadOnlyCollection<string> CountryCodes,
    IReadOnlyCollection<string> MarketIdentifierCodes
);
