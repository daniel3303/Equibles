using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings.Models;

/// <summary>One issuer's Form 3, 4 or 5 as <see cref="InsiderHoldings"/> reads it.</summary>
public sealed class InsiderHoldingsFiling
{
    /// <summary>The CIK of the reporting person the rows are stored under, without leading zeros.</summary>
    public string OwnerCik { get; init; }

    public string OwnerName { get; init; }

    /// <summary>
    /// What its original and amendments share (<see cref="InsiderFilingFamilies.KeyOf"/>): together
    /// they are one report. Null for a filing read alone.
    /// </summary>
    public string Family { get; init; }

    /// <summary>
    /// Every reporting person; null when the document was not read for them, which leaves the
    /// filing's holdings linked to no one but the stored owner.
    /// </summary>
    public IReadOnlyList<InsiderFilingOwner> ReportingOwners { get; init; }

    /// <summary>The notes on its holdings by footnote id; null when the document was not read.</summary>
    public IReadOnlyDictionary<string, string> Notes { get; init; }

    /// <summary>The filing's actual-share rows, every title included.</summary>
    public IReadOnlyList<InsiderTransaction> Rows { get; init; } = [];
}
