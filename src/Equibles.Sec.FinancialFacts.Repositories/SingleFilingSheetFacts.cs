using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Loads what <see cref="SingleFilingSheets"/> judges, so every reader of a balance sheet line, one line or a whole
/// statement, decides from the same totals which dates read one filing.
/// </summary>
public static class SingleFilingSheetFacts
{
    /// <param name="knownFacts">The fact repository, already limited to what was known on a day when the caller reads one.</param>
    /// <param name="date">The one date the caller reads, null for every date.</param>
    /// <param name="since">The oldest date the caller reads, for a reader of many companies at once.</param>
    public static async Task<SingleFilingSheets> Load(
        FinancialFactRepository knownFacts,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        DateOnly? date = null,
        DateOnly? since = null,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds.Count == 0)
            return SingleFilingSheets.None;

        var totals = SingleFilingSheets.TotalConcepts;
        var concepts = (
            await financialConceptRepository.Resolve(
                totals.Select(concept => concept.Taxonomy).Distinct().ToList(),
                totals.Select(concept => concept.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(concept => totals.Contains((concept.Taxonomy, concept.Tag)))
            .ToDictionary(concept => concept.Id);
        if (concepts.Count == 0)
            return SingleFilingSheets.None;

        var facts =
            issuerIds.Count == 1
                ? knownFacts.GetConsolidatedByIssuerId(issuerIds.First(), concepts.Values)
                : knownFacts.GetConsolidatedByIssuerIds(issuerIds, concepts.Values);
        // A figure read from a filing's statement table fills only what no structured source states, and not every
        // reader sees it, so it never decides which filing a date reads.
        var rows = await facts
            .Where(f =>
                f.PeriodStart == f.PeriodEnd
                && f.Form != StatementTableForms.SixK
                && f.Form != StatementTableForms.SixKa
                && (date == null || f.PeriodEnd == date)
                && (since == null || f.PeriodEnd >= since)
            )
            .Select(f => new
            {
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.PeriodEnd,
                f.Unit,
                f.Value,
                f.Form,
                f.FiledDate,
                f.AccessionNumber,
            })
            .ToListAsync(cancellationToken);
        return SingleFilingSheets.From(
            rows.Select(row => new StatedSheetTotal(
                row.EquityIssuerId,
                concepts[row.FinancialConceptId].Taxonomy,
                concepts[row.FinancialConceptId].Tag,
                row.PeriodEnd,
                row.Unit,
                row.Value,
                row.Form,
                row.FiledDate,
                row.AccessionNumber
            ))
        );
    }
}
