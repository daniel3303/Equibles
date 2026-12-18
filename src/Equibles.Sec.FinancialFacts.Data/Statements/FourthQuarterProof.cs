using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Whether a fiscal year less its first three quarters is a fourth quarter. The rows shown can carry
/// different tags of one alias (a year under <c>Revenues</c>, its second quarter under
/// <c>RevenueFromContractWithCustomerExcludingAssessedTax</c>), and an alias's tags can be different
/// measures (a total and a slice of it), so the subtraction holds only where ONE concept states the
/// year and each of the three quarters at exactly the shown period, unit, issuer, dimensions,
/// accounting basis and value.
/// </summary>
public static class FourthQuarterProof
{
    /// <summary>
    /// The version of <paramref name="year"/> filed under the concept that proves the remainder, or
    /// null when no concept does. <paramref name="quarters"/> are the shown first, second and third
    /// quarters in order; <paramref name="stated"/> is every filed version the rows were picked from,
    /// other fiscal stamps included so a recast prior year can be seen. Worked-out rows in it (no
    /// form, no accession) prove nothing on their own: a worked-out quarter is proved through the
    /// cumulative figure it comes from.
    /// </summary>
    /// <remarks>
    /// Each period's version is chosen before values are compared: the periodic report first, then
    /// the latest filing, with the quarters as filed when the year was (<see cref="FilingVintage"/>).
    /// A superseded version that happens to match never proves a row, and under a year that recasts
    /// the one before it the quarters must stand in a later filing too.
    /// </remarks>
    public static FinancialFact Witness(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IEnumerable<FinancialFact> stated
    )
    {
        if (year == null || quarters is not { Count: 3 })
            return null;

        var filed = stated
            .Where(f =>
                !StatementQuarterDerivation.IsDerived(f)
                && f.EquityIssuerId == year.EquityIssuerId
                && f.PeriodType == FactPeriodType.Duration
                && f.Unit == year.Unit
                && f.DimensionsKey == year.DimensionsKey
                && StatementQuarterDerivation.OneBasis(f, year)
            )
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<FinancialFact>()
            .ToList();
        // The year's own concept first, then the quarters', so the witness is the shown tag where it can be.
        var concepts = quarters
            .Prepend(year)
            .Select(f => f.FinancialConceptId)
            .Concat(filed.Select(f => f.FinancialConceptId).Order())
            .Distinct();
        return concepts
            .Select(concept =>
                Prove(
                    year,
                    quarters,
                    filed
                        .Where(f => f.FinancialConceptId == concept)
                        .Select(f => new FiledFactVersion(f))
                        .ToList()
                )
            )
            .FirstOrDefault(witness => witness != null);
    }

    private static FinancialFact Prove(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        List<FiledFactVersion> versions
    )
    {
        var yearVersions = versions.Where(v => SamePeriod(v, year.PeriodStart, year.PeriodEnd));
        if (!yearVersions.Any())
            return null;
        var witnessYear = FilingVintage.Best(yearVersions);
        if (witnessYear.Value != year.Value)
            return null;

        // Each quarter is stated on its own or, when the concept states it only inside a
        // year-to-date figure, through that figure: the shown quarters up to it must add up to it.
        var needed = new List<(List<FiledFactVersion> Versions, decimal Expected)>();
        var cumulative = 0m;
        foreach (var quarter in quarters)
        {
            cumulative += quarter.Value;
            var discrete = versions
                .Where(v => SamePeriod(v, quarter.PeriodStart, quarter.PeriodEnd))
                .ToList();
            var toDate = versions
                .Where(v => SamePeriod(v, year.PeriodStart, quarter.PeriodEnd))
                .ToList();
            if (discrete.Count > 0)
                needed.Add((discrete, quarter.Value));
            else if (toDate.Count > 0)
                needed.Add((toDate, cumulative));
            else
                return null;
        }

        // All as filed with the year when each had a version by then, otherwise all latest, so the
        // periods compared never mix two vintages.
        var asFiled = needed.All(n => n.Versions.Any(v => v.FiledDate <= witnessYear.FiledDate));
        var picked = needed
            .Select(n =>
                (
                    Version: FilingVintage.Best(
                        asFiled
                            ? n.Versions.Where(v => v.FiledDate <= witnessYear.FiledDate)
                            : n.Versions
                    ),
                    n.Expected
                )
            )
            .ToList();
        if (picked.Any(p => p.Version.Value != p.Expected))
            return null;
        if (
            FilingVintage.RecastsPriorYear(versions, witnessYear)
            && !FilingVintage.StandsAfter(
                picked.Select(p => p.Version),
                versions,
                witnessYear.FiledDate
            )
        )
            return null;
        return witnessYear.Fact;
    }

    private static bool SamePeriod(IFiledPeriod version, DateOnly start, DateOnly end) =>
        version.PeriodStart == start && version.PeriodEnd == end;
}
