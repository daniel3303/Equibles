using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The rule's verdict on one number under one former symbol, with what led to it.</summary>
public sealed record CusipHandoverDecision
{
    public CusipHandoverOutcome Outcome { get; init; }

    public CusipHandoverReason Reason { get; init; }

    public CusipHandoverProof? Proof { get; init; }

    public string Path { get; init; }

    public DateOnly? FirstSettledOn { get; init; }

    public DateOnly? LastSettledOn { get; init; }

    public string NextCusip { get; init; }

    public DateOnly? NextStartsOn { get; init; }

    public CusipClassReading OldClass { get; init; }

    public CusipClassReading MainClass { get; init; }

    public DateOnly? BankruptcyOn { get; init; }

    /// <summary>The last day of the stretch once its 8-K items are known; null while they are not.</summary>
    public DateOnly? BankruptcyCheckedThrough { get; init; }

    public string FollowerCusip { get; init; }

    /// <summary>
    /// The verdict met an unread list of 8-K items, on this number or on one it leads through: the
    /// day from which reading the list and judging again can change it. Null when none was met.
    /// </summary>
    public DateOnly? BankruptcyListNeededFrom { get; init; }
}
