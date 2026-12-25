using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Registered by a host whose surfaces all show the fourth quarter of a restated revenue year as first
/// filed, and say so (<see cref="FirstFiledFourthQuarter"/>); without it every reader answers as before.
/// Explicit, never registered by a module or by assembly scanning, so a host does not show the quarter on
/// one surface while another withholds it.
/// </summary>
/// <remarks>
/// Each quarter is checked against the company's own release before it shows
/// (<see cref="FirstFiledReleaseChecks"/>), so the host also has to register
/// <see cref="ReleaseStatedRevenueRepository"/> and run the release lane that fills it. A tool built without
/// that repository shows no such quarter (<see cref="FirstFiledReleaseOutcome.NoReleaseStore"/>), and a year
/// the lane has not reached yet shows none either (<see cref="FirstFiledReleaseOutcome.NotLookedUp"/>). A quarter
/// a reader shows at the same figure without the registration is only labelled: it stays unless a release
/// contradicts it.
/// </remarks>
/// <param name="ShowsUnchecked">Whether a quarter whose release states no total revenue, or of which no release is stored, is shown and marked. Off, it stays blank.</param>
public sealed record AsFirstFiledRevenueQuarterOptIn(bool ShowsUnchecked = false);
