using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Tells a filing's own currency (<see cref="SeriesUnits"/>) to a reader that holds one period of an alias.
/// </summary>
public static class FilingUnits
{
    /// <summary>
    /// The units of the filings that state one of <paramref name="facts"/> in two units, by issuer. All their
    /// consolidated rows count, as the alias can hold nothing else of the filer and a filer can translate a whole year:
    /// Ingersoll Rand tags LongTermDebt only for 31 December 2021, in euros and in dollars.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, SeriesUnits>> Load(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<FinancialFact> facts,
        CancellationToken cancellationToken = default
    )
    {
        var ambiguous = facts
            // By rank: a figure that takes another tag's place meets that tag's figure in the other currency.
            .GroupBy(f => (f.EquityIssuerId, f.AliasRankConceptId, f.AccessionNumber, f.PeriodEnd))
            .Where(g =>
                g.Key.AccessionNumber != null && g.Select(f => f.Unit).Distinct().Count() > 1
            )
            .Select(g => g.Key)
            .ToList();
        if (ambiguous.Count == 0)
            return new Dictionary<Guid, SeriesUnits>();
        var issuers = ambiguous.Select(key => key.EquityIssuerId).Distinct().ToList();
        var filings = ambiguous.Select(key => key.AccessionNumber).Distinct().ToList();
        var counts = await financialFactRepository
            .GetByIssuerIds(issuers)
            .Where(f => f.DimensionsKey == "" && filings.Contains(f.AccessionNumber))
            .GroupBy(f => new
            {
                f.EquityIssuerId,
                f.AccessionNumber,
                f.Unit,
            })
            .Select(g => new
            {
                g.Key.EquityIssuerId,
                g.Key.AccessionNumber,
                g.Key.Unit,
                Rows = g.Count(),
            })
            .ToListAsync(cancellationToken);
        return counts
            .GroupBy(c => c.EquityIssuerId)
            .ToDictionary(
                g => g.Key,
                g => new SeriesUnits(g.Select(c => (c.AccessionNumber, c.Unit, c.Rows)).ToList())
            );
    }
}
