namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>One split of the share series a number belongs to, however many rows record it.</summary>
/// <param name="Ratio">New shares for each old one; null when it is not known.</param>
/// <param name="IsConfirmed">The company's own share counts moved by it.</param>
public sealed record LateCusipSplitEvent(DateOnly EffectiveDate, decimal? Ratio, bool IsConfirmed);
