using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What one filing states about an exchange of shares, and what it was read for.</summary>
/// <param name="PredecessorCik">The registrant whose shares they were.</param>
/// <param name="OldClassKey">Their class as <see cref="CusipClassKey"/> writes it.</param>
/// <param name="LastSettledOn">The last day of the number.</param>
public sealed record ReorgExchangeFiling(
    string PredecessorCik,
    string OldClassKey,
    DateOnly LastSettledOn,
    ReorgExchangeStatus Status
);
