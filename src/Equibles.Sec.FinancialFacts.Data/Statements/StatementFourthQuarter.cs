using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth-quarter flow lines of an explicitly requested Q4 statement. Most filers state no
/// discrete fourth quarter: it sits inside the fiscal year. A reported one comes first, including the
/// discrete quarter a filer tags under the year's own fiscal stamp; a line with none is the year less
/// its first three quarters, worked out per concept from that concept's own complete chain in one
/// currency and one accounting basis (<see cref="DerivedFourthQuarter"/>). A repeated first half and
/// a separately stated third quarter can instead prove revenue's nine months
/// (<see cref="StatementNineMonths"/>). Only additive flow lines are worked out: per-share figures,
/// share counts and ratios show only where a quarter states them.
/// </summary>
public static class StatementFourthQuarter
{
    /// <summary>
    /// <paramref name="facts"/> plus the promoted reported fourth quarters and the worked-out ones,
    /// stamped <paramref name="fiscalYear"/> Q4.
    /// </summary>
    /// <param name="facts">The year's consolidated facts as the statement reads them, its worked-out second and third quarters included.</param>
    /// <param name="annualEvidence">Every fact loaded for the year, dimensional ones included, for the annual ambiguity check.</param>
    /// <param name="vintages">Versions of the same concepts under the prior fiscal stamp, so a recast prior year can be seen; later versions of the year and its quarters carry the year's own stamp and sit in <paramref name="facts"/>.</param>
    /// <param name="lines">The statement's lines.</param>
    /// <param name="conceptIdByKey">The concept id of each tag the lines name.</param>
    /// <param name="rejectNegativeConceptIds">Concepts whose worked-out quarter is dropped below zero.</param>
    /// <param name="fiscalYear">The fiscal stamp of the requested year.</param>
    /// <param name="asFirstFiledConceptIds">Concepts whose quarter is read as first filed where a later annual report restates the year without its quarters (<see cref="FirstFiledFourthQuarter"/>); null or empty keeps it withheld.</param>
    /// <param name="firstFiled">What the company's releases say of those quarters; without it none is read as first filed. A quarter of the concept that does not need it stays (<see cref="DerivedFourthQuarter.Append"/>).</param>
    /// <param name="laterReports">Those concepts' figures under the next fiscal stamp, which show a report to be a later year's.</param>
    /// <param name="refusedStandIns">
    /// Filled with the concepts that may not stand in, as first filed, for the line's preferred one where that one is
    /// withheld: its year changed basis with nothing to prove its quarters on it.
    /// <para>
    /// Refused is a concept that states another figure for the year, so it measures a part of it, or that states the
    /// year only since it was restated, with nothing since then to state its quarters.
    /// </para>
    /// <para>A quarter the line shows without that reading stays, and so does a line that names the concept as its own.</para>
    /// </param>
    /// <param name="removed">As <see cref="FourthQuarterProof.Read"/> takes it, for the year and the one before.</param>
    /// <param name="revenueTotals">The verdict used to select revenue, for comparing the year with the quarters, half and nine months taken from it.</param>
    /// <param name="laterVersions">The concepts' figures under the later fiscal stamps that still compare with this year. One can only contradict the nine months a filing confirmed, never supply them; without the collection only the three quarters are subtracted.</param>
    /// <param name="withheldBankYears">The filed versions of the year as a bank's sum, where the series shows that sum for the year and no fourth quarter of it; the revenue line prefers it to every tag.</param>
    /// <param name="partialRevenue">Tags whose derived quarter the revenue line alone must skip. A filing states the year used beside a higher, withheld measure, and no comparable version agrees with it. The optional pair names the original reports whose two remainders match.</param>
    public static List<FinancialFact> Append(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> annualEvidence,
        IReadOnlyCollection<FinancialFact> vintages,
        IEnumerable<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlySet<Guid> rejectNegativeConceptIds,
        int fiscalYear,
        IReadOnlySet<Guid> asFirstFiledConceptIds = null,
        FirstFiledReleaseChecks firstFiled = null,
        IReadOnlyCollection<FinancialFact> laterReports = null,
        ISet<Guid> refusedStandIns = null,
        IReadOnlyCollection<FinancialFact> removed = null,
        RevenueTotals revenueTotals = null,
        IReadOnlyCollection<FinancialFact> laterVersions = null,
        IReadOnlyCollection<FinancialFact> withheldBankYears = null,
        IDictionary<Guid, (string Annual, string Interim)?> partialRevenue = null
    )
    {
        removed ??= [];
        var own = facts.Where(f => f.FiscalYear == fiscalYear).ToList();
        // A discrete quarter filed under the year's stamp ending where the year ends is the
        // reported fourth quarter; a transition stub or a stale comparative is not promoted.
        var promoted = ReportedQuarterPromotion.PromotedFourthQuartersForYearSlice(own).ToList();
        var result = facts.Concat(promoted).ToList();

        var establishedFourth = result
            .Where(f =>
                f.FiscalYear == fiscalYear
                && f.FiscalPeriod == SecFiscalPeriod.Q4
                && f.PeriodType == FactPeriodType.Duration
                && IsQuarter(f)
                && (
                    !StatementQuarterDerivation.IsDerived(f)
                    || NormalizedNetInterestIncome.IsAnnualPartitionCalculation(f)
                )
            )
            .Select(f => f.FinancialConceptId)
            .ToHashSet();
        // The annual checks a FY statement applies hold for the year a fourth quarter comes from.
        var years = StatementLineFacts
            .RejectAmbiguousInterimAnnualFacts(
                own.Where(f =>
                        f.FiscalPeriod == SecFiscalPeriod.FullYear
                        && f.PeriodType == FactPeriodType.Duration
                        && IsAnnual(f)
                        && CurrencyUnits.IsCurrency(f.Unit)
                    )
                    .ToList(),
                annualEvidence,
                SecFiscalPeriod.FullYear
            )
            .ToLookup(f => f.FinancialConceptId);

        List<Guid> IdsOf(StatementLine line) =>
            line
                .Concepts.Select(c => conceptIdByKey.GetValueOrDefault((c.Taxonomy, c.Tag)))
                .Where(id => id != Guid.Empty)
                .ToList();
        var lineConcepts = lines
            .Where(line => FinancialConceptAliases.IsAdditiveFlow(line.Alias))
            .Select(IdsOf)
            // A reported or separately proven fourth quarter wins over the generic remainder.
            .Where(concepts => !concepts.Any(establishedFourth.Contains))
            .ToList();
        // Each concept is read alone, but its report may state the year, or the one before, under another
        // tag of the line too.
        List<FinancialFact> reports =
        [
            .. laterReports ?? [],
            .. years
                .SelectMany(year => year)
                .Concat(vintages)
                .Where(f => IsAsked(f.FinancialConceptId)),
        ];
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var revenue);
        var revenueIds = revenue
            .Select(c => conceptIdByKey.GetValueOrDefault((c.Taxonomy, c.Tag)))
            .ToHashSet();
        var comparable = revenueTotals as ComparableRevenueTotals;
        var isUnweighed = comparable == null && revenueTotals is { Claims.Count: > 0 };
        // The quarter as first filed is judged against the figure the line ends with, a confirmed or corrected one
        // included, so that asking for it only fills an empty place or labels that figure.
        FinancialFact Work(Guid conceptId, FirstFiledReleaseChecks checks)
        {
            var today = WorkToday(conceptId);
            return
                checks != null
                && FirstFiled(conceptId, checks) is { } first
                && checks.TakesOver(first, today)
                ? first
                : today;
        }
        FinancialFact FirstFiled(Guid conceptId, FirstFiledReleaseChecks checks) =>
            Gather(conceptId, years[conceptId], own, vintages) is { } figures
                ? DerivedFourthQuarter.AsFirstFiled(
                    figures.Rows,
                    rejectNegativeConceptIds?.Contains(conceptId) == true,
                    figures.Stated,
                    comparable,
                    checks,
                    reports,
                    removed
                )
                : null;
        FinancialFact Remainder(Guid conceptId, ComparableRevenueTotals totals) =>
            Gather(conceptId, years[conceptId], own, vintages) is { } figures
                ? DerivedFourthQuarter
                    .Append(
                        figures.Rows,
                        rejectNegativeConceptIds?.Contains(conceptId) == true,
                        figures.Stated,
                        totals,
                        removed: removed
                    )
                    .Skip(figures.Rows.Count)
                    .SingleOrDefault()
                : null;
        FinancialFact WorkToday(Guid conceptId)
        {
            var fourth = Remainder(conceptId, comparable);
            // The nine-month rule weighs its own two figures, so quarters that do not compare with the
            // year refuse the plain remainder, never the rule.
            if (fourth == null && comparable is { Claims.Count: > 0 })
            {
                var unweighed = Remainder(conceptId, null);
                var proven = unweighed == null ? null : Corrected(unweighed);
                return ReferenceEquals(proven, unweighed) ? null : proven;
            }
            // Nine months a later filing confirmed need every version of them to stand, and proven
            // revenue totals to say which figures compare.
            if (
                fourth != null
                && DerivedFourthQuarter.IsConfirmed(fourth)
                && (!StandsLater(fourth) || isUnweighed && revenueIds.Contains(conceptId))
            )
                return null;
            return fourth == null ? null : Corrected(fourth);

            FinancialFact Corrected(FinancialFact plain)
            {
                if (!revenueIds.Contains(conceptId))
                    return plain;
                var corrected = StatementNineMonths.Correct(
                    plain,
                    own,
                    vintages,
                    removed,
                    revenueTotals
                );
                return StandsLater(corrected) ? corrected : plain;
            }
        }
        // The year's own stamp cannot show that a later annual report changed the year or its nine months.
        bool StandsLater(FinancialFact fourth) =>
            laterVersions != null
            && !fourth.WorkedOutFrom.Any(source =>
                laterVersions.Any(later =>
                    later.EquityIssuerId == source.EquityIssuerId
                    && later.FinancialConceptId == source.FinancialConceptId
                    && later.Unit == source.Unit
                    && later.DimensionsKey == source.DimensionsKey
                    && later.PeriodStart == source.PeriodStart
                    && later.PeriodEnd == source.PeriodEnd
                    && StatementQuarterDerivation.OneBasis(later, source)
                    && later.Value != source.Value
                )
            );
        bool IsAsked(Guid conceptId) => asFirstFiledConceptIds?.Contains(conceptId) == true;
        var derived = lineConcepts
            .SelectMany(concepts => concepts)
            .Distinct()
            .Select(conceptId => Work(conceptId, IsAsked(conceptId) ? firstFiled : null))
            .Where(fact => fact != null)
            .ToList();
        result.AddRange(derived);
        if (
            partialRevenue != null
            && lines.FirstOrDefault(line => BankTopLine.IsRevenue(line.Concepts)) is { } revenueLine
        )
        {
            var concepts = IdsOf(revenueLine);
            if (!concepts.Any(establishedFourth.Contains))
                FindPartialRevenue(concepts, withheldBankYears ?? []);
        }
        if (refusedStandIns == null)
            return result;

        var workedOut = derived.Select(f => f.FinancialConceptId).ToHashSet();
        foreach (var concepts in lineConcepts.Where(concepts => concepts.All(IsAsked)))
        {
            var withheld = concepts
                .TakeWhile(conceptId => !workedOut.Contains(conceptId))
                .FirstOrDefault(ChangedBasis);
            if (withheld != Guid.Empty)
                refusedStandIns.UnionWith(
                    concepts.Where(conceptId =>
                        workedOut.Contains(conceptId) && !StandsIn(conceptId, withheld)
                    )
                );
        }
        return result;

        // A smaller or agreeing measure does not clear a different, higher total. Compare
        // each fallback with every withheld measure ahead of it, including a bank's sum.
        void FindPartialRevenue(List<Guid> concepts, IReadOnlyCollection<FinancialFact> bankYears)
        {
            var withheld = new List<IReadOnlyCollection<FinancialFact>>();
            if (bankYears.Count > 0)
                withheld.Add(bankYears);
            foreach (var id in concepts)
            {
                var quarter =
                    IsAsked(id) && firstFiled != null
                        ? Work(id, null)
                        : derived.Find(f => f.FinancialConceptId == id);
                if (quarter == null)
                {
                    if (FiledUnder(id) is { } preferred)
                        withheld.Add(
                            preferred
                                .Versions.Where(v => FilingVintage.SamePeriod(v, preferred.Year))
                                .Select(v => v.Fact)
                                .ToList()
                        );
                    continue;
                }

                // Every matching pair must use the fallback's own two original filings.
                // One unmatched total rules out this exception for the whole line.
                var year = quarter.WorkedOutFrom[0];
                var pairs = withheld
                    .Where(m =>
                        SmallerThan(year, m) && !RedefinedTo(quarter, m.First().FinancialConceptId)
                    )
                    .Select(m =>
                        OriginalRemainders(quarter, m.First().FinancialConceptId, own, years)
                    );
                foreach (var pair in pairs)
                {
                    partialRevenue[id] = pair;
                    if (pair == null)
                        break;
                }
            }
        }

        // A later restatement can disagree with a valid quarter. Only a filing stating both
        // amounts can show the fallback to be smaller, and any agreeing version clears it.
        bool SmallerThan(FinancialFact year, IReadOnlyCollection<FinancialFact> measure)
        {
            var smaller = false;
            foreach (var version in measure.Where(v => Comparable(v, year)))
            {
                if (FilingVintage.Agree(version.Value, year.Value))
                    return false;
                if (
                    version.Value > year.Value
                    && RevenueFiling.TryOf(version, out var filing)
                    && !string.IsNullOrWhiteSpace(filing.AccessionNumber)
                    && (
                        version.FinancialConceptId == BankTopLine.ConceptId
                            ? LargerBankPart(version, year, filing)
                            : years[version.FinancialConceptId].Contains(version)
                    )
                    && years[year.FinancialConceptId]
                        .Any(f =>
                            f.Value == year.Value
                            && Comparable(f, year)
                            && f.AccessionNumber == filing.AccessionNumber
                        )
                )
                    smaller = true;
            }
            return smaller;
        }

        // A higher total stops blocking once later filings redefine it to the fallback: a later
        // annual report repeats only the fallback at the year's amount, a later interim report
        // restates the preferred nine months down to the fallback's filed nine months, and no
        // filing after the higher annual figure states another amount for either span under either tag.
        // Later filings are the ones laterVersions holds, those of the next two fiscal years.
        bool RedefinedTo(FinancialFact quarter, Guid preferredId)
        {
            if (preferredId == BankTopLine.ConceptId)
                return false;

            var year = quarter.WorkedOutFrom[0];
            var fallbackId = quarter.FinancialConceptId;
            var nineEnd = quarter.PeriodStart.AddDays(-1);
            if (
                nineEnd.DayNumber - year.PeriodStart.DayNumber
                is < FiscalPeriodSpanDays.MinNineMonths
                    or > FiscalPeriodSpanDays.MaxNineMonths
            )
                return false;

            var nineValue = year.Value - quarter.Value;
            bool IsYearSpan(FinancialFact f) =>
                f.PeriodStart == year.PeriodStart && f.PeriodEnd == year.PeriodEnd;
            bool IsNineSpan(FinancialFact f) =>
                f.PeriodStart == year.PeriodStart && f.PeriodEnd == nineEnd;
            var pool = own.Concat(laterVersions ?? [])
                .Concat(removed)
                .Where(f =>
                    (f.FinancialConceptId == preferredId || f.FinancialConceptId == fallbackId)
                    && (IsYearSpan(f) || IsNineSpan(f))
                    && f.EquityIssuerId == year.EquityIssuerId
                    && f.Unit == year.Unit
                    && f.DimensionsKey == year.DimensionsKey
                    && f.PeriodType == FactPeriodType.Duration
                    && StatementQuarterDerivation.OneBasis(f, year)
                    && !StatementQuarterDerivation.IsDerived(f)
                )
                .ToList();

            var pYear = pool.FindAll(f => f.FinancialConceptId == preferredId && IsYearSpan(f));
            var pAnnual = pYear.FindAll(f =>
                FinancialFactSourcePriority.IsAnnualPeriodicForm(f.Form)
            );
            var pHigherAnnual = pAnnual.FindAll(f => f.Value > year.Value);
            if (pHigherAnnual.Count == 0)
                return false;
            var lastAnnualP = pAnnual.Max(f => f.FiledDate);
            var lastHigherAnnual = pHigherAnnual.Max(f => f.FiledDate);

            var repeatsFallbackOnly = pool.Exists(f =>
                f.FinancialConceptId == fallbackId
                && IsYearSpan(f)
                && FinancialFactSourcePriority.IsOriginalAnnualReport(f.Form)
                && !string.IsNullOrWhiteSpace(f.AccessionNumber)
                && f.FiledDate >= f.PeriodEnd
                && f.FiledDate > lastAnnualP
                && f.Value == year.Value
                && !pYear.Exists(p => p.AccessionNumber == f.AccessionNumber)
            );
            if (!repeatsFallbackOnly)
                return false;

            var hasFiledFallbackNine = pool.Exists(f =>
                f.FinancialConceptId == fallbackId
                && IsNineSpan(f)
                && FinancialFactSourcePriority.IsInterimPeriodicForm(f.Form)
                && f.FiledDate >= f.PeriodEnd
                && f.Value == nineValue
            );
            var pNine = pool.FindAll(f => f.FinancialConceptId == preferredId && IsNineSpan(f));
            var restatedNineMonths =
                hasFiledFallbackNine
                && pNine.Exists(later =>
                    FinancialFactSourcePriority.IsInterimPeriodicForm(later.Form)
                    && !string.IsNullOrWhiteSpace(later.AccessionNumber)
                    && later.FiledDate >= later.PeriodEnd
                    && later.FiledDate > lastHigherAnnual
                    && later.Value == nineValue
                    && pNine.Exists(earlier =>
                        earlier.FiledDate < later.FiledDate && earlier.Value > nineValue
                    )
                );
            if (!restatedNineMonths)
                return false;

            return !pool.Exists(f =>
                f.FiledDate > lastHigherAnnual
                && (IsYearSpan(f) ? f.Value != year.Value : f.Value != nineValue)
            );
        }

        bool Comparable(FinancialFact fact, FinancialFact year) =>
            fact.FiscalYear == fiscalYear
            && fact.FiscalPeriod == SecFiscalPeriod.FullYear
            && fact.EquityIssuerId == year.EquityIssuerId
            && fact.Unit == year.Unit
            && fact.DimensionsKey == year.DimensionsKey
            && fact.PeriodStart == year.PeriodStart
            && fact.PeriodEnd == year.PeriodEnd
            && StatementQuarterDerivation.OneBasis(fact, year)
            && !StatementQuarterDerivation.IsDerived(fact);

        // A sum can exceed another measure of the whole bank. A larger filed component
        // is stronger evidence, but only when it belongs to this very sum.
        bool LargerBankPart(FinancialFact sum, FinancialFact year, RevenueFiling filing) =>
            sum.BankParts is { } parts
            && parts.NetInterestIncome.Value + parts.NoninterestIncome.Value == sum.Value
            && Comparable(parts.NetInterestIncome, year)
            && Comparable(parts.NoninterestIncome, year)
            && parts.NetInterestIncome.AccessionNumber == filing.AccessionNumber
            && parts.NoninterestIncome.AccessionNumber == filing.AccessionNumber
            && Math.Max(parts.NetInterestIncome.Value, parts.NoninterestIncome.Value)
                > Math.Max(0m, year.Value);

        bool ChangedBasis(Guid conceptId) =>
            FiledUnder(conceptId) is { } figures
            && FilingVintage.ChangesBasis(figures.Versions, figures.Year);

        // A tag that states the year only since the withheld one restated it has its old quarters beside the
        // restated year, the mix the reading refuses, unless a filing since then states them alike.
        bool StandsIn(Guid conceptId, Guid withheldId)
        {
            if (
                FiledUnder(conceptId) is not { } figures
                || FiledUnder(withheldId) is not { } withheld
                || !FilingVintage.Agree(figures.Year.Value, withheld.Year.Value)
            )
                return false;
            return FirstFiledFourthQuarter.RestatedOn(withheld.Year, withheld.Versions)
                    is not { } restated
                || FirstFiledFourthQuarter.StatesYearBefore(
                    restated,
                    figures.Year,
                    figures.Versions
                )
                || FirstFiledFourthQuarter.QuartersStandSince(
                    restated,
                    figures.Year,
                    figures.Quarters,
                    figures.Versions
                );
        }

        (
            FiledFactVersion Year,
            List<FiledFactVersion> Quarters,
            List<FiledFactVersion> Versions
        )? FiledUnder(Guid conceptId)
        {
            if (Gather(conceptId, years[conceptId], own, vintages) is not { } figures)
                return null;
            var year = figures.Rows[^1];
            return (
                new FiledFactVersion(year),
                [.. figures.Rows.SkipLast(1).Select(f => new FiledFactVersion(f))],
                [
                    .. figures
                        .Stated.Concat(removed.Where(f => f.FinancialConceptId == conceptId))
                        .Where(f =>
                            f.Unit == year.Unit
                            && f.DimensionsKey == year.DimensionsKey
                            && !StatementQuarterDerivation.IsDerived(f)
                            && StatementQuarterDerivation.OneBasis(f, year)
                        )
                        .Select(f => new FiledFactVersion(f)),
                ]
            );
        }
    }

    // The first annual and interim reports must each state both measures. A later comparative
    // can revise just one of the nine-month figures and manufacture a matching remainder.
    private static (string Annual, string Interim)? OriginalRemainders(
        FinancialFact quarter,
        Guid preferredId,
        IReadOnlyCollection<FinancialFact> own,
        ILookup<Guid, FinancialFact> years
    )
    {
        if (preferredId == BankTopLine.ConceptId)
            return null;

        var year = quarter.WorkedOutFrom[0];
        var nineEnd = quarter.PeriodStart.AddDays(-1);
        var fallback = Original(quarter.FinancialConceptId);
        var preferred = Original(preferredId);
        if (
            fallback is not { } tag
            || preferred is not { } total
            || tag.Year.Value != year.Value
            || total.Year.Value <= tag.Year.Value
            || !Together(tag.Year, total.Year)
            || !Together(tag.Nine, total.Nine)
            || tag.Year.AccessionNumber == tag.Nine.AccessionNumber
            || tag.Nine.FiledDate >= tag.Year.FiledDate
        )
            return null;
        return (tag.Year.AccessionNumber, tag.Nine.AccessionNumber);

        (FinancialFact Year, FinancialFact Nine)? Original(Guid id)
        {
            var annual = First(
                years[id]
                    .Where(f =>
                        f.PeriodEnd == year.PeriodEnd
                        && FinancialFactSourcePriority.IsOriginalAnnualReport(f.Form)
                    )
            );
            var nine = First(
                own.Where(f =>
                    f.FinancialConceptId == id
                    && f.FiscalPeriod == SecFiscalPeriod.Q3
                    && f.PeriodEnd == nineEnd
                    && f.Form == DocumentType.TenQ
                )
            );
            if (
                annual == null
                || nine == null
                || annual.FiledDate < annual.PeriodEnd
                || nine.FiledDate < nine.PeriodEnd
                || annual.Value - nine.Value != quarter.Value
            )
                return null;
            return (annual, nine);
        }

        FinancialFact First(IEnumerable<FinancialFact> rows)
        {
            var originals = rows.Where(f =>
                    f.PeriodType == FactPeriodType.Duration
                    && f.PeriodStart == year.PeriodStart
                    && f.DimensionsKey == ""
                    && f.Unit == year.Unit
                    && StatementQuarterDerivation.OneBasis(f, year)
                )
                .OrderBy(f => f.FiledDate)
                .Take(2)
                .ToList();
            return
                originals.Count == 0
                || originals.Count == 2 && originals[0].FiledDate == originals[1].FiledDate
                ? null
                : originals[0];
        }

        static bool Together(FinancialFact left, FinancialFact right) =>
            !string.IsNullOrWhiteSpace(left.AccessionNumber)
            && left.AccessionNumber == right.AccessionNumber
            && left.FiledDate == right.FiledDate;
    }

    // The first three quarters and the year as shown, in that order, and every version filed of the
    // concept; null where one of the four is missing.
    private static (List<FinancialFact> Rows, List<FinancialFact> Stated)? Gather(
        Guid conceptId,
        IEnumerable<FinancialFact> yearFacts,
        List<FinancialFact> own,
        IReadOnlyCollection<FinancialFact> vintages
    )
    {
        var year = StatementLineFacts.PickCurrentlyReported(yearFacts, SecFiscalPeriod.FullYear);
        if (year == null)
            return null;
        var concept = own.Where(f =>
                f.FinancialConceptId == conceptId
                && f.Unit == year.Unit
                && f.DimensionsKey == year.DimensionsKey
            )
            .ToList();
        SecFiscalPeriod[] order = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
        var quarters = order
            .Select(period =>
                StatementLineFacts.PickCurrentlyReported(
                    concept.Where(f =>
                        f.FiscalPeriod == period
                        && f.PeriodType == FactPeriodType.Duration
                        && IsQuarter(f)
                        && f.PeriodStart >= year.PeriodStart
                        && f.PeriodEnd < year.PeriodEnd
                    ),
                    period
                )
            )
            .ToList();
        if (quarters.Any(q => q == null))
            return null;

        return (
            [.. quarters, year],
            [.. concept, .. vintages.Where(f => f.FinancialConceptId == conceptId)]
        );
    }

    private static bool IsQuarter(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
            is >= FiscalPeriodSpanDays.MinQuarter
                and <= FiscalPeriodSpanDays.MaxQuarter;

    private static bool IsAnnual(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
            is >= FiscalPeriodSpanDays.MinAnnual
                and <= FiscalPeriodSpanDays.MaxAnnual;
}
