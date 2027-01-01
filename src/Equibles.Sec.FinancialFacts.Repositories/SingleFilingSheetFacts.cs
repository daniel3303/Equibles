using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Loads what <see cref="SingleFilingSheets"/> judges, so every reader of a balance sheet line, one line or a whole
/// statement, decides from the same totals which dates read one filing.
/// </summary>
public static class SingleFilingSheetFacts
{
    /// <summary>
    /// None for a repository limited to what was known on a day: a dated read shows each line as its newest filing of
    /// that day stated it.
    /// </summary>
    /// <param name="date">The one date the caller reads, null for every date.</param>
    /// <param name="since">The oldest date the caller reads, for a reader of many companies at once.</param>
    /// <param name="otherLines">
    /// Balance sheet lines the caller reads beside the shared ones
    /// (<see cref="FinancialStatementConcepts.BalanceSheetConcepts"/>), never a disclosure of the notes.
    /// </param>
    public static async Task<SingleFilingSheets> Load(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IReadOnlyCollection<Guid> issuerIds,
        DateOnly? date = null,
        DateOnly? since = null,
        IReadOnlyCollection<ConceptKey> otherLines = null,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds.Count == 0 || financialFactRepository.IsKnownOnADay)
            return SingleFilingSheets.None;

        var totals = SingleFilingSheets.TotalConcepts;
        var lines = FinancialStatementConcepts.BalanceSheetConcepts;
        var known = (
            await financialConceptRepository.Resolve(
                totals.Concat(lines).Select(concept => concept.Taxonomy).Distinct().ToList(),
                totals.Concat(lines).Select(concept => concept.Tag).Distinct().ToList(),
                cancellationToken
            )
        );
        var concepts = known
            .Where(concept => totals.Contains((concept.Taxonomy, concept.Tag)))
            .ToDictionary(concept => concept.Id);
        if (concepts.Count == 0)
            return SingleFilingSheets.None;

        var facts =
            issuerIds.Count == 1
                ? financialFactRepository.GetConsolidatedByIssuerId(
                    issuerIds.First(),
                    concepts.Values
                )
                : financialFactRepository.GetConsolidatedByIssuerIds(issuerIds, concepts.Values);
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
            )),
            known
                .Where(concept => lines.Contains((concept.Taxonomy, concept.Tag)))
                .Concat(otherLines ?? [])
                .Select(concept => concept.Id)
                .ToHashSet()
        );
    }

    /// <summary>
    /// A period's balances with those the chosen filing states for the same date under another fiscal stamp, for a
    /// statement no flow dates: it is loaded by its stamp, while the filing can name the date after its own year. They
    /// take the period's stamp. The date is the one the balances end on already, so the anchor never moves.
    /// </summary>
    /// <param name="stamped">The facts loaded under the period's fiscal year.</param>
    /// <param name="sheets">The sheets of <paramref name="date"/>.</param>
    public static async Task<List<FinancialFact>> WithOtherStamps(
        FinancialFactRepository financialFactRepository,
        SingleFilingSheets sheets,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> stamped,
        DateOnly date,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        IReadOnlyCollection<Guid> conceptIds,
        CancellationToken cancellationToken = default
    )
    {
        if (sheets.IsEmpty)
            return stamped.ToList();
        var filings = sheets.AccessionNumbers.ToList();
        var stated = await financialFactRepository
            .GetConsolidatedByIssuerId(issuerId)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodStart == date
                && f.PeriodEnd == date
                && filings.Contains(f.AccessionNumber)
                && (f.FiscalYear != fiscalYear || f.FiscalPeriod != fiscalPeriod)
            )
            .ToListAsync(cancellationToken);
        return
        [
            // A fact of the year under another of its periods comes back below, under the one asked for.
            .. stamped,
            .. stated.Select(fact => fact.Restamped(fiscalYear, fiscalPeriod)),
        ];
    }

    /// <summary>The date a period's own balances end on, as the statement's anchor reads it; null without any.</summary>
    public static DateOnly? DateOf(
        IEnumerable<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod
    ) =>
        StatementLineFacts
            .AnchorToLatestPeriodEnd(
                facts.Where(fact => fact.FiscalPeriod == fiscalPeriod).ToList(),
                fiscalPeriod,
                reportedPeriodEnds: []
            )
            .Select(fact => (DateOnly?)fact.PeriodEnd)
            .FirstOrDefault();
}
