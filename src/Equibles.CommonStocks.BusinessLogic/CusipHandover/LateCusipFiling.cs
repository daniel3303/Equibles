namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The shares one original 13F filing reports under a number, with their value as filed.</summary>
/// <param name="IsInDollars">Whether the filing states values in dollars; earlier ones state thousands.</param>
public sealed record LateCusipFiling(
    string Cusip,
    DateOnly ReportDate,
    string FilerCik,
    long Shares,
    long? FiledValue,
    bool IsInDollars
);
