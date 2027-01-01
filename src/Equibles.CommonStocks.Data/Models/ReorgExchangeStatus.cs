namespace Equibles.CommonStocks.Data.Models;

/// <summary>What a filing says happened to the shares of the registrant before the issuer.</summary>
public enum ReorgExchangeStatus
{
    Unreadable = 0,

    /// <summary>Each old share became one new share, completed, and a second independent reading agrees.</summary>
    VerifiedOneForOne = 1,

    NotOneForOne = 2,

    /// <summary>The transaction is described and not completed.</summary>
    Proposed = 3,

    /// <summary>A spin-off or another distribution, which replaces no share.</summary>
    Distribution = 4,

    /// <summary>Two readings disagree.</summary>
    Disputed = 5,
}
