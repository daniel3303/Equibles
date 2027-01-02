using System.Linq.Expressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Shared selection helpers for rendering <see cref="StatementLine"/>s, so the
/// Web tab, the MCP tool and any other statement surface resolve a line's tag
/// variants identically: the first variant (declaration order) the company
/// reported wins, later variants only fill the gap.
/// </summary>
public static class StatementLineFacts
{
    /// <summary>
    /// Every distinct (taxonomy, tag) pair across the lines' variants — the
    /// inputs for a FinancialConceptRepository.GetMatching lookup.
    /// </summary>
    public static (List<FactTaxonomy> Taxonomies, List<string> Tags) CollectConceptPairs(
        IEnumerable<StatementLine> lines
    )
    {
        var refs = lines.SelectMany(l => l.Concepts).ToList();
        return (
            refs.Select(r => r.Taxonomy).Distinct().ToList(),
            refs.Select(r => r.Tag).Distinct().ToList()
        );
    }

    // The longest span a discrete fiscal quarter can cover, a 16- or 17-week quarter included;
    // at 100 days Kroger's reported 111-day first quarter showed no line items at all.
    private const int MaxDiscreteQuarterDays = FiscalPeriodSpanDays.MaxQuarter;

    // The shortest span a fiscal year can cover — 52 weeks on a 52/53-week
    // calendar, with headroom for short transition years.
    private const int MinAnnualSpanDays = 350;

    // Ordinary annual facts never span more than a 53-week fiscal year plus
    // calendar drift. Longer durations are inception-to-date or multi-year.
    public const int MaxSupportedDurationDays = 380;

    // How far a balance sheet's stated date may sit from the end of its period's own flows.
    // Two datings within a week are one balance sheet (ON's 09-28 beside a one-line 09-30
    // stray, DE's 10-30 beside 10-31), never two periods, which are a quarter apart.
    public const int BalanceSheetDateToleranceDays = 7;

    /// <summary>
    /// The statement's own reporting endpoint, and the facts that share it. A
    /// filing re-reports comparative prior endpoints under one fiscal stamp, so
    /// anchoring keeps a statement from mixing two reporting dates.
    /// </summary>
    /// <param name="reportedPeriodEnds">
    /// The dates the period's own consolidated balance sheet states, empty when the caller has
    /// none. A span of the right LENGTH can still measure another period (a
    /// trailing-twelve-month window, or a later quarter stamped into this bucket), and this is
    /// the only independent evidence of where the period ends. The caller must offer only dates
    /// belonging to this fiscal year: a bucket also collects the balance sheets of ADJACENT
    /// periods, a filing's prior-year comparative columns as well as post-period disclosures,
    /// and anchoring on one publishes a period the company reported under a different label.
    /// </param>
    /// <remarks>
    /// A statement ends where the spans that MEASURE ITS PERIOD end. A fact filed
    /// under the stamp but measuring something else — a payment window (OPRA's
    /// 2023-01-12 dividend, filed as FY2022) or a point disclosure — can be dated
    /// later and drag the anchor off the period, dropping every real line. Falls
    /// back to any bounded span, then to every fact. A point-only statement, every
    /// balance sheet, has no span to measure and lands on its latest point, which a
    /// stray later instant hijacks; a balance sheet is dated by
    /// <see cref="PickBalanceSheetDate"/> first and reaches this ladder only as a fallback.
    /// </remarks>
    public static List<FinancialFact> AnchorToLatestPeriodEnd(
        IReadOnlyCollection<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod,
        IReadOnlyCollection<DateOnly> reportedPeriodEnds
    )
    {
        if (facts.Count == 0)
            return [];

        var conforming = facts.Where(f => MeasuresGranularity(f, fiscalPeriod)).ToList();

        // The balance-sheet dates settle which same-length span measures THIS period, but only
        // at or above the latest span the entity itself measured: below that span lies the
        // comparative column, which DELL leaves here by filing each quarter-end balance sheet
        // under the NEXT fiscal stamp. Every offered date is weighed rather than just the
        // latest, or a stray one-tag instant masks the real year end (HOFT's 2025-03-31).
        if (reportedPeriodEnds is { Count: > 0 })
        {
            var measured = conforming
                .Where(f => string.IsNullOrEmpty(f.DimensionsKey))
                .Select(f => (DateOnly?)f.PeriodEnd)
                .Max();
            var confirmed = reportedPeriodEnds
                .Where(d =>
                    (measured is null || d >= measured) && conforming.Any(f => f.PeriodEnd == d)
                )
                .Select(d => (DateOnly?)d)
                .Max();
            if (confirmed is { } reported)
                return facts.Where(f => f.PeriodEnd == reported).ToList();
        }
        var spans = facts
            .Where(f =>
                f.PeriodEnd > f.PeriodStart
                && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber <= MaxSupportedDurationDays
            )
            .ToList();
        var anchoring =
            conforming.Count > 0 ? conforming
            : spans.Count > 0 ? spans
            : facts;
        var statementPeriodEnd = anchoring.Max(f => f.PeriodEnd);
        return facts.Where(f => f.PeriodEnd == statementPeriodEnd).ToList();
    }

    /// <summary>
    /// Whether a span measures exactly the requested granularity. Public so the anchor,
    /// this file's pick and the commercial pick share ONE gate; two copies drift, and a
    /// line the pick rejects must never set the statement's endpoint.
    /// </summary>
    public static bool MeasuresGranularity(FinancialFact fact, SecFiscalPeriod fiscalPeriod)
    {
        var spanDays = fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
        return fiscalPeriod switch
        {
            SecFiscalPeriod.FullYear => spanDays
                is >= MinAnnualSpanDays
                    and <= MaxSupportedDurationDays,
            SecFiscalPeriod.H1 or SecFiscalPeriod.H2 => spanDays
                is >= FiscalPeriodSpanDays.MinHalfYear
                    and <= FiscalPeriodSpanDays.MaxHalfYear,
            _ => spanDays is >= 1 and <= MaxDiscreteQuarterDays,
        };
    }

    /// <summary>
    /// <see cref="MeasuresGranularity"/> as a query predicate, built from the same bounds
    /// so a span the pick rejects can never set a date in SQL either.
    /// </summary>
    public static Expression<Func<FinancialFact, bool>> MeasuresGranularityInSql(
        SecFiscalPeriod fiscalPeriod
    ) =>
        fiscalPeriod switch
        {
            SecFiscalPeriod.FullYear => f =>
                f.PeriodEnd >= f.PeriodStart.AddDays(MinAnnualSpanDays)
                && f.PeriodEnd <= f.PeriodStart.AddDays(MaxSupportedDurationDays),
            SecFiscalPeriod.H1 or SecFiscalPeriod.H2 => f =>
                f.PeriodEnd >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinHalfYear)
                && f.PeriodEnd <= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxHalfYear),
            _ => f =>
                f.PeriodEnd >= f.PeriodStart.AddDays(1)
                && f.PeriodEnd <= f.PeriodStart.AddDays(MaxDiscreteQuarterDays),
        };

    /// <summary>
    /// Where a period's own flows end: the latest end among the spans that carry at least
    /// half the bucket's fullest flow-concept count. Never a plain maximum: a single
    /// re-stamped span ends latest and would date the whole balance sheet by itself (LAKE's
    /// FY2023 bucket holds a 1-concept 2023-05-01 to 2024-04-30 span beside its 23-concept
    /// year ending 2023-01-31). Never the fullest either: a predecessor stub carries a whole
    /// statement, cash flow included, while the quarter's own cash flow is year-to-date and
    /// fails the span gate (BALY's Jan 1 to Feb 7 2025 column, 29 concepts, beside its 23-concept
    /// quarter ending 2025-06-30). Null when nothing measures the period.
    /// </summary>
    public static DateOnly? PickFlowPeriodEnd(
        IReadOnlyCollection<(DateOnly Date, int ConceptCount)> measuredEnds
    )
    {
        if (measuredEnds.Count == 0)
            return null;
        var fullest = measuredEnds.Max(e => e.ConceptCount);
        return measuredEnds.Where(e => e.ConceptCount * 2 >= fullest).Max(e => (DateOnly?)e.Date);
    }

    /// <summary>
    /// The date a period's balance sheet is stated at: the stated instant date within
    /// <see cref="BalanceSheetDateToleranceDays"/> of where the period's own flows end that
    /// carries the most balance-sheet concepts, nearest then earliest on a tie. Null when no
    /// stated date lies within the tolerance.
    /// </summary>
    /// <remarks>
    /// A balance sheet has no span the anchor could measure, so its bucket's latest instant
    /// used to date it, and a subsequent-event stray (GE's 2020-01-01 after a 2019-12-31 year
    /// end) or the next year's sheet filed under this year's label (HD dates a May 2020
    /// quarter's flows and its May 2021 balance sheet with the same fiscal stamp) took the
    /// whole statement. The flows say where the period ends; among the datings within a week
    /// of that, the fullest is the sheet itself and the others are strays.
    /// </remarks>
    public static DateOnly? PickBalanceSheetDate(
        DateOnly flowPeriodEnd,
        IReadOnlyCollection<(DateOnly Date, int ConceptCount)> statedDates
    )
    {
        return statedDates
            .Where(d => DaysApart(d.Date, flowPeriodEnd) <= BalanceSheetDateToleranceDays)
            .OrderByDescending(d => d.ConceptCount)
            .ThenBy(d => DaysApart(d.Date, flowPeriodEnd))
            .ThenBy(d => d.Date)
            .Select(d => (DateOnly?)d.Date)
            .FirstOrDefault();
    }

    private static int DaysApart(DateOnly a, DateOnly b) => Math.Abs(a.DayNumber - b.DayNumber);

    /// <summary>
    /// The currently-reported fact among a fiscal period's candidates. A 10-Q
    /// reports each flow line twice under that identity — the discrete quarter
    /// and the fiscal year-to-date — and a balance-sheet line carries the
    /// period-end instant alongside re-stated comparative instants. Prefer the
    /// span matching the period's granularity (instants span zero days and
    /// always qualify), then the candidate ending latest so a comparative
    /// column never stands in for the current one, then a canonical periodic
    /// source and the latest restatement among same-ending candidates (#1546).
    /// <paramref name="units"/> are those of the whole statement, which settle a line
    /// one filing states in two currencies.
    /// </summary>
    public static FinancialFact PickCurrentlyReported(
        IEnumerable<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod,
        SeriesUnits units = null
    )
    {
        var candidates = facts.ToList();

        // A source stamp never turns a cumulative or inception duration into
        // one quarter or one fiscal year.
        candidates = candidates
            .Where(f =>
            {
                if (f.PeriodType != FactPeriodType.Duration)
                    return true;
                var spanDays = f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber;
                return spanDays is >= 0 and <= MaxSupportedDurationDays;
            })
            .ToList();
        if (candidates.Count == 0)
            return null;

        // The anchor applies MeasuresGranularity too, so the two must stay ONE
        // expression: a line the pick would reject must never set the endpoint.
        var preferred = candidates
            .Where(f => f.PeriodEnd == f.PeriodStart || MeasuresGranularity(f, fiscalPeriod))
            .ToList();
        if (preferred.Count == 0)
            return null;
        candidates = preferred;

        // A period a measured span already covers is never read off a point
        // disclosure in the same bucket, whose date can fall after the period end
        // and would win the ordering below. Point-only buckets — every
        // balance-sheet concept — are untouched.
        var spans = candidates.Where(f => f.PeriodEnd > f.PeriodStart).ToList();
        if (spans.Count > 0)
            candidates = spans;

        // A quarterly filing can recast the same balance date. Annual-form preference
        // applies to measured yearly flows, not to a point-in-time balance.
        var ranked = candidates
            .OrderByDescending(f => f.PeriodEnd)
            .ThenBy(f =>
                f.PeriodStart == f.PeriodEnd
                    ? FinancialFactSourcePriority.Rank(f.Form)
                    : FinancialFactSourcePriority.StatementRank(f.Form, fiscalPeriod)
            )
            .ThenByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber);
        return (units ?? new SeriesUnits(candidates)).Settle(ranked).FirstOrDefault();
    }

    /// <summary>
    /// One renderable fact per concept. Concepts whose candidates do not prove
    /// the requested period are omitted so a line can fall through to its next
    /// declared tag variant.
    /// </summary>
    public static Dictionary<Guid, FinancialFact> PickCurrentlyReportedByConcept(
        IEnumerable<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod
    )
    {
        var statement = facts.ToList();
        return PickCurrentlyReportedByConcept(statement, fiscalPeriod, new SeriesUnits(statement));
    }

    /// <summary>
    /// The same pick over <paramref name="units"/> of the statement as filed, for a caller that has replaced figures since.
    /// </summary>
    public static Dictionary<Guid, FinancialFact> PickCurrentlyReportedByConcept(
        IEnumerable<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod,
        SeriesUnits units
    )
    {
        return facts
            .GroupBy(f => f.AliasRankConceptId)
            .Select(g => new
            {
                ConceptId = g.Key,
                Fact = PickCurrentlyReported(g, fiscalPeriod, units),
            })
            .Where(x => x.Fact != null)
            .ToDictionary(x => x.ConceptId, x => x.Fact!);
    }

    /// <summary>
    /// Removes a dimensionless full-year value reported by an interim filing when the annual
    /// filing reports one different value for the exact concept, unit and span only through a
    /// dimension-qualified context. Neither value proves a consolidated total, so statement
    /// surfaces fail closed instead of publishing the later interim value as annual.
    /// </summary>
    public static List<FinancialFact> RejectAmbiguousInterimAnnualFacts(
        IReadOnlyCollection<FinancialFact> renderableFacts,
        IReadOnlyCollection<FinancialFact> allEvidence,
        SecFiscalPeriod fiscalPeriod
    )
    {
        if (fiscalPeriod != SecFiscalPeriod.FullYear)
            return renderableFacts.ToList();

        var rejected = renderableFacts
            .Where(f =>
                string.IsNullOrEmpty(f.DimensionsKey)
                && FinancialFactSourcePriority.IsInterimPeriodicForm(f.Form)
                && MeasuresGranularity(f, fiscalPeriod)
            )
            .Where(candidate =>
            {
                var annualEvidence = allEvidence
                    .Where(f =>
                        f.FinancialConceptId == candidate.FinancialConceptId
                        && f.Unit == candidate.Unit
                        && f.PeriodStart == candidate.PeriodStart
                        && f.PeriodEnd == candidate.PeriodEnd
                        && FinancialFactSourcePriority.IsAnnualPeriodicForm(f.Form)
                    )
                    .ToList();

                if (annualEvidence.Any(f => string.IsNullOrEmpty(f.DimensionsKey)))
                    return false;

                var dimensionalValues = annualEvidence
                    .Where(f => !string.IsNullOrEmpty(f.DimensionsKey))
                    .Select(f => f.Value)
                    .Distinct()
                    .Take(2)
                    .ToList();
                return dimensionalValues.Count == 1 && dimensionalValues[0] != candidate.Value;
            })
            .ToHashSet();

        return renderableFacts.Where(f => !rejected.Contains(f)).ToList();
    }

    /// <summary>
    /// The fact to render for a line: the first reported variant, otherwise the
    /// first derived variant, or null when the company reported none of them.
    /// </summary>
    public static FinancialFact PickFact(
        StatementLine line,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
    ) => PickConceptFact(line, conceptIdByKey, factByConceptId).Fact;

    /// <summary>
    /// <see cref="PickFact"/> with the concept variant the fact was reported under, which decides
    /// how the value is read (a cover-page count and a balance-sheet count share one line). The
    /// revenue line reads a bank's net interest plus noninterest income where revenue is missing
    /// or partial (<see cref="BankTopLine.PickForPeriod"/>); that sum has no concept variant. A
    /// gross profit holding the period's operating income reads Revenue − Cost of Revenue
    /// (<see cref="MistaggedGrossProfitReplacement"/>). The depreciation-and-amortization line
    /// reads the stand-in the caller folded in, the sum of its two parts or the line that includes
    /// impairment, where no concept states the period (<see cref="DepreciationTotal.ForStatement"/>). <paramref name="operatingCostsClaimant"/>
    /// is the line the issuer's operating costs continue (<see cref="OperatingCostsContinuation"/>):
    /// that line reads the operating costs where it has no fact, and their own line is omitted.
    /// <paramref name="derivedOperatingIncomeRounding"/> is
    /// <see cref="DerivedOperatingIncomeRounding"/> over the statement's fiscal year.
    /// </summary>
    public static (FinancialConceptAliases.ConceptRef Concept, FinancialFact Fact) PickConceptFact(
        StatementLine line,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId,
        string operatingCostsClaimant = null,
        decimal derivedOperatingIncomeRounding = 1m
    )
    {
        if (
            operatingCostsClaimant != null
            && line.Alias == OperatingCostsContinuation.OperatingCostsAlias
        )
            return (null, null);

        var picked = PickVariant(line.Concepts, conceptIdByKey, factByConceptId);
        if (picked.Fact == null && line.Alias == operatingCostsClaimant)
            return PickAliasVariant(
                OperatingCostsContinuation.OperatingCostsAlias,
                conceptIdByKey,
                factByConceptId
            );
        if (line.Alias == GrossProfitMistag.GrossProfitAlias && picked.Fact != null)
            return
                MistaggedGrossProfitReplacement(
                    picked.Fact,
                    conceptIdByKey,
                    factByConceptId,
                    derivedOperatingIncomeRounding
                )
                    is { } replaced
                ? (picked.Concept, replaced)
                : picked;
        if (picked.Fact == null && DepreciationTotal.IsFamily(line.Concepts))
            foreach (var standInId in DepreciationTotal.StandInConceptIds)
                if (factByConceptId.TryGetValue(standInId, out var standIn))
                    return (null, standIn);
        // A line with an anchored stand-in reads the one the caller folded in where none of its concepts states the
        // period (AnchoredStandIn.ForStatement), the first definition's in fold order.
        if (picked.Fact == null)
            foreach (var anchoredStandIn in AnchoredStandIns.ForAll(line.Concepts))
                if (factByConceptId.TryGetValue(anchoredStandIn.ConceptId, out var anchored))
                    return (null, anchored);
        // A statement holds a continuing operations' figure only where its filing proves it the
        // whole (ContinuingOperationsEps.ForStatement), and the diluted EPS line reads it there.
        if (picked.Fact == null && ContinuingOperationsEps.IsFamily(line.Concepts))
        {
            var continuing = PickVariant(
                [ContinuingOperationsEps.ContinuingRef],
                conceptIdByKey,
                factByConceptId
            );
            if (continuing.Fact != null)
                return continuing;
        }
        if (line.Alias != BankTopLine.RevenueAlias)
            return picked;

        var topLine = BankTopLine.PickForPeriod(
            picked.Fact,
            PickAliasFact(BankTopLine.NetInterestIncomeAlias, conceptIdByKey, factByConceptId),
            PickAliasFact(BankTopLine.NoninterestIncomeAlias, conceptIdByKey, factByConceptId),
            PickAliasFact(BankTopLine.InterestExpenseAlias, conceptIdByKey, factByConceptId)
        );
        // A quarter the filing states through its parts wins over one worked out as first filed, as a
        // stated quarter always does.
        if (
            picked.Fact?.AsFirstFiled == true
            && StatedBankSum(conceptIdByKey, factByConceptId) is { } stated
        )
            return (null, stated);
        return ReferenceEquals(topLine, picked.Fact) ? picked : (null, topLine);
    }

    /// <summary>
    /// The bank sum of the two parts the period's filings state, or null where either is missing or was
    /// worked out from longer figures.
    /// </summary>
    public static FinancialFact StatedBankSum(
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
    ) =>
        BankTopLine.PickForPeriod(
            null,
            PickAliasFact(BankTopLine.NetInterestIncomeAlias, conceptIdByKey, factByConceptId),
            PickAliasFact(BankTopLine.NoninterestIncomeAlias, conceptIdByKey, factByConceptId)
        )
            is { } sum
        && !StatementQuarterDerivation.IsDerived(sum)
            ? sum
            : null;

    /// <summary>
    /// True when the company reported one of the line's concepts in some period. The revenue line
    /// also counts a bank that reported both net interest and noninterest income, which stand in
    /// for it (<see cref="BankTopLine"/>).
    /// </summary>
    public static bool IsEverReported(
        StatementLine line,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlySet<Guid> reportedConceptIds
    )
    {
        bool Reported(IEnumerable<FinancialConceptAliases.ConceptRef> concepts) =>
            concepts.Any(r =>
                conceptIdByKey.TryGetValue((r.Taxonomy, r.Tag), out var id)
                && reportedConceptIds.Contains(id)
            );
        bool AliasReported(string alias) =>
            FinancialConceptAliases.TryResolve(alias, out var concepts) && Reported(concepts);

        return Reported(line.Concepts)
            || (
                line.Alias == BankTopLine.RevenueAlias
                && AliasReported(BankTopLine.NetInterestIncomeAlias)
                && AliasReported(BankTopLine.NoninterestIncomeAlias)
            );
    }

    /// <summary>
    /// What a statement shows instead of <paramref name="grossProfit"/> when that fact holds the
    /// period's operating income (<see cref="GrossProfitMistag"/>): Revenue − Cost of Revenue over
    /// the same exact span and unit, derived (no form or accession) and filed with its later
    /// input. Null when the line keeps its fact. A derived operating income matches within
    /// <paramref name="derivedOperatingIncomeRounding"/>, the rounding of what it subtracts.
    /// </summary>
    public static FinancialFact MistaggedGrossProfitReplacement(
        FinancialFact grossProfit,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId,
        decimal derivedOperatingIncomeRounding = 1m
    )
    {
        var income = PickAliasFact(
            GrossProfitMistag.OperatingIncomeAlias,
            conceptIdByKey,
            factByConceptId
        );
        var revenue = PickAliasFact(
            GrossProfitMistag.RevenueAlias,
            conceptIdByKey,
            factByConceptId
        );
        var cost = PickAliasFact(
            GrossProfitMistag.CostOfRevenueAlias,
            conceptIdByKey,
            factByConceptId
        );
        if (
            // A quarter as first filed is on another basis than the cost beside it.
            revenue?.AsFirstFiled == true
            || !SameSpan(grossProfit, income)
            || !SameSpan(grossProfit, revenue)
            || !SameSpan(grossProfit, cost)
        )
            return null;

        var derived = revenue.Value - cost.Value;
        var rounding = StatementQuarterDerivation.IsDerived(income)
            ? derivedOperatingIncomeRounding
            : 1m;
        if (
            !GrossProfitMistag.IsOperatingIncome(grossProfit.Value, income.Value, derived, rounding)
        )
            return null;

        var replacement = grossProfit.RestampedAsComputed(
            grossProfit.FiscalYear,
            grossProfit.FiscalPeriod
        );
        replacement.Value = derived;
        replacement.Form = null;
        replacement.AccessionNumber = null;
        replacement.DocumentId = null;
        replacement.FiledDate =
            revenue.FiledDate >= cost.FiledDate ? revenue.FiledDate : cost.FiledDate;
        return replacement;
    }

    /// <summary>
    /// True when the gross-profit line reads Revenue − Cost of Revenue for this period because its
    /// tagged figure is the operating income (<see cref="MistaggedGrossProfitReplacement"/>).
    /// </summary>
    public static bool ReplacesMistaggedGrossProfit(
        StatementLine line,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId,
        decimal derivedOperatingIncomeRounding = 1m
    ) =>
        line.Alias == GrossProfitMistag.GrossProfitAlias
        && PickVariant(line.Concepts, conceptIdByKey, factByConceptId).Fact is { } grossProfit
        && MistaggedGrossProfitReplacement(
            grossProfit,
            conceptIdByKey,
            factByConceptId,
            derivedOperatingIncomeRounding
        ) != null;

    /// <summary>
    /// The rounding a derived operating-income quarter inherits: the coarsest of the longer spans
    /// (year to date or full year) it subtracts, each read at its latest canonical filing. A
    /// filing's facts carry the fiscal year they measure, so a later 10-K's rounded restatement
    /// lands in the year too (EBS FY2016: 105,522,000, then 105,500,000).
    /// </summary>
    public static decimal DerivedOperatingIncomeRounding(
        IEnumerable<FinancialFact> yearFacts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        if (
            !FinancialConceptAliases.TryResolve(
                GrossProfitMistag.OperatingIncomeAlias,
                out var concepts
            )
        )
            return 1m;
        var conceptIds = concepts
            .Select(c =>
                conceptIdByKey.TryGetValue((c.Taxonomy, c.Tag), out var id) ? id : (Guid?)null
            )
            .OfType<Guid>()
            .ToHashSet();
        return yearFacts
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.DimensionsKey == ""
                && !StatementQuarterDerivation.IsDerived(f)
                && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                    is > FiscalPeriodSpanDays.MaxQuarter
                        and <= FiscalPeriodSpanDays.MaxAnnual
            )
            .GroupBy(f => (f.FinancialConceptId, f.PeriodStart, f.PeriodEnd, f.Unit))
            .Select(g =>
                g.OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                    .First()
                    .Value
            )
            .Select(GrossProfitMistag.RoundingUnit)
            .DefaultIfEmpty(1m)
            .Max();
    }

    private static bool SameSpan(FinancialFact left, FinancialFact right) =>
        right != null
        && left.PeriodStart == right.PeriodStart
        && left.PeriodEnd == right.PeriodEnd
        && string.Equals(left.Unit, right.Unit, StringComparison.Ordinal);

    private static FinancialFact PickAliasFact(
        string alias,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
    ) => PickAliasVariant(alias, conceptIdByKey, factByConceptId).Fact;

    private static (
        FinancialConceptAliases.ConceptRef Concept,
        FinancialFact Fact
    ) PickAliasVariant(
        string alias,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
    ) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? PickVariant(concepts, conceptIdByKey, factByConceptId)
            : (null, null);

    private static (FinancialConceptAliases.ConceptRef Concept, FinancialFact Fact) PickVariant(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
    )
    {
        (FinancialConceptAliases.ConceptRef, FinancialFact) derivedFallback = (null, null);
        foreach (var reference in concepts)
        {
            if (
                conceptIdByKey.TryGetValue((reference.Taxonomy, reference.Tag), out var conceptId)
                && factByConceptId.TryGetValue(conceptId, out var fact)
            )
            {
                // A second half is worked out only for a tag whose year and first half the filings state,
                // so it keeps the measure they show; a later tag's stated second half may be another one.
                if (
                    !StatementQuarterDerivation.IsDerived(fact)
                    || fact.FiscalPeriod == SecFiscalPeriod.H2
                )
                    return (StatedUnder(reference, conceptId, fact), fact);
                if (derivedFallback.Item2 == null)
                    derivedFallback = (reference, fact);
            }
        }
        return derivedFallback;

        // A total standing in a part's place is named by the tag its filing states it under.
        FinancialConceptAliases.ConceptRef StatedUnder(
            FinancialConceptAliases.ConceptRef place,
            Guid placeId,
            FinancialFact fact
        ) =>
            fact.FinancialConceptId == placeId
                ? place
                : concepts.FirstOrDefault(concept =>
                    conceptIdByKey.TryGetValue((concept.Taxonomy, concept.Tag), out var id)
                    && id == fact.FinancialConceptId
                ) ?? place;
    }
}
