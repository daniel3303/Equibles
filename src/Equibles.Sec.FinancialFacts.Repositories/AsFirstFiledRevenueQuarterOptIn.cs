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
/// that repository neither adds nor labels one (<see cref="FirstFiledReleaseOutcome.NoReleaseStore"/>), and
/// neither does any tool in a year the lane has not reached yet (<see cref="FirstFiledReleaseOutcome.NotLookedUp"/>).
/// The registration only adds quarters or labels one: a figure a reader shows without it never goes blank and never
/// changes, also where a release states another (<see cref="FirstFiledReleaseChecks.TakesOver"/>).
/// </remarks>
/// <param name="ShowsUnchecked">Whether a quarter whose release states no total revenue, or of which no release is stored, is added, or labelled where the reader shows the same figure anyway. Off, the reader answers for such a quarter as without the registration.</param>
public sealed record AsFirstFiledRevenueQuarterOptIn(bool ShowsUnchecked = false);
