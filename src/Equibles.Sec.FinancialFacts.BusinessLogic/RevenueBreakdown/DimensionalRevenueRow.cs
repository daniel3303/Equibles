namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>
/// One single-axis dimensional revenue (or segment income) fact, projected for the
/// revenue-breakdown selection. <paramref name="PeriodStart"/> keeps the exact duration
/// so a downstream ratio cannot join same-end/different-span facts;
/// <paramref name="FiscalYear"/> carries the filer's own period stamp for consumers that
/// label columns by fiscal year. <paramref name="ConceptRank"/> is the concept's position in
/// its alias (0 = preferred): one filing can tag a member under two revenue concepts of
/// different scope (IFRS revenue and contract-only revenue), and the lower rank wins.
/// </summary>
public sealed record DimensionalRevenueRow(
    string Axis,
    string Member,
    DateOnly PeriodEnd,
    decimal Value,
    string Unit,
    DateOnly FiledDate,
    DateOnly? PeriodStart = null,
    int FiscalYear = 0,
    int ConceptRank = 0
)
{
    /// <summary>Whether the reported dimensions carry the operating-segments qualifier, if known.</summary>
    public bool? IsOperatingSegmentsQualified { get; init; }

    internal bool IsCrossCutRollup { get; init; }

    public Guid[] DocumentIds { get; init; }
}
