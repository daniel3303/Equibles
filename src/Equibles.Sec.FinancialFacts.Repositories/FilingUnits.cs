using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// The rows that tell a filing's own currency (<see cref="SeriesUnits"/>) to a reader that holds one period of an alias.
/// </summary>
public static class FilingUnits
{
    /// <summary>
    /// The consolidated rows of each filing that states one of <paramref name="facts"/> in two units, for the facts'
    /// fiscal years, or <paramref name="facts"/> themselves where none does. An alias can hold nothing else of the filer:
    /// Ingersoll Rand tags LongTermDebt only for 31 December 2021, in euros and in dollars. A row carries only its
    /// issuer, filing and unit.
    /// </summary>
    public static async Task<IReadOnlyCollection<FinancialFact>> Load(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<FinancialFact> facts,
        CancellationToken cancellationToken = default
    )
    {
        var ambiguous = facts
            .GroupBy(f => (f.EquityIssuerId, f.FinancialConceptId, f.AccessionNumber, f.PeriodEnd))
            .Where(g =>
                g.Key.AccessionNumber != null && g.Select(f => f.Unit).Distinct().Count() > 1
            )
            .SelectMany(g => g)
            .ToList();
        if (ambiguous.Count == 0)
            return facts;
        var issuers = ambiguous.Select(f => f.EquityIssuerId).Distinct().ToList();
        var years = ambiguous.Select(f => f.FiscalYear).Distinct().ToList();
        var filings = ambiguous.Select(f => f.AccessionNumber).Distinct().ToList();
        return await financialFactRepository
            .GetConsolidatedByIssuerIds(issuers)
            .Where(f => years.Contains(f.FiscalYear) && filings.Contains(f.AccessionNumber))
            .Select(f => new FinancialFact
            {
                EquityIssuerId = f.EquityIssuerId,
                AccessionNumber = f.AccessionNumber,
                Unit = f.Unit,
            })
            .ToListAsync(cancellationToken);
    }
}
