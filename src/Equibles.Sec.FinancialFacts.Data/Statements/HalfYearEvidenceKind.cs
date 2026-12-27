namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What a figure tells <see cref="HalfYearReporting"/> about the report that states it.</summary>
public enum HalfYearEvidenceKind
{
    /// <summary>Revenue, or a bank's net interest income.</summary>
    Income,

    /// <summary>Net, pretax or operating profit: a report that states a quarter of it reports quarters.</summary>
    Profit,

    /// <summary>A result of discontinued operations other than zero.</summary>
    DiscontinuedOperations,
}
