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
    /// The year is the version the series shows where the concept states it. A superseded quarter
    /// version that happens to match never proves a row, and under a year that changed basis the
    /// quarters must be stated alike since the change (<see cref="FilingVintage.Refuses"/>).
    /// For an unchanged year, three refiled quarters may instead confirm the original nine months
    /// exactly (<see cref="FilingVintage.ConfirmedNineMonths{T}"/>).
    /// </remarks>
    public static FinancialFact Witness(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IEnumerable<FinancialFact> stated
    ) => Read(year, quarters, stated)?.Witness;

    /// <summary>
    /// The same proof, with the quarter as first filed where a later annual report restates the year and
    /// its quarters did not move, for a reader that asks for it (<see cref="FirstFiledFourthQuarter"/>).
    /// Then a year counts as restated against its own annual report, not only against the version just
    /// before the shown one.
    /// </summary>
    /// <param name="year">The fiscal year as shown.</param>
    /// <param name="quarters">The shown first, second and third quarters, in order.</param>
    /// <param name="stated">Every filed version the rows were picked from.</param>
    /// <param name="firstFiled">Reads a restated year's quarter as first filed where the company's own release allows it, and no quarter where it does not; null reads the shown year less the shown quarters only. A caller asks for that reading too and keeps its figure (<see cref="FirstFiledReleaseChecks.TakesOver"/>).</param>
    /// <param name="removed">Filed figures the series shows another one for, which can show that a year was restated. No row is picked or subtracted from them.</param>
    /// <param name="laterReports">What else the same reports state of the line, for a caller whose <paramref name="stated"/> holds one tag or one year only: its other tags, and its figures under later fiscal stamps, by which a later year's report is known.</param>
    public static FourthQuarterReading Read(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IEnumerable<FinancialFact> stated,
        FirstFiledReleaseChecks firstFiled = null,
        IEnumerable<FinancialFact> laterReports = null,
        IEnumerable<FinancialFact> removed = null
    ) => Read(year, quarters, stated, firstFiled, laterReports, removed, null);

    internal static FourthQuarterReading Read(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IEnumerable<FinancialFact> stated,
        FirstFiledReleaseChecks firstFiled,
        IEnumerable<FinancialFact> laterReports,
        IEnumerable<FinancialFact> removed,
        ComparableRevenueTotals totals
    )
    {
        if (
            year == null
            || quarters is not { Count: 3 }
            || BankSumProof.IsVerifiedNegativeRevenue(year)
            || quarters.Any(BankSumProof.IsVerifiedNegativeRevenue)
        )
            return null;

        List<FinancialFact> OnTheYearsBasis(IEnumerable<FinancialFact> facts) =>
            facts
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
        var filed = OnTheYearsBasis(stated);
        var evidence = OnTheYearsBasis(removed ?? []);
        // The year's own concept first, then the quarters', so the witness is the shown tag where it can be.
        var concepts = quarters
            .Prepend(year)
            .Select(f => f.FinancialConceptId)
            .Concat(filed.Select(f => f.FinancialConceptId).Order())
            .Distinct();
        var reports =
            firstFiled != null
                ? filed
                    .Concat(evidence)
                    .Concat(
                        (laterReports ?? []).Where(f =>
                            f.PeriodEnd > year.PeriodEnd || f.Unit == year.Unit
                        )
                    )
                    .Select(f => new FiledFactVersion(f))
                    .ToList()
                : null;
        static List<FiledFactVersion> Under(Guid tag, List<FinancialFact> facts) =>
            facts
                .Where(f => f.FinancialConceptId == tag)
                .Select(f => new FiledFactVersion(f))
                .ToList();

        FourthQuarterReading plain = null;
        foreach (var concept in concepts)
        {
            var (reading, decides) = ReadUnder(
                year,
                quarters,
                Under(concept, filed),
                Under(concept, evidence),
                reports,
                firstFiled
            );
            if (decides)
                return reading;
            plain ??= reading;
            if (plain != null && reports == null)
                return plain;
        }

        // Only a single tag's own, directly filed quarters can independently confirm its nine
        // months. Try this after every ordinary and first-filed reading has had its say.
        if (
            plain != null
            || !CurrencyUnits.IsCurrency(year.Unit)
            // A sum of two lines carries one line's filing, but no filing states the sum.
            || DepreciationTotal.IsSum(year)
            || quarters.Any(q => q.FinancialConceptId != year.FinancialConceptId)
            || OnTheYearsBasis([year, .. quarters]).Count != 4
        )
            return plain;

        var confirmed = FilingVintage.ConfirmedNineMonths(
            new FiledFactVersion(year),
            quarters.Select(q => new FiledFactVersion(q)).ToList(),
            FiledFactVersion.OnePerFigure(
                filed.Where(f => f.FinancialConceptId == year.FinancialConceptId)
            ),
            inputs =>
                inputs.All(v => v.Fact.WorkedOutFrom == null)
                && totals?.Comparable(inputs.Select(v => v.Fact)) != false,
            Under(year.FinancialConceptId, evidence)
        );
        // No filing states a bank's sum either, so both lines behind it have to confirm it.
        if (
            confirmed == null
            || year.FinancialConceptId == BankTopLine.ConceptId
                && !BankSumParts.Confirm(year, quarters, confirmed.Fact)
        )
            return null;
        return new FourthQuarterReading(year) { ConfirmedNineMonths = confirmed.Fact };
    }

    /// <summary>
    /// The proof for a bank whose year and first three quarters leave exactly one day out between them, or whose second
    /// or third quarter starts on the day the one before it ends, which
    /// <see cref="Read(FinancialFact, IReadOnlyList{FinancialFact}, IEnumerable{FinancialFact}, FirstFiledReleaseChecks, IEnumerable{FinancialFact}, IEnumerable{FinancialFact})"/>
    /// does not judge. Null where the dates have no such slip or more than one, and where no filing states the same net
    /// interest income and the same noninterest income on exact dates. It never reads a quarter as first filed. A
    /// reading of the figures as originally reported does not ask for it, since the other filing can be a later one.
    /// </summary>
    /// <param name="year">The fiscal year as shown, a bank sum.</param>
    /// <param name="quarters">The shown first, second and third quarters, in order, bank sums too.</param>
    /// <param name="stated">Every filed version the rows were picked from.</param>
    /// <param name="evidence">The bank's filed lines (<see cref="BankSumProof.Periods"/>), of the same knowledge date as the rows, or narrowed to it with <see cref="BankPeriodEvidence.KnownOn"/>.</param>
    /// <param name="removed">As <see cref="Read(FinancialFact, IReadOnlyList{FinancialFact}, IEnumerable{FinancialFact}, FirstFiledReleaseChecks, IEnumerable{FinancialFact}, IEnumerable{FinancialFact})"/> takes it.</param>
    /// <param name="totals">As <see cref="DerivedFourthQuarter.Append"/> takes it.</param>
    public static FourthQuarterReading ReadBankPeriods(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        IReadOnlyCollection<FinancialFact> stated,
        BankPeriodEvidence evidence,
        IReadOnlyCollection<FinancialFact> removed = null,
        ComparableRevenueTotals totals = null
    ) => BankPeriodProof.Read(year, quarters, stated ?? [], evidence, removed, totals);

    /// <summary>
    /// The figures first filed that a worked-out fourth quarter already comes from, by one concept's own
    /// versions of them, or null where it is not the quarter as first filed. <paramref name="stated"/> is the
    /// line's figures as filed, every fiscal stamp included.
    /// </summary>
    public static FirstFiledYear<FiledFactVersion> AsFirstFiled(
        FinancialFact fourth,
        IEnumerable<FinancialFact> stated
    )
    {
        if (fourth.BankPeriods != null || fourth.WorkedOutFrom is not [var year, _, _, _] sources)
            return null;
        var filed = stated
            .Where(f =>
                !StatementQuarterDerivation.IsDerived(f)
                && f.PeriodType == FactPeriodType.Duration
                && f.EquityIssuerId == year.EquityIssuerId
                && f.Unit == year.Unit
                && f.DimensionsKey == year.DimensionsKey
                && StatementQuarterDerivation.OneBasis(f, year)
            )
            .Select(f => new FiledFactVersion(f))
            .ToList();
        var quarters = sources.Skip(1).Select(f => new FiledFactVersion(f)).ToList();
        return filed
            .GroupBy(f => f.Fact.FinancialConceptId)
            .OrderByDescending(concept => concept.Key == year.FinancialConceptId)
            .ThenBy(concept => concept.Key)
            .Select(concept =>
                FirstFiledFourthQuarter.AsFirstFiled(
                    new FiledFactVersion(year),
                    quarters,
                    [.. concept],
                    filed
                )
            )
            .FirstOrDefault(first => first != null);
    }

    // reports is null for a reader that keeps a restated year's quarter withheld. A concept that shows the
    // year restated decides over one that agrees on all four figures but states the year only once restated.
    private static (FourthQuarterReading Reading, bool Decides) ReadUnder(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        List<FiledFactVersion> versions,
        List<FiledFactVersion> removed,
        List<FiledFactVersion> reports,
        FirstFiledReleaseChecks firstFiled
    )
    {
        if (reports != null && WitnessYear(year, versions) is { } shown)
        {
            var judged = FirstFiledFourthQuarter.Judge(
                shown,
                quarters.Select(f => new FiledFactVersion(f)).ToList(),
                [.. versions, .. removed],
                reports
            );
            // The quarter as first filed would be worked out from a figure the series does not show.
            if (
                judged.IsAsFirstFiled
                && (removed.Contains(judged.Year) || judged.Subtracted.Any(removed.Contains))
            )
                return (null, true);
            if (judged.IsAsFirstFiled)
                return (
                    firstFiled.Passes(judged)
                        ? new FourthQuarterReading(judged.Year.Fact, judged)
                        : null,
                    true
                );
            if (judged.IsWithheld)
                return (null, true);
            if (
                judged.Outcome
                    is FirstFiledOutcome.QuartersRestated
                        or FirstFiledOutcome.QuartersStandWithRestatement
                && Prove(year, quarters, versions, removed) is { } restated
            )
                return (new FourthQuarterReading(restated), true);
        }
        return Prove(year, quarters, versions, removed) is { } witness
            ? (new FourthQuarterReading(witness), false)
            : (null, false);
    }

    private static FinancialFact Prove(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        List<FiledFactVersion> versions,
        List<FiledFactVersion> removed
    )
    {
        if (WitnessYear(year, versions) is not { } witnessYear)
            return null;

        // Each quarter is stated on its own or, when the concept states it only inside a
        // year-to-date figure, through that figure: the shown quarters up to it must add up to it.
        var needed =
            new List<(
                List<FiledFactVersion> Versions,
                List<FiledFactVersion> Removed,
                decimal Expected
            )>();
        var cumulative = 0m;
        foreach (var quarter in quarters)
        {
            cumulative += quarter.Value;
            List<FiledFactVersion> Of(List<FiledFactVersion> filed, DateOnly start) =>
                filed.Where(v => SamePeriod(v, start, quarter.PeriodEnd)).ToList();
            var discrete = Of(versions, quarter.PeriodStart);
            var toDate = Of(versions, year.PeriodStart);
            if (discrete.Count > 0)
                needed.Add((discrete, Of(removed, quarter.PeriodStart), quarter.Value));
            else if (toDate.Count > 0)
                needed.Add((toDate, Of(removed, year.PeriodStart), cumulative));
            else
                return null;
        }

        // All as filed with the year when each had a version by then, otherwise all latest, so the
        // periods compared never mix two vintages.
        var asFiled = needed.All(n => n.Versions.Any(v => v.FiledDate <= witnessYear.FiledDate));
        // The year was filed beside quarters the series no longer shows: those left were restated since and
        // the year was not, unless the nine months filed by then already add up to them.
        bool FiledWithTheYear(FiledFactVersion v) => v.FiledDate <= witnessYear.FiledDate;
        if (
            !asFiled
            && needed.All(n => n.Versions.Concat(n.Removed).Any(FiledWithTheYear))
            && !versions.Any(v =>
                FiledWithTheYear(v)
                && SamePeriod(v, year.PeriodStart, quarters[2].PeriodEnd)
                && FilingVintage.Agree(v.Value, cumulative)
            )
        )
            return null;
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
        // A year restated by a later annual report sits beside quarters as filed by that report, which
        // for quarters it never re-presents are the originals: only a filing since the restatement that
        // states them alike proves they share its basis.
        return FilingVintage.Refuses(
            witnessYear,
            picked.Select(p => p.Version),
            [.. versions, .. removed]
        )
            ? null
            : witnessYear.Fact;
    }

    // Null where the concept does not state the year, or states it at another figure than the shown one.
    private static FiledFactVersion WitnessYear(FinancialFact year, List<FiledFactVersion> versions)
    {
        var yearVersions = versions
            .Where(v => SamePeriod(v, year.PeriodStart, year.PeriodEnd))
            .ToList();
        if (yearVersions.Count == 0)
            return null;
        var shown = ShownYear(year, yearVersions);
        return shown.Value == year.Value ? shown : null;
    }

    // The version the series shows when this concept states it: the shown row itself, else one
    // filed with it, else the latest at the shown figure; the shown year's basis is the one
    // decomposed. Without one at the shown figure the concept's own version decides, and fails.
    private static FiledFactVersion ShownYear(FinancialFact year, List<FiledFactVersion> versions)
    {
        var shown = versions.Where(v => v.Value == year.Value).ToList();
        var sameFiling = shown.Where(v => v.FiledDate == year.FiledDate).ToList();
        return shown.FirstOrDefault(v => ReferenceEquals(v.Fact, year))
            ?? FilingVintage.Best(
                sameFiling.Count > 0 ? sameFiling
                : shown.Count > 0 ? shown
                : versions
            );
    }

    private static bool SamePeriod(IFiledPeriod version, DateOnly start, DateOnly end) =>
        version.PeriodStart == start && version.PeriodEnd == end;
}
