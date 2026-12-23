namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Registered by a host whose surfaces all read proven revenue totals (<see cref="RevenueTotalFacts"/>);
/// without it every reader keeps the figure under the alias's first tag. Explicit, never registered by a
/// module or by assembly scanning, so a host that serves these readers beside its own revenue figures does
/// not show two totals for one period, or a change between them, until it is ready.
/// </summary>
public sealed class RevenueTotalsOptIn;
