namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Registered by a host whose surfaces all show the fourth quarter of a restated revenue year as first
/// filed, and say so (<see cref="Data.Statements.FirstFiledFourthQuarter"/>); without it every reader
/// answers as before. Explicit, never registered by a module or by assembly scanning, so a host does not
/// show the quarter on one surface while another withholds it.
/// </summary>
public sealed class AsFirstFiledRevenueQuarterOptIn;
