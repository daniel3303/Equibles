using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The lines of a bank's noninterest income that it tags as revenue, and whether its filings show that noninterest
/// income holds one. A <c>Revenues</c> figure is a total on some basis, whatever its size, and never such a line.
/// </summary>
internal sealed class BankFeeLines(
    IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
    IReadOnlyCollection<FinancialFact> interest,
    IReadOnlyCollection<FinancialFact> other
)
{
    private readonly ILookup<(RevenueFiling, DateOnly, string), decimal> _interest = ByFiling(
        interest
    );
    private readonly ILookup<(RevenueFiling, DateOnly, string), decimal> _other = ByFiling(other);

    public bool IsLine(FinancialFact fact) =>
        concepts.GetValueOrDefault(fact.FinancialConceptId)
            is {
                Taxonomy: FactTaxonomy.UsGaap,
                Tag: "RevenueFromContractWithCustomerExcludingAssessedTax"
                    or "RevenueFromContractWithCustomerIncludingAssessedTax"
                    or "RealEstateRevenueNet"
            };

    /// <summary>
    /// True when some filing states the line for the period inside its own noninterest income, beside its net
    /// interest income. A later filing that repeats the line without them, or dates it a day apart, takes nothing back.
    /// </summary>
    /// <param name="filed">The filer's revenue figures as filed.</param>
    public bool AreInside(IReadOnlyCollection<FinancialFact> filed, FinancialFact shown) =>
        shown.Value > 0m
        && filed.Any(line =>
            IsLine(line)
            && RevenuePeriod.Of(line).IsSamePeriodAs(RevenuePeriod.Of(shown))
            && line.Value > 0m
            && _interest[Key(line)].Distinct().ToList() is [> 0m]
            && _other[Key(line)].Distinct().ToList() is [var amount]
            && amount >= Math.Max(line.Value, shown.Value)
        );

    private static ILookup<(RevenueFiling, DateOnly, string), decimal> ByFiling(
        IEnumerable<FinancialFact> facts
    ) => facts.Where(FiledBankRevenue.IsFiled).ToLookup(Key, f => f.Value);

    private static (RevenueFiling Filing, DateOnly Filed, string Form) Key(FinancialFact fact)
    {
        RevenueFiling.TryOf(fact, out var filing);
        return (filing, fact.FiledDate, fact.Form.Value);
    }
}
