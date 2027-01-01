namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>An open batch of conversions that one replay will follow.</summary>
/// <param name="Cause">What it converts, as its opener named it.</param>
/// <param name="ExpiresAt">When it stops holding anything unless a pass renews it.</param>
public sealed record CusipConversionBatch(
    Guid Id,
    string Cause,
    DateTime StartedAt,
    DateTime ExpiresAt,
    CusipConversionBatchCounts Counts
);
