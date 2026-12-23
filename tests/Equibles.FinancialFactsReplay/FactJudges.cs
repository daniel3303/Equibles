using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Judges whether a Company Facts figure is at the right scale, using only the filer's own figures
/// as yardsticks. Each judge says Plausible only inside a band narrower than a thousand-fold, so a
/// figure and its thousand-fold scale error can never both pass, and Implausible only well outside
/// any value an honest filing reaches; everything between, and every figure a judge has no
/// yardstick for, is Unknown. Judges never call the filter under test.
/// </summary>
public sealed class FactJudges
{
    public static readonly IReadOnlyList<string> Names =
    [
        "total-assets",
        "own-balance-sheet",
        "own-filing-totals",
        "quarter-sum",
    ];

    // A balance-sheet line is at the right scale between 0.2% and 105% of the total it is part of; a
    // thousand-fold error of any line in that band leaves it.
    private const double LineFloor = 0.002;
    private const double LineCeiling = 1.05;

    // The breach thresholds of the filter's balance-sheet rule, which an insolvent filer's liabilities
    // never reach: above ten times total assets and twice total liabilities.
    private const double ImpossibleToAssets = 10;
    private const double ImpossibleLiabilityToLiabilities = 2;

    // Any figure, flows included, a thousand times its own filing's total assets.
    private const double ImpossibleFigureToOwnAssets = 1_000;

    // An annual flow against the sum of the quarters inside it.
    private const double QuarterSumImpossible = 100;
    private const double SameSignQuarterSumFloor = 0.5;
    private const double SameSignQuarterSumCeiling = 10;
    private const double MixedSignQuarterSumFloor = 0.1;
    private const double MixedSignQuarterSumCeiling = 2;

    private const decimal Tolerance = 0.05m;
    private static readonly decimal[] ScaleFactors = [1_000m, 1_000_000m];

    private readonly HashSet<Guid> _assetLines;
    private readonly HashSet<Guid> _liabilityLines;
    private readonly Dictionary<(string Accession, DateOnly End, string Unit), decimal> _ownAssets;
    private readonly Dictionary<
        (string Accession, DateOnly End, string Unit),
        decimal
    > _ownLiabilities;
    private readonly Dictionary<(DateOnly End, string Unit), decimal> _peerAssets;
    private readonly Dictionary<(DateOnly End, string Unit), decimal> _peerLiabilities;
    private readonly HashSet<string> _disputedAccessions;
    private readonly Dictionary<
        (Guid Concept, string Unit, string Dims),
        List<FinancialFact>
    > _durations;
    private readonly Dictionary<FinancialFact, Verdict[]> _cache = new(
        ReferenceEqualityComparer.Instance
    );

    public FactJudges(Filer filer)
    {
        var balanceSheet = FinancialStatementConcepts.For(FinancialStatementType.BalanceSheet);
        _assetLines = Ids(
            filer,
            balanceSheet.TakeWhile(line => line.Alias != "total-assets").SelectMany(l => l.Concepts)
        );
        _liabilityLines = Ids(
            filer,
            balanceSheet
                .SkipWhile(line => line.Alias != "total-assets")
                .Skip(1)
                .TakeWhile(line => line.Alias != "total-liabilities")
                .SelectMany(l => l.Concepts)
        );

        _ownAssets = OwnTotals(filer, AliasIds(filer, "total-assets"));
        _ownLiabilities = OwnTotals(filer, AliasIds(filer, "total-liabilities"));
        var disputedDates = new HashSet<(DateOnly, string)>();
        _disputedAccessions = [];
        foreach (var totals in new[] { _ownAssets, _ownLiabilities })
        {
            foreach (var date in totals.GroupBy(t => (t.Key.End, t.Key.Unit)))
            {
                foreach (var total in date)
                {
                    if (!date.Any(other => IsScaleOf(total.Value, other.Value)))
                        continue;
                    disputedDates.Add(date.Key);
                    _disputedAccessions.Add(total.Key.Accession);
                }
            }
        }
        _peerAssets = PeerTotals(_ownAssets, disputedDates);
        _peerLiabilities = PeerTotals(_ownLiabilities, disputedDates);

        _durations = filer
            .Facts.Where(f => f.PeriodType == FactPeriodType.Duration && LooksLikeCurrency(f.Unit))
            .GroupBy(f => (f.FinancialConceptId, f.Unit, f.DimensionsKey))
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    public Verdict[] Judge(FinancialFact fact)
    {
        if (_cache.TryGetValue(fact, out var cached))
            return cached;

        Verdict[] verdicts =
        [
            TotalAssets(fact),
            OwnBalanceSheet(fact),
            OwnFilingTotals(fact),
            QuarterSum(fact),
        ];
        return _cache[fact] = verdicts;
    }

    /// <summary>
    /// Implausible when any judge says so and none says Plausible, Plausible in the reverse case;
    /// judges that disagree leave the figure Unknown and are counted as a conflict.
    /// </summary>
    public static Verdict Combine(IReadOnlyList<Verdict> verdicts, out bool conflict)
    {
        var plausible = verdicts.Contains(Verdict.Plausible);
        var implausible = verdicts.Contains(Verdict.Implausible);
        conflict = plausible && implausible;
        if (conflict)
            return Verdict.Unknown;
        return implausible ? Verdict.Implausible
            : plausible ? Verdict.Plausible
            : Verdict.Unknown;
    }

    // A balance-sheet line against the total assets and liabilities the filer's filings agree on at
    // that date (their median; a date where two filings' totals are a scale factor apart has none).
    private Verdict TotalAssets(FinancialFact fact) =>
        IsBalanceSheetLine(fact)
            ? LineAgainstTotals(
                fact,
                _peerAssets.GetValueOrDefault((fact.PeriodEnd, fact.Unit)),
                _peerLiabilities.GetValueOrDefault((fact.PeriodEnd, fact.Unit))
            )
            : Verdict.Unknown;

    // A balance-sheet line against the totals its own filing states at that date. The filter's
    // balance-sheet rule refuses on the same evidence, so this judge cannot fault that rule.
    private Verdict OwnBalanceSheet(FinancialFact fact) =>
        IsBalanceSheetLine(fact) && !_disputedAccessions.Contains(fact.AccessionNumber)
            ? LineAgainstTotals(
                fact,
                _ownAssets.GetValueOrDefault((fact.AccessionNumber, fact.PeriodEnd, fact.Unit)),
                _ownLiabilities.GetValueOrDefault((fact.AccessionNumber, fact.PeriodEnd, fact.Unit))
            )
            : Verdict.Unknown;

    // Any currency figure, flows included, against its own filing's total assets at the period end.
    // One-sided: a small figure beside large assets is ordinary, so nothing here is Plausible.
    private Verdict OwnFilingTotals(FinancialFact fact)
    {
        if (
            !LooksLikeCurrency(fact.Unit)
            || fact.Value == 0
            || _disputedAccessions.Contains(fact.AccessionNumber)
        )
            return Verdict.Unknown;

        var assets = _ownAssets.GetValueOrDefault(
            (fact.AccessionNumber, fact.PeriodEnd, fact.Unit)
        );
        return assets > 0 && Ratio(fact.Value, assets) > ImpossibleFigureToOwnAssets
            ? Verdict.Implausible
            : Verdict.Unknown;
    }

    // An annual flow against the sum of the quarters inside it, each quarter at the value most of
    // the filer's filings state for it. With every quarter on the annual figure's side of zero the
    // year is about the sum of their sizes; with mixed signs it can be smaller, never far larger.
    private Verdict QuarterSum(FinancialFact fact)
    {
        if (
            fact.PeriodType != FactPeriodType.Duration
            || !LooksLikeCurrency(fact.Unit)
            || fact.Value == 0
            || !IsAnnual(fact.PeriodStart, fact.PeriodEnd)
            || !_durations.TryGetValue(
                (fact.FinancialConceptId, fact.Unit, fact.DimensionsKey),
                out var durations
            )
        )
            return Verdict.Unknown;

        var quarters = durations
            .Where(f =>
                f.PeriodStart >= fact.PeriodStart
                && f.PeriodEnd <= fact.PeriodEnd
                && IsQuarter(f.PeriodStart, f.PeriodEnd)
            )
            .GroupBy(f => (f.PeriodStart, f.PeriodEnd))
            .OrderBy(g => g.Key.PeriodStart)
            .ToList();
        if (quarters.Count is < 3 or > 4)
            return Verdict.Unknown;
        for (var i = 1; i < quarters.Count; i++)
        {
            if (quarters[i].Key.PeriodStart < quarters[i - 1].Key.PeriodEnd)
                return Verdict.Unknown;
        }

        var values = new List<decimal>();
        foreach (var quarter in quarters)
        {
            var value = MostStated(quarter.ToList());
            if (value == null)
                return Verdict.Unknown;
            values.Add(value.Value);
        }

        var size = values.Sum(v => Math.Abs((double)v));
        if (size == 0)
            return Verdict.Unknown;

        var ratio = Math.Abs((double)fact.Value) / size;
        if (ratio >= QuarterSumImpossible)
            return Verdict.Implausible;

        var sameSign = values.All(v => v == 0 || Math.Sign(v) == Math.Sign(fact.Value));
        if (sameSign)
        {
            if (ratio <= 1 / QuarterSumImpossible)
                return Verdict.Implausible;
            return ratio >= SameSignQuarterSumFloor && ratio <= SameSignQuarterSumCeiling
                ? Verdict.Plausible
                : Verdict.Unknown;
        }
        return ratio >= MixedSignQuarterSumFloor && ratio <= MixedSignQuarterSumCeiling
            ? Verdict.Plausible
            : Verdict.Unknown;
    }

    private Verdict LineAgainstTotals(FinancialFact fact, decimal assets, decimal liabilities)
    {
        if (_assetLines.Contains(fact.FinancialConceptId))
        {
            if (assets <= 0)
                return Verdict.Unknown;
            var toAssets = Ratio(fact.Value, assets);
            if (toAssets > ImpossibleToAssets)
                return Verdict.Implausible;
            return InBand(toAssets) ? Verdict.Plausible : Verdict.Unknown;
        }

        if (liabilities <= 0)
            return Verdict.Unknown;
        var toLiabilities = Ratio(fact.Value, liabilities);
        if (
            assets > 0
            && Ratio(fact.Value, assets) > ImpossibleToAssets
            && toLiabilities > ImpossibleLiabilityToLiabilities
        )
            return Verdict.Implausible;
        return InBand(toLiabilities) ? Verdict.Plausible : Verdict.Unknown;
    }

    private bool IsBalanceSheetLine(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Instant
        && fact.Value != 0
        && LooksLikeCurrency(fact.Unit)
        && (
            _assetLines.Contains(fact.FinancialConceptId)
            || _liabilityLines.Contains(fact.FinancialConceptId)
        );

    private static bool InBand(double ratio) => ratio >= LineFloor && ratio <= LineCeiling;

    private static double Ratio(decimal value, decimal total) =>
        Math.Abs((double)value) / (double)total;

    // The value the most distinct filings state for one period, or none when two values tie.
    private static decimal? MostStated(IReadOnlyList<FinancialFact> facts)
    {
        var supports = facts
            .Select(f => f.Value)
            .Distinct()
            .Select(value =>
                (
                    Value: value,
                    Support: facts
                        .Where(f => ApproximatelyEqual(f.Value, value))
                        .Select(f => f.AccessionNumber)
                        .Distinct()
                        .Count()
                )
            )
            .ToList();
        var top = supports.Max(s => s.Support);
        var winners = supports.Where(s => s.Support == top).ToList();
        return winners.All(w => ApproximatelyEqual(w.Value, winners[0].Value))
            ? winners[0].Value
            : null;
    }

    private static Dictionary<(string, DateOnly, string), decimal> OwnTotals(
        Filer filer,
        HashSet<Guid> totalIds
    ) =>
        filer
            .Facts.Where(f =>
                totalIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Instant
                && f.DimensionsKey == string.Empty
                && LooksLikeCurrency(f.Unit)
                && f.Value > 0
            )
            .GroupBy(f => (f.AccessionNumber, f.PeriodEnd, f.Unit))
            .ToDictionary(g => g.Key, g => g.Max(f => f.Value));

    private static Dictionary<(DateOnly, string), decimal> PeerTotals(
        Dictionary<(string Accession, DateOnly End, string Unit), decimal> own,
        HashSet<(DateOnly, string)> disputed
    ) =>
        own.GroupBy(t => (t.Key.End, t.Key.Unit))
            .Where(date => !disputed.Contains(date.Key))
            .ToDictionary(
                date => date.Key,
                date =>
                {
                    var values = date.Select(t => t.Value).Order().ToList();
                    return values[values.Count / 2];
                }
            );

    private static HashSet<Guid> AliasIds(Filer filer, string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts) ? Ids(filer, concepts) : [];

    private static HashSet<Guid> Ids(
        Filer filer,
        IEnumerable<FinancialConceptAliases.ConceptRef> concepts
    ) =>
        concepts
            .Select(c => filer.ConceptIds.GetValueOrDefault((c.Taxonomy, c.Tag)))
            .Where(id => id != Guid.Empty)
            .ToHashSet();

    public static bool IsAnnual(DateOnly start, DateOnly end) =>
        end.DayNumber - start.DayNumber is >= 350 and <= 380;

    private static bool IsQuarter(DateOnly start, DateOnly end) =>
        end.DayNumber - start.DayNumber is >= 80 and <= 100;

    private static bool IsScaleOf(decimal value, decimal other) =>
        ScaleFactors.Any(factor =>
            ApproximatelyEqual(value / factor, other) || ApproximatelyEqual(value, other / factor)
        );

    public static bool ApproximatelyEqual(decimal left, decimal right)
    {
        if (left == right)
            return true;
        // Opposite signs are never within the tolerance, and same-sign subtraction cannot overflow.
        if (Math.Sign(left) != Math.Sign(right))
            return false;
        var denominator = Math.Max(Math.Abs(left), Math.Abs(right));
        return Math.Abs(left - right) / denominator <= Tolerance;
    }

    public static bool LooksLikeCurrency(string unit) =>
        unit is { Length: 3 } && unit.All(char.IsAsciiLetterUpper);
}
