namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What the company's own year-end release says of a fourth quarter read as first filed
/// (<see cref="FirstFiledReleaseChecks"/>). It decides only whether that reading is added, or labels a figure:
/// the figure a reader shows without the check stays, whatever a release says.
/// </summary>
public enum FirstFiledReleaseOutcome
{
    /// <summary>Neither added nor labelled: the reader was given no store of releases, so no quarter can be checked.</summary>
    NoReleaseStore,

    /// <summary>Neither added nor labelled: the release lane has not looked this year up yet.</summary>
    NotLookedUp,

    /// <summary>Neither added nor labelled: a release states another figure for the quarter or for the year.</summary>
    Disagrees,

    /// <summary>Added, or labelled: the release's total revenue is the quarter's and the year's, as far as it prints them.</summary>
    Agrees,

    /// <summary>The releases state no total revenue for the quarter in its currency, or none is stored; the host decides (<see cref="FirstFiledReleaseChecks.ShowsUnchecked"/>).</summary>
    Unchecked,
}
