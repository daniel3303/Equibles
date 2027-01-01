namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What a batch has converted since it began, not in its last pass alone.</summary>
/// <param name="FilingsOwed">The filings that name its numbers, which its opener counts.</param>
public sealed record CusipConversionBatchCounts(int Issuers, int Numbers, int FilingsOwed);
