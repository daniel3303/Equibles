using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>A stored fact as one filed version of its period, for <see cref="FilingVintage"/>.</summary>
public sealed record FiledFactVersion(FinancialFact Fact) : IFiledPeriod
{
    public DateOnly PeriodStart => Fact.PeriodStart;
    public DateOnly PeriodEnd => Fact.PeriodEnd;
    public decimal Value => Fact.Value;
    public DateOnly FiledDate => Fact.FiledDate;
    public int SourceRank =>
        FinancialFactSourcePriority.Rank(Fact.Form, Fact.PeriodStart, Fact.PeriodEnd);
    public string AccessionNumber => Fact.AccessionNumber;
    public bool IsOriginalAnnualReport =>
        FinancialFactSourcePriority.IsOriginalAnnualReport(Fact.Form);
}
