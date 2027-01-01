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

    /// <summary>
    /// One version per filed figure of one line. A proven total is read beside its own copy in the place
    /// of the tag it corrects (<see cref="RevenueTotals.Read"/>), and a figure a filing states once is
    /// one version of its period however often it is read.
    /// </summary>
    internal static List<FiledFactVersion> OnePerFigure(IEnumerable<FinancialFact> facts) =>
        facts
            .DistinctBy(f =>
                (
                    f.FinancialConceptId,
                    f.AccessionNumber,
                    f.FiledDate,
                    f.Form,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.Value
                )
            )
            .Select(f => new FiledFactVersion(f))
            .ToList();
}
