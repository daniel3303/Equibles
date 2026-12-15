using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Rejects Company Facts rows whose source is demonstrably lower-quality than another row for
/// the same actual period. Rejected natural keys are also deleted during a versioned replay so a
/// bad value already in the store cannot remain selectable.
/// </summary>
/// <remarks>
/// The lower-priority rule is keyed on the source RANK, not on a named form. It began as a
/// DEF 14A rule, and the form that broke it was a PRE 14A: Company Facts states the form name
/// verbatim, an unmapped name becomes <see cref="DocumentType.Other" />, and both land at the
/// same lowest rank while only one was being rejected. RealReal's preliminary proxy restated
/// five fiscal years of NetIncomeLoss with the sign flipped and a thousand-fold scale
/// (FY2025: +41,799,000,000 against the 10-K's -41,799,000), which the scale rule cannot catch
/// because it requires the candidate and the quarter sum to share a sign. Anything a periodic
/// report already states for the exact same period adds nothing, so rank decides.
/// Two further rules need no rank: a period ending after its filing date is a schedule, not a
/// report, and a filing whose restatements are a scale factor off two agreeing earlier filings
/// is refused whole for that series (<see cref="MisscaledAccessions" />). Neither a balance the
/// <see cref="BalanceSheetEvaluator" /> refused nor a liability line its own totals make impossible
/// (<see cref="ExceedsItsOwnBalanceSheet" />) casts a vote; the second is judged by the evaluator
/// alone, so it is refused here for no other reason.
/// </remarks>
internal static class FinancialFactImportQualityFilter
{
    private const int MinAnnualDays = 350;
    private const int MaxAnnualDays = 380;
    private const int MinQuarterDays = 80;
    private const int MaxQuarterDays = 100;
    private const int MinimumQuarterCount = 3;
    private const decimal ScaleMatchTolerance = 0.05m;
    private const decimal MinimumScaledQuarterRatio = 0.1m;
    private const decimal MaximumScaledQuarterRatio = 10m;

    // FinancialFactSourcePriority: periodic reports rank 0, 8-K/6-K rank 1, everything else
    // (proxies, registration statements, prospectuses, and any form name Company Facts states
    // that DocumentType does not map) ranks last.
    private const int LowestSourceRank = 2;

    private static readonly decimal[] SuspectScaleFactors = [1_000m, 1_000_000m];

    // A filing's value for a period two or more earlier filings agree on is the reference the
    // filing is judged against; one earlier filing alone could itself be the mis-scaled one.
    private const int MinimumCorroboratingAccessions = 2;

    // A liability line loses its vote only above twice its filing's total liabilities and ten times its
    // total assets, so an insolvent filer's debt, a typo just past the total (Alpha Investment's
    // current liabilities of 5,019,540 beside 5,019,440) and a line beside a mis-tagged total keep it.
    private const decimal ImpossibleLiabilityToLiabilities = 2m;
    private const decimal ImpossibleLiabilityToAssets = 10m;

    /// <summary>
    /// Filters <paramref name="facts"/>, of which the balance-sheet evaluator has already refused
    /// <paramref name="refusedBalances"/> on the complete raw evidence. The vote runs after it, never
    /// before: a vote's outcome is no evidence for the evaluator.
    /// </summary>
    internal static FilterResult Apply(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds,
        IReadOnlySet<FactKey> refusedBalances = null
    )
    {
        var rejected = new HashSet<FinancialFact>();
        var outvoted = new Dictionary<FinancialFact, Outvote>();
        var aliasFamilies = BuildAliasFamilies(conceptIds);

        // A period that ends after its own filing date is a schedule or forecast disclosure
        // (CleanSpark's 2023 10-K tags expected amortization through FY2028), never a reported
        // period; left in, it becomes the "latest" period of every statement reader.
        foreach (var fact in facts)
        {
            if (fact.FiledDate != default && fact.PeriodEnd > fact.FiledDate)
                rejected.Add(fact);
        }

        var refused = facts
            .Where(f => refusedBalances?.Contains(FactKey.Of(f)) == true)
            .ToHashSet();
        rejected.UnionWith(refused);
        var impossible = ExceedsItsOwnBalanceSheet(facts, conceptIds)
            .Where(f => !refused.Contains(f))
            .ToHashSet();

        foreach (
            var series in facts.GroupBy(f =>
                (
                    f.EquityIssuerId,
                    ConceptFamily(f.FinancialConceptId, aliasFamilies),
                    f.Unit,
                    f.DimensionsKey
                )
            )
        )
        {
            var rows = series.ToList();
            foreach (var candidate in rows.Where(IsAnnualDuration))
            {
                if (HasCorroboratedScaleError(candidate, rows))
                    rejected.Add(candidate);
            }

            // A balance its own sheet makes impossible casts no vote: two 10-Qs repeating Solitron
            // Devices' long-term debt a thousand-fold outvoted the 10-K that stated it right. A
            // figure refused for another reason still counts against its filing, so National
            // HealthCare's FY2025 10-K, which restated two earlier years a million-fold, goes
            // whole.
            var judged = rows.Where(f => !impossible.Contains(f)).ToList();
            foreach (
                var vote in MisscaledAccessions(judged.Where(f => !refused.Contains(f)).ToList())
            )
            {
                foreach (var fact in judged.Where(f => f.AccessionNumber == vote.Accession))
                {
                    rejected.Add(fact);
                    outvoted[fact] = vote;
                }
            }
        }

        var scaleClean = facts.Where(f => !rejected.Contains(f)).ToList();
        foreach (
            var period in scaleClean.GroupBy(f =>
                (
                    f.EquityIssuerId,
                    f.FinancialConceptId,
                    f.Unit,
                    f.PeriodType,
                    f.PeriodStart,
                    f.PeriodEnd,
                    f.DimensionsKey
                )
            )
        )
        {
            if (!period.Any(f => FinancialFactSourcePriority.Rank(f.Form) == 0))
                continue;

            foreach (
                var restatement in period.Where(f =>
                    FinancialFactSourcePriority.Rank(f.Form) == LowestSourceRank
                )
            )
                rejected.Add(restatement);
        }

        return new FilterResult(
            facts.Where(f => !rejected.Contains(f)).ToList(),
            facts.Where(rejected.Contains).ToList(),
            outvoted
        );
    }

    private static IReadOnlyDictionary<Guid, Guid> BuildAliasFamilies(
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    )
    {
        var neighbours = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var alias in FinancialConceptAliases.SupportedAliases)
        {
            if (!FinancialConceptAliases.TryResolve(alias, out var concepts))
                continue;

            var ids = concepts
                .Select(c => conceptIds.GetValueOrDefault((c.Taxonomy, c.Tag)))
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
            if (ids.Count < 2)
                continue;

            var first = ids[0];
            foreach (var id in ids)
            {
                neighbours.TryAdd(id, []);
                neighbours[id].Add(first);
                neighbours[first].Add(id);
            }
        }

        var familyByConcept = new Dictionary<Guid, Guid>();
        foreach (var conceptId in neighbours.Keys)
        {
            if (familyByConcept.ContainsKey(conceptId))
                continue;

            var component = new List<Guid>();
            var pending = new Stack<Guid>();
            pending.Push(conceptId);
            while (pending.TryPop(out var current))
            {
                if (familyByConcept.ContainsKey(current))
                    continue;

                familyByConcept[current] = Guid.Empty;
                component.Add(current);
                foreach (var neighbour in neighbours[current])
                    pending.Push(neighbour);
            }

            var familyId = component.Min();
            foreach (var member in component)
                familyByConcept[member] = familyId;
        }

        return familyByConcept;
    }

    private static Guid ConceptFamily(
        Guid conceptId,
        IReadOnlyDictionary<Guid, Guid> aliasFamilies
    ) => aliasFamilies.GetValueOrDefault(conceptId, conceptId);

    private static bool HasCorroboratedScaleError(
        FinancialFact candidate,
        IReadOnlyCollection<FinancialFact> series
    )
    {
        if (!LooksLikeCurrency(candidate.Unit) || candidate.Value == 0)
            return false;

        var earlierAnnuals = series
            .Where(f =>
                f != candidate
                && IsAnnualDuration(f)
                && f.PeriodStart == candidate.PeriodStart
                && f.PeriodEnd == candidate.PeriodEnd
                && f.FiledDate < candidate.FiledDate
                && f.AccessionNumber != candidate.AccessionNumber
                && FinancialFactSourcePriority.Rank(f.Form) == 0
                && f.Value != 0
            )
            .OrderBy(f => f.FinancialConceptId == candidate.FinancialConceptId ? 0 : 1)
            .ThenByDescending(f => f.FiledDate)
            .ThenByDescending(f => f.AccessionNumber)
            .ThenBy(f => f.FinancialConceptId)
            .ToList();
        if (earlierAnnuals.Count == 0)
            return false;

        var quarterRows = series
            .Where(f =>
                f.PeriodType == FactPeriodType.Duration
                && f.PeriodStart >= candidate.PeriodStart
                && f.PeriodEnd <= candidate.PeriodEnd
                && SpanDays(f) >= MinQuarterDays
                && SpanDays(f) <= MaxQuarterDays
            )
            .GroupBy(f => (f.PeriodStart, f.PeriodEnd))
            .Select(g =>
                g.OrderBy(f => f.FinancialConceptId == candidate.FinancialConceptId ? 0 : 1)
                    .ThenBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber)
                    .ThenBy(f => f.FinancialConceptId)
                    .First()
            )
            .ToList();
        if (quarterRows.Count < MinimumQuarterCount)
            return false;

        var quarterSum = SaturatingSum(quarterRows.Select(f => f.Value));
        var quarterMagnitude = SaturatingSum(quarterRows.Select(f => Magnitude(f.Value)));
        if (
            quarterMagnitude == 0
            || quarterSum == 0
            || Math.Sign(quarterSum) != Math.Sign(candidate.Value)
        )
            return false;

        foreach (var reference in earlierAnnuals)
        {
            if (Math.Sign(reference.Value) != Math.Sign(candidate.Value))
                continue;

            foreach (var scaleFactor in SuspectScaleFactors)
            {
                var scaledCandidate = candidate.Value / scaleFactor;
                if (!ApproximatelyEqual(scaledCandidate, reference.Value))
                    continue;

                var scaledQuarterRatio = Magnitude(scaledCandidate) / quarterMagnitude;
                if (
                    scaledQuarterRatio >= MinimumScaledQuarterRatio
                    && scaledQuarterRatio <= MaximumScaledQuarterRatio
                )
                    return true;
            }
        }

        return false;
    }

    // Liability lines above twice their own filing's total liabilities and ten times its total
    // assets at that date: the line or the totals are off, so it is no witness against another
    // filing (Solitron Devices' long-term debt of 3,684,000 tagged a thousand-fold beside
    // liabilities of 6,904,000). Which of them is off is the evaluator's to say: Hill-Rom's lease
    // of 73,300,000 is right beside totals tagged in millions. A line of a filing without both
    // totals at that date, or whose totals another filing shows mis-scaled (UnderstatedTotals),
    // keeps its vote.
    private static IEnumerable<FinancialFact> ExceedsItsOwnBalanceSheet(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    )
    {
        var liabilityLines = ConceptIdsOf(
                FinancialStatementConcepts.LiabilityComponents.SelectMany(line => line.Concepts),
                conceptIds
            )
            .Concat(
                BalanceSheetDebtConcepts.Debt.Select(tag =>
                    conceptIds.GetValueOrDefault((FactTaxonomy.UsGaap, tag))
                )
            )
            .Where(id => id != Guid.Empty)
            .ToHashSet();
        var liabilitiesTotals = TotalsByFilingDate(
            facts,
            AliasConceptIds("total-liabilities", conceptIds)
        );
        var assetsTotals = TotalsByFilingDate(facts, AliasConceptIds("total-assets", conceptIds));
        var understated = UnderstatedTotals(liabilitiesTotals)
            .Concat(UnderstatedTotals(assetsTotals))
            .ToHashSet();

        foreach (var fact in facts)
        {
            if (
                fact.PeriodType != FactPeriodType.Instant
                || fact.DimensionsKey != string.Empty
                || fact.Value <= 0
                || !LooksLikeCurrency(fact.Unit)
                || !liabilityLines.Contains(fact.FinancialConceptId)
                || understated.Contains((fact.EquityIssuerId, fact.AccessionNumber))
            )
                continue;

            var key = (fact.EquityIssuerId, fact.AccessionNumber, fact.PeriodEnd, fact.Unit);
            if (
                liabilitiesTotals.TryGetValue(key, out var liabilities)
                && assetsTotals.TryGetValue(key, out var assets)
                && fact.Value > ImpossibleLiabilityToLiabilities * liabilities
                && fact.Value > ImpossibleLiabilityToAssets * assets
            )
                yield return fact;
        }
    }

    // A filing's consolidated total at each of its balance-sheet dates; the larger figure when it
    // states two, so a disagreement inside one filing never makes a line look impossible.
    private static Dictionary<
        (Guid Issuer, string Accession, DateOnly End, string Unit),
        decimal
    > TotalsByFilingDate(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> totalConceptIds
    ) =>
        facts
            .Where(f =>
                totalConceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Instant
                && f.DimensionsKey == string.Empty
            )
            .GroupBy(f => (f.EquityIssuerId, f.AccessionNumber, f.PeriodEnd, f.Unit))
            .ToDictionary(g => g.Key, g => g.Max(f => f.Value));

    // Filings that state a total a thousand- or million-fold below another filing's for the same
    // date: their totals carry the scale error, so their lines are not judged by them (Atrion's
    // FY2023 10-K tagged total assets of 260,825 beside its earlier filings' 264,712,000 and its
    // 10-Qs' 260,825,000).
    private static IEnumerable<(Guid Issuer, string Accession)> UnderstatedTotals(
        Dictionary<(Guid Issuer, string Accession, DateOnly End, string Unit), decimal> totals
    ) =>
        totals
            .GroupBy(total => (total.Key.Issuer, total.Key.End, total.Key.Unit))
            .SelectMany(date =>
                date.Where(total =>
                    date.Any(other =>
                        other.Value > total.Value && IsSuspectScaleOf(total.Value, other.Value)
                    )
                )
            )
            .Select(total => (total.Key.Issuer, total.Key.Accession));

    private static IReadOnlySet<Guid> AliasConceptIds(
        string alias,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    ) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? ConceptIdsOf(concepts, conceptIds).Where(id => id != Guid.Empty).ToHashSet()
            : new HashSet<Guid>();

    private static IEnumerable<Guid> ConceptIdsOf(
        IEnumerable<FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIds
    ) => concepts.Select(c => conceptIds.GetValueOrDefault((c.Taxonomy, c.Tag)));

    // Accessions whose every restatement of a period that other filings agree on is a thousand-fold
    // (or million-fold) off that agreed value, where the agreeing filings outnumber those stating
    // the accession's own value. FinVolution's FY2025 20-F tagged Revenues in thousands of CNY: it
    // restated FY2023 and FY2024 at 1/1000 of the figures its two earlier 20-Fs share, and its
    // FY2025 figure, which only it states, carries the same error. The whole filing is refused for
    // the series rather than rescaled; a missing value is never estimated. One agreeing period, a
    // difference that is not a scale factor, or a tie between the two camps keeps the filing: a tie
    // cannot say which camp is mis-scaled, and refusing both would delete the series.
    internal static IEnumerable<Outvote> MisscaledAccessions(IReadOnlyList<FinancialFact> series)
    {
        if (series.Count == 0 || !LooksLikeCurrency(series[0].Unit))
            yield break;

        var stated = series.Where(f => f.Value != 0).ToList();
        var periods = stated
            .GroupBy(f => (f.PeriodType, f.PeriodStart, f.PeriodEnd))
            .ToDictionary(g => g.Key, g => new PeriodVotes(g));

        foreach (var filing in stated.GroupBy(f => f.AccessionNumber))
        {
            var misses = new List<OutvotedPeriod>();
            var consistent = false;
            foreach (var own in filing.GroupBy(f => (f.PeriodType, f.PeriodStart, f.PeriodEnd)))
            {
                var period = periods[own.Key];
                if (period.CorroboratedValueWithout(filing.Key, own) is not { } reference)
                    continue;

                foreach (var fact in own)
                {
                    var ownSupport = period.Support(fact.Value);
                    if (
                        ApproximatelyEqual(fact.Value, reference.Value)
                        || !IsSuspectScaleOf(fact.Value, reference.Value)
                        || reference.Support <= ownSupport
                    )
                    {
                        consistent = true;
                        break;
                    }
                    misses.Add(
                        new OutvotedPeriod(
                            fact,
                            ownSupport,
                            reference.Support,
                            period.Witnesses(reference.Value, filing.Key)
                        )
                    );
                }
                if (consistent)
                    break;
            }

            if (!consistent && misses.Count > 0)
                yield return new Outvote(filing.Key, misses);
        }
    }

    // One period's figures, counted once per distinct value: an issuer whose every pricing
    // supplement repeats its balance sheet states one date in over a thousand filings.
    private sealed class PeriodVotes(IEnumerable<FinancialFact> facts)
    {
        // Distinct values in the order the period first states them, which breaks a tie in support.
        private readonly List<(
            decimal Value,
            List<(int Position, FinancialFact Fact)> Facts
        )> _values =
        [
            .. facts
                .Select((fact, position) => (Position: position, Fact: fact))
                .GroupBy(entry => entry.Fact.Value)
                .Select(value => (value.Key, value.ToList())),
        ];

        private readonly Dictionary<decimal, int> _support = [];

        // How many filings state about this value.
        public int Support(decimal value)
        {
            if (!_support.TryGetValue(value, out var support))
                _support[value] = support = _values
                    .Where(other => ApproximatelyEqual(other.Value, value))
                    .SelectMany(other => other.Facts)
                    .Select(entry => entry.Fact.AccessionNumber)
                    .Distinct()
                    .Count();
            return support;
        }

        // The value stated by the most filings other than this one, when at least two agree on it.
        public (decimal Value, int Support)? CorroboratedValueWithout(
            string accession,
            IEnumerable<FinancialFact> own
        )
        {
            var ownValues = own.Select(fact => fact.Value).Distinct().ToList();
            (decimal Value, int Support, int Position)? best = null;
            foreach (var (value, stated) in _values)
            {
                var first = stated.FindIndex(entry => entry.Fact.AccessionNumber != accession);
                if (first < 0)
                    continue;
                var position = stated[first].Position;
                var support =
                    Support(value)
                    - (ownValues.Exists(mine => ApproximatelyEqual(mine, value)) ? 1 : 0);
                if (
                    best == null
                    || support > best.Value.Support
                    || (support == best.Value.Support && position < best.Value.Position)
                )
                    best = (value, support, position);
            }
            return best is { Support: >= MinimumCorroboratingAccessions }
                ? (best.Value.Value, best.Value.Support)
                : null;
        }

        // As many filings stating the value as corroborate it, the earliest filed: enough to read the
        // vote back without listing every filing that cast one.
        public IReadOnlyList<FinancialFact> Witnesses(decimal value, string accession) =>
            [
                .. _values
                    .Where(other => ApproximatelyEqual(other.Value, value))
                    .SelectMany(other => other.Facts)
                    .Select(entry => entry.Fact)
                    .Where(fact => fact.AccessionNumber != accession)
                    .OrderBy(fact => fact.FiledDate)
                    .ThenBy(fact => fact.AccessionNumber, StringComparer.Ordinal)
                    .DistinctBy(fact => fact.AccessionNumber)
                    .Take(MinimumCorroboratingAccessions),
            ];
    }

    private static bool IsSuspectScaleOf(decimal value, decimal reference)
    {
        if (Math.Sign(value) != Math.Sign(reference))
            return false;
        foreach (var factor in SuspectScaleFactors)
        {
            if (
                ApproximatelyEqual(value / factor, reference)
                || ApproximatelyEqual(value, reference / factor)
            )
                return true;
        }
        return false;
    }

    private static bool IsAnnualDuration(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && SpanDays(fact) >= MinAnnualDays
        && SpanDays(fact) <= MaxAnnualDays;

    private static int SpanDays(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;

    private static bool LooksLikeCurrency(string unit) =>
        unit is { Length: 3 } && unit.All(char.IsAsciiLetterUpper);

    private static bool ApproximatelyEqual(decimal left, decimal right)
    {
        var denominator = Math.Max(Magnitude(left), Magnitude(right));
        return denominator > 0 && Magnitude(left - right) / denominator <= ScaleMatchTolerance;
    }

    private static decimal Magnitude(decimal value) =>
        value == decimal.MinValue ? decimal.MaxValue : Math.Abs(value);

    private static decimal SaturatingSum(IEnumerable<decimal> values)
    {
        var result = 0m;
        foreach (var value in values)
        {
            if (value > 0 && result > decimal.MaxValue - value)
                return decimal.MaxValue;
            if (value < 0 && result < decimal.MinValue - value)
                return decimal.MinValue;
            result += value;
        }
        return result;
    }

    internal sealed record FilterResult(
        IReadOnlyList<FinancialFact> Accepted,
        IReadOnlyList<FinancialFact> Rejected,
        IReadOnlyDictionary<FinancialFact, Outvote> Outvoted
    );

    /// <summary>A filing refused whole for one series, and the periods other filings outvoted it on.</summary>
    internal sealed record Outvote(string Accession, IReadOnlyList<OutvotedPeriod> Periods);

    /// <summary>
    /// The filing's figure, how many filings state it, how many state the figure that outvoted it,
    /// and the first of those.
    /// </summary>
    internal sealed record OutvotedPeriod(
        FinancialFact Fact,
        int StatedBy,
        int OutvotedBy,
        IReadOnlyList<FinancialFact> Witnesses
    );
}
