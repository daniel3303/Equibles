namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What the company's own year-end release says of a fourth quarter read as first filed
/// (<see cref="FirstFiledReleaseChecks"/>). Only <see cref="Agrees"/> shows the quarter by itself; where the reader
/// shows the same figure without the check, only <see cref="Disagrees"/> takes it away.
/// </summary>
public enum FirstFiledReleaseOutcome
{
    /// <summary>Blank: the reader was given no store of releases, so no quarter can be checked.</summary>
    NoReleaseStore,

    /// <summary>Blank: the release lane has not looked this year up yet.</summary>
    NotLookedUp,

    /// <summary>Blank: a release states another figure for the quarter or for the year.</summary>
    Disagrees,

    /// <summary>Shown: the release's total revenue is the quarter's and the year's, as far as it prints them.</summary>
    Agrees,

    /// <summary>The releases state no total revenue for the quarter, or none is stored; the host decides (<see cref="FirstFiledReleaseChecks.ShowsUnchecked"/>).</summary>
    Unchecked,
}
