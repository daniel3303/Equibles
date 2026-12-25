using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>What the loader hands <see cref="HalfYearReporting"/> for an issuer whose facts are these.</summary>
internal static class HalfYearFilings
{
    public static HalfYearReporting Judge(
        IEnumerable<FinancialFact> facts,
        IEnumerable<FinancialConcept> concepts,
        InterimReportForms forms = null
    )
    {
        var kinds = concepts
            .Where(c => HalfYearReporting.EvidenceConcepts.ContainsKey((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => HalfYearReporting.EvidenceConcepts[(c.Taxonomy, c.Tag)]);
        return new HalfYearReporting(
            facts
                .Where(f => kinds.ContainsKey(f.FinancialConceptId))
                .Select(f => new HalfYearEvidence(
                    f.AccessionNumber,
                    f.Form,
                    f.FiscalYear,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.DimensionsKey == "",
                    kinds[f.FinancialConceptId]
                ))
                .ToList(),
            forms ?? InterimReportForms.SixKOnly
        );
    }
}
