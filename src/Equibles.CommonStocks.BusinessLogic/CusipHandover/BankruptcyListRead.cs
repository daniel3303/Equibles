namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// A completed read of the issuer's 8-K items over a period. <see cref="ItemDates"/> holds the filing
/// dates of the 8-Ks in it that report Item 1.03 (bankruptcy or receivership).
/// </summary>
public sealed record BankruptcyListRead(
    DateOnly From,
    DateOnly Through,
    IReadOnlyCollection<DateOnly> ItemDates
);
