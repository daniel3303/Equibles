using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// What an issuer's filings say about how often it reports (<see cref="HalfYearReporting"/>). One
/// loader for every reader, so a half-year shows on each surface or on none.
/// </summary>
public static class HalfYearFacts
{
    /// <summary>
    /// The verdict over the issuer's whole history, whatever slice of it the caller reads, so a
    /// one-year statement and the fact series agree. Ask <see cref="HalfYearReporting.MayHold"/> or
    /// the periods on record first: this reads every income figure of the issuer once.
    /// </summary>
    /// <param name="facts">A repository that reads statement tables too (<see cref="StatementFactRepository"/>), limited to a day when the caller reads one.</param>
    public static async Task<HalfYearReporting> Load(
        FinancialFactRepository facts,
        FinancialConceptRepository concepts,
        Guid issuerId,
        InterimReportForms forms,
        CancellationToken cancellationToken = default
    )
    {
        var pairs = HalfYearReporting.EvidenceConcepts;
        // Resolve returns the taxonomy x tag cross product; narrow to the exact pairs.
        var kinds = (
            await concepts.Resolve(
                pairs.Keys.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Keys.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(c => pairs.ContainsKey((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => pairs[(c.Taxonomy, c.Tag)]);
        List<Guid> IdsOf(HalfYearEvidenceKind kind) =>
            kinds.Where(k => k.Value == kind).Select(k => k.Key).ToList();
        var conceptIds = kinds.Keys.ToList();
        var profitIds = IdsOf(HalfYearEvidenceKind.Profit);
        var discontinuedIds = IdsOf(HalfYearEvidenceKind.DiscontinuedOperations);

        var evidence = await facts
            .GetByIssuerId(issuerId)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodEnd >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinQuarter)
                && f.PeriodEnd <= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxAnnual)
                && (f.Value != 0m || !discontinuedIds.Contains(f.FinancialConceptId))
            )
            .Select(f => new
            {
                f.AccessionNumber,
                f.Form,
                f.FiscalYear,
                f.PeriodStart,
                f.PeriodEnd,
                IsConsolidated = f.DimensionsKey == "",
                IsProfit = profitIds.Contains(f.FinancialConceptId),
                IsDiscontinued = discontinuedIds.Contains(f.FinancialConceptId),
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        return new HalfYearReporting(
            [
                .. evidence.Select(e => new HalfYearEvidence(
                    e.AccessionNumber,
                    e.Form,
                    e.FiscalYear,
                    e.PeriodStart,
                    e.PeriodEnd,
                    e.IsConsolidated,
                    e.IsProfit ? HalfYearEvidenceKind.Profit
                        : e.IsDiscontinued ? HalfYearEvidenceKind.DiscontinuedOperations
                        : HalfYearEvidenceKind.Income
                )),
            ],
            forms
        );
    }
}
