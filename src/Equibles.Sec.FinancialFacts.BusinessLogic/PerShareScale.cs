using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Some European reports file a per-share figure a hundred, a thousand or more times too large. LU-VE's FY2025 report
/// prints 1,72 and tags it with the statement's scale of 3, so it reads 1720; Revenio's FY2022 report files 0,818 under a
/// dot-decimal format, so it reads 818; Zotefoams' FY2020 report files 14.87 pence as pounds. The filed attributes only
/// make a figure a candidate: a second fact has to prove it wrong, because a real figure can be a thousand times another
/// filing's after a share consolidation.
/// </summary>
public static class PerShareScale
{
    /// <summary>Recorded with each refusal; raise it when a verdict can change on the same filings.</summary>
    public const int Version = 5;

    private const string IfrsPrefix = "ifrs-full";
    private const string PerShareSuffix = "/shares";
    private const string WeightedShares = "WeightedAverageShares";
    private const string DilutedWeightedShares = "AdjustedWeightedAverageShares";

    // EPS times weighted shares over profit lands this close to a whole power of ten: preference dividends,
    // non-controlling interests and rounding move it by a few percent, never towards the next factor of a thousand.
    private const decimal ProductTolerance = 1.25m;

    // Two statements of one figure can round it differently (0.74 and 0.7), never by more than this share of it.
    private const decimal RoundingShare = 0.1m;

    // A share count printed in full has at least this many digits' worth of shares, one printed in thousands or
    // millions fewer.
    private const decimal FullShareCount = 1_000_000m;

    // Below one cent, a figure is as likely to be printed in thousands: a filer that prints 0.00117 and leaves its scale
    // out would make the right 1.17 of another report look a thousand times too large.
    private const decimal SmallestTrustedFigure = 0.01m;

    // A filed scale of hundreds is no fault: pence and cents produce it on correct figures.
    private static readonly int[] MisfiledScales = [3, 6];
    private const int GroupScale = 3;
    private const int MinorUnitScale = 2;

    // Basic and diluted earnings this close are in the same unit; pence beside pounds are a hundred times apart.
    private const decimal PairRange = 2m;

    private sealed record Statement(string[] Profits, string[] Shares);

    private static readonly Statement NoStatement = new([], []);

    // The earnings-per-share lines with the profit lines each divides, the closest first, and its own weighted average.
    // Shares issued or outstanding are not a weighted average, whatever they equal. Any other line (a dividend, a par
    // value) divides no profit, so only other per-share figures can prove it.
    private static readonly Dictionary<string, Statement> Statements = new(StringComparer.Ordinal)
    {
        ["BasicEarningsLossPerShare"] = new(
            [
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossAttributableToOwnersOfParent",
                "ProfitLoss",
            ],
            [WeightedShares]
        ),
        ["DilutedEarningsLossPerShare"] = new(
            [
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects",
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossAttributableToOwnersOfParent",
                "ProfitLoss",
            ],
            [DilutedWeightedShares]
        ),
        ["BasicAndDilutedEarningsLossPerShare"] = new(
            [
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossAttributableToOwnersOfParent",
                "ProfitLoss",
            ],
            [WeightedShares, DilutedWeightedShares]
        ),
        ["BasicEarningsLossPerShareFromContinuingOperations"] = new(
            [
                "ProfitLossFromContinuingOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromContinuingOperations",
            ],
            [WeightedShares]
        ),
        ["DilutedEarningsLossPerShareFromContinuingOperations"] = new(
            [
                "ProfitLossFromContinuingOperationsAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects",
                "ProfitLossFromContinuingOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromContinuingOperations",
            ],
            [DilutedWeightedShares]
        ),
        ["BasicAndDilutedEarningsLossPerShareFromContinuingOperations"] = new(
            [
                "ProfitLossFromContinuingOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromContinuingOperations",
            ],
            [WeightedShares, DilutedWeightedShares]
        ),
        ["BasicEarningsLossPerShareFromDiscontinuedOperations"] = new(
            [
                "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromDiscontinuedOperations",
            ],
            [WeightedShares]
        ),
        ["DilutedEarningsLossPerShareFromDiscontinuedOperations"] = new(
            [
                "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects",
                "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromDiscontinuedOperations",
            ],
            [DilutedWeightedShares]
        ),
        ["BasicAndDilutedEarningsLossPerShareFromDiscontinuedOperations"] = new(
            [
                "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
                "ProfitLossFromDiscontinuedOperations",
            ],
            [WeightedShares, DilutedWeightedShares]
        ),
    };

    /// <summary>
    /// True for a consolidated IFRS figure stated in money per share, whichever line it is. Boreo's FY2021 report tags
    /// its EPS in plain euros; a dividend so tagged can be the whole amount paid, so only earnings count without the
    /// unit.
    /// </summary>
    public static bool Judges(ParsedXbrlFact fact) =>
        fact.Dimensions.Count == 0 && Judges(fact.Taxonomy, fact.Tag, fact.Unit);

    internal static bool Judges(string taxonomy, string tag, string unit) =>
        string.Equals(taxonomy, IfrsPrefix, StringComparison.OrdinalIgnoreCase)
        && tag != null
        && (IsMoneyPerShare(unit) || IsMoney(unit) && Statements.ContainsKey(tag));

    /// <summary>True for a bare currency code.</summary>
    public static bool IsMoney(string unit) =>
        unit?.Length == 3 && unit.AsSpan().IndexOfAnyExceptInRange('A', 'Z') < 0;

    /// <summary>True for a currency code over shares, as the parsers write it (<c>EUR/shares</c>).</summary>
    public static bool IsMoneyPerShare(string unit) =>
        unit?.Length == 3 + PerShareSuffix.Length
        && unit.EndsWith(PerShareSuffix, StringComparison.Ordinal)
        && IsMoney(unit[..3]);

    /// <summary>The names of the earnings-per-share lines, whatever their operations or dilution.</summary>
    internal static IReadOnlyCollection<string> EarningsLines => Statements.Keys;

    private static Statement StatementOf(string tag) =>
        Statements.GetValueOrDefault(tag) ?? NoStatement;

    /// <summary>What makes a figure filed this way worth a proof, or null when nothing does.</summary>
    public static PerShareScaleFault? Fault(ParsedXbrlFact fact)
    {
        if (fact.Value == 0 || !Judges(fact) || IsPrintedInTheScale(fact))
            return null;
        if (fact.FiledScale is { } scale && MisfiledScales.Contains(scale))
            return PerShareScaleFault.FiledScale;
        return fact.LoneGroup switch
        {
            LoneGroupSeparator.AfterZero => PerShareScaleFault.GroupAfterZero,
            LoneGroupSeparator.AfterDigits => PerShareScaleFault.GroupAfterDigits,
            _ => null,
        };
    }

    // GVS's FY2021 report prints its EPS of 0.57 in thousands of euros, 0,00057, with a scale of 3 and a precision of 2.
    // The digits printed less the scale are then exactly the decimal places the figure claims, and the printed number is
    // too small to be the figure itself. The places alone prove nothing: INPRO files 1,0148 with a scale of 3 and a
    // precision of 1.
    internal static bool IsPrintedInTheScale(ParsedXbrlFact fact) =>
        fact.FiledScale is > 0 and var scale
        && fact.Decimals is >= 1 and var claimed
        && fact.Value.Scale - scale == claimed
        && Math.Abs(WithoutScale(fact.Value, scale)) < SmallestTrustedFigure;

    /// <summary>The power of ten the figure is too large by, if its fault is one.</summary>
    public static int SuspectScale(ParsedXbrlFact fact) =>
        Fault(fact) == PerShareScaleFault.FiledScale ? fact.FiledScale!.Value : GroupScale;

    /// <summary>The figure as filed, without its scale.</summary>
    public static decimal WithoutScale(decimal value, int scale) => value / Factor(scale);

    /// <summary>
    /// What the same filing's profit and weighted-average shares, for the same period and currency, say about a
    /// candidate: that its scale is wrong, that the figure is right as filed, or nothing. A figure without a fault of
    /// its own takes the scale in doubt from <paramref name="suspectScale"/>.
    /// </summary>
    public static PerShareScaleProduct OwnProduct(
        ParsedXbrlFact candidate,
        IEnumerable<ParsedXbrlFact> filing,
        int? suspectScale = null
    ) => Product(OwnRatio(candidate, filing), suspectScale ?? SuspectScale(candidate));

    private static PerShareScaleProduct Product(decimal? ownRatio, int scale) =>
        ownRatio is not { } ratio ? PerShareScaleProduct.Silent
        : IsNear(ratio, Factor(scale)) ? PerShareScaleProduct.RefutesScale
        : IsNear(ratio, 1m) ? PerShareScaleProduct.ConfirmsFigure
        : PerShareScaleProduct.Silent;

    /// <summary>
    /// The filed figure times the same filing's weighted-average shares over its profit: 1 where the three agree, null
    /// where the filing does not state them clearly.
    /// </summary>
    public static decimal? OwnRatio(ParsedXbrlFact candidate, IEnumerable<ParsedXbrlFact> filing)
    {
        var statement = StatementOf(candidate.Tag);
        var currency = Currency(candidate.Unit);
        var period = filing
            .Where(f =>
                f.Dimensions.Count == 0
                && string.Equals(f.Taxonomy, IfrsPrefix, StringComparison.OrdinalIgnoreCase)
                && f.PeriodStart == candidate.PeriodStart
                && f.PeriodEnd == candidate.PeriodEnd
            )
            .ToList();
        if (
            Single(period.Where(IsCoherentCount).ToList(), statement.Shares, "shares")
                is not { } shares
            || Single(period, statement.Profits, currency) is not { } profit
            || shares <= 0
            || profit == 0
        )
            return null;
        return candidate.Value * shares / profit;
    }

    /// <summary>The weighted-average share count a filing states beside a per-share figure, or null.</summary>
    public static decimal? WeightedShareCount(
        string tag,
        DateOnly start,
        DateOnly end,
        IEnumerable<ParsedXbrlFact> filing
    ) =>
        Single(
            filing
                .Where(f => f.Dimensions.Count == 0 && f.PeriodStart == start && f.PeriodEnd == end)
                .ToList(),
            StatementOf(tag).Shares,
            "shares"
        );

    /// <summary>The weighted-average concepts that count the shares of a per-share line, the closest first.</summary>
    public static IReadOnlyList<string> WeightedShareTags(string tag) => StatementOf(tag).Shares;

    /// <summary>
    /// The power of ten an xBRL-JSON figure, which states no scale, is larger by than what another filing states for the
    /// same line and period, or null. It says only that the two contradict each other.
    /// </summary>
    public static int? ScaleOverOtherFilings(
        decimal value,
        IReadOnlyCollection<PerShareScaleWitness> witnesses
    )
    {
        foreach (var scale in MisfiledScales.OrderDescending())
            if (witnesses.Any(witness => Contradicts(value, scale, witness)))
                return scale;
        return null;
    }

    /// <summary>
    /// Judges one filing's candidates together. Another filing stating the figure without the scale proves it, unless a
    /// share split or consolidation, stored or visible in the weighted-average counts, could explain the difference.
    /// Only an inline report states a scale that can prove the other periods of the same line. The filing's
    /// own product decides only what other filings leave open: where it holds, the shares can carry the same mistake.
    /// A figure both proven wrong and confirmed as filed is a conflict: nothing is corrected on it, and one filed with a
    /// scale is withheld. A figure whose scale is settled is then judged for its unit, basic and diluted earnings together.
    /// </summary>
    public static IReadOnlyList<PerShareScaleVerdict> Judge(
        IReadOnlyCollection<PerShareScaleCandidate> candidates,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        if (candidates.Any(candidate => candidate.Fault == PerShareScaleFault.UnscaledCopy))
            return JudgeCopies(candidates, splitDates);

        var confirmed = candidates.Where(IsConfirmed).ToHashSet(ReferenceEqualityComparer.Instance);
        var witnessed = candidates.ToDictionary<
            PerShareScaleCandidate,
            PerShareScaleCandidate,
            PerShareScaleWitness
        >(
            candidate => candidate,
            candidate => candidate.Witnesses.FirstOrDefault(w => Proves(w, candidate, splitDates)),
            ReferenceEqualityComparer.Instance
        );
        var verdicts = candidates
            .Select(candidate => JudgeUnit(Verdict(candidate), splitDates))
            .ToList();
        return verdicts.Select(verdict => WithholdRestated(SettlePair(verdict, verdicts))).ToList();

        PerShareScaleVerdict Verdict(PerShareScaleCandidate candidate)
        {
            if (candidate.Fault == PerShareScaleFault.MinorUnit)
                return new(candidate, PerShareScaleProof.LeftAsFiled, null);
            var proof =
                witnessed[candidate] != null ? PerShareScaleProof.OtherFiling
                : Sibling(candidate) != null ? PerShareScaleProof.SameLine
                : PerShareScaleProof.None;
            var witness = witnessed[candidate] ?? Sibling(candidate);
            if (confirmed.Contains(candidate))
                return new(
                    candidate,
                    witness != null && candidate.Fault == PerShareScaleFault.FiledScale
                        ? PerShareScaleProof.None
                        : PerShareScaleProof.LeftAsFiled,
                    null
                );
            if (witness != null)
                return new(candidate, proof, witness);
            return new(
                candidate,
                (candidate.Product, candidate.Fault) switch
                {
                    (PerShareScaleProduct.RefutesScale, PerShareScaleFault.FiledScale) =>
                        PerShareScaleProof.OwnProduct,
                    // Four digits are an ordinary figure in won, yen or kroner (Samsung's EPS of 3,841).
                    (PerShareScaleProduct.Silent, PerShareScaleFault.GroupAfterDigits) =>
                        PerShareScaleProof.LeftAsFiled,
                    _ => PerShareScaleProof.None,
                },
                null
            );
        }

        PerShareScaleWitness Sibling(PerShareScaleCandidate candidate) =>
            witnessed
                .Where(other =>
                    other.Value != null
                    && !confirmed.Contains(other.Key)
                    && other.Key.Tag == candidate.Tag
                    && other.Key.Unit == candidate.Unit
                    && other.Key.Scale == candidate.Scale
                    && SameFault(other.Key.Fault, candidate.Fault)
                )
                .Select(other => other.Value)
                .FirstOrDefault();
    }

    // A figure restated in the currency its page prints rests on this reader's word, not the filer's. Where that print
    // counts in pence or cents and nothing settles the amount, 12p would be published as 12 pounds.
    private static PerShareScaleVerdict WithholdRestated(PerShareScaleVerdict verdict) =>
        verdict.Candidate.IsRestated
        && verdict.Unit == PerShareUnitProof.None
        && IsStatedInMinorUnit(verdict)
            ? verdict with
            {
                Proof = PerShareScaleProof.None,
                Witness = null,
            }
            : verdict;

    // Pence and cents are ordinary figures, so nothing about one figure makes it suspect and nothing is ever withheld for
    // it in the currency it was filed in. It takes two proofs: another report stating the same digits at one hundredth,
    // which a share consolidation also looks like, and this report's own word that it counts in the minor unit
    // (OwnUnitProof). A corrected scale says nothing about the unit: Vistry's FY2022 report files 114,600 where the one
    // before it files 114.6, and both are pence.
    private static PerShareScaleVerdict JudgeUnit(
        PerShareScaleVerdict verdict,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        var proof = OwnUnitProof(verdict);
        if (proof == PerShareUnitProof.None)
            return verdict;
        var candidate = verdict.Candidate;
        var witness = candidate.Witnesses.FirstOrDefault(w =>
            w.IsTaggedReport
            && IsMinorUnitOf(verdict.InFiledUnit, w.Value)
            && !IsExplainedBySplit(w, candidate, splitDates)
            && !CountsDifferBy(MinorUnitScale, candidate, w)
            && (
                candidate.Fault != PerShareScaleFault.UnscaledCopy
                || verdict.Proof == PerShareScaleProof.LeftAsFiled
                || w.Copy != PerShareScaleCopy.SameReport
                    && w.BeforeUnit == null
                    && !CountsDifferBy(candidate.Scale, candidate, w)
                    && !CountsDifferBy(candidate.Scale + MinorUnitScale, candidate, w)
            )
        );
        return witness == null ? verdict : verdict with { Unit = proof, UnitWitness = witness };
    }

    // What the report itself says for the minor unit: the page prints it, or the figure is a hundred times what the
    // report's profit and share count give. A figure printed in the main unit is right (Akzo Nobel's 4.48 euros, which
    // another of its reports files as 0.0448), and so is one the profit and share count agree with.
    private static PerShareUnitProof OwnUnitProof(PerShareScaleVerdict verdict)
    {
        var candidate = verdict.Candidate;
        var ratio = candidate.OwnRatio * verdict.InFiledUnit / candidate.Value;
        if (
            verdict.Proof == PerShareScaleProof.None
            || candidate.PrintedUnit == PrintedPerShareUnit.Main
            || ratio is { } own && IsNear(own, 1m)
        )
            return PerShareUnitProof.None;
        return candidate.PrintedUnit == PrintedPerShareUnit.Minor
                ? PerShareUnitProof.OtherFilingAndPrintedUnit
            : ratio is { } hundredfold && IsNear(hundredfold, Factor(MinorUnitScale))
                ? PerShareUnitProof.OtherFilingAndOwnProduct
            : PerShareUnitProof.None;
    }

    /// <summary>True when the report itself says it counts the figure in pence or cents, whatever others state.</summary>
    public static bool IsStatedInMinorUnit(PerShareScaleVerdict verdict) =>
        OwnUnitProof(verdict) != PerShareUnitProof.None;

    // Basic and diluted earnings of one statement are never left a hundred times apart. LSL's FY2024 report files 16.9 and
    // 16.8 pence; the next one states 0.170 and 0.168, so only the diluted figure has its exact digits. The proven line
    // carries the other where the report says of that one too that it counts in the minor unit; otherwise neither changes.
    private static PerShareScaleVerdict SettlePair(
        PerShareScaleVerdict verdict,
        IReadOnlyCollection<PerShareScaleVerdict> verdicts
    )
    {
        var pair = verdicts.FirstOrDefault(other => IsPair(verdict, other));
        var isProven = verdict.Unit != PerShareUnitProof.None;
        if (pair == null || isProven == (pair.Unit != PerShareUnitProof.None))
            return verdict;
        // The other line has no exact digits of its own.
        var carries = IsStatedInMinorUnit(isProven ? pair : verdict);
        if (isProven == carries)
            return verdict;
        return carries
            ? verdict with
            {
                Unit = PerShareUnitProof.PairedLine,
            }
            : verdict with
            {
                Unit = PerShareUnitProof.None,
                UnitWitness = null,
            };
    }

    // Figures further apart than this are not in the same unit as filed, so one says nothing about the other.
    private static bool IsPair(PerShareScaleVerdict one, PerShareScaleVerdict other) =>
        other.Proof != PerShareScaleProof.None
        && other.Candidate.Tag == PairedLine(one.Candidate.Tag)
        && other.Candidate.Unit == one.Candidate.Unit
        && other.Candidate.PeriodStart == one.Candidate.PeriodStart
        && other.Candidate.PeriodEnd == one.Candidate.PeriodEnd
        && one.InFiledUnit / other.InFiledUnit is >= 1 / PairRange and <= PairRange;

    private static string PairedLine(string tag)
    {
        const string basic = "BasicEarnings";
        const string diluted = "DilutedEarnings";
        return tag.StartsWith(basic, StringComparison.Ordinal) ? diluted + tag[basic.Length..]
            : tag.StartsWith(diluted, StringComparison.Ordinal) ? basic + tag[diluted.Length..]
            : null;
    }

    /// <summary>
    /// The unit a figure is stated in as filed, as far as its page tells. Berkeley prints 417.8 pence with a scale of -2:
    /// the tag has already turned them into 4.178 pounds, so the printed unit proves nothing about that value.
    /// </summary>
    public static PrintedPerShareUnit UnitAsFiled(ParsedXbrlFact fact) =>
        fact.HasRestatedUnit && IsPrintedInMinorUnit(fact) ? PrintedPerShareUnit.Minor
        : fact.PrintedUnit == PrintedPerShareUnit.Minor && fact.FiledScale < 0
            ? PrintedPerShareUnit.None
        : fact.PrintedUnit;

    /// <summary>
    /// True when the currency read for a figure is printed in pence or cents and its tag did not turn them into the main
    /// unit.
    /// </summary>
    internal static bool IsPrintedInMinorUnit(ParsedXbrlFact fact) =>
        fact.PrintsMinorUnit && !(fact.FiledScale < 0);

    /// <summary>
    /// True when one figure states in pence or cents what the other states in pounds or euros. Only the same digits
    /// count: pence keep fewer of them than the currency they are a hundredth of, so a rounded match proves less.
    /// </summary>
    public static bool IsMinorUnitOf(decimal larger, decimal smaller) =>
        smaller != 0 && larger == smaller * Factor(MinorUnitScale);

    /// <summary>A figure in pence or cents, in the currency its unit names.</summary>
    internal static decimal InMainUnit(decimal value) => WithoutScale(value, MinorUnitScale);

    private sealed record Difference(
        PerShareScaleCandidate Candidate,
        int Scale,
        PerShareScaleWitness Witness,
        bool Split,
        bool DifferentCounts
    );

    // JSON has no printed scale. Only a live comparison can put another period in doubt.
    // Rebuild every possible factor from filed values, never from a previous verdict's scale.
    private static IReadOnlyList<PerShareScaleVerdict> JudgeCopies(
        IReadOnlyCollection<PerShareScaleCandidate> report,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        var differences = (
            from candidate in report
            where !ConfirmedCopy(candidate)
            from scale in MisfiledScales
            from witness in candidate.Witnesses
            where Contradicts(candidate.Value, scale, witness)
            select new Difference(
                candidate,
                scale,
                witness,
                IsExplainedBySplit(witness, candidate, splitDates),
                CountsDifferBy(scale, candidate, witness)
            )
        ).ToList();
        var seeds = differences.Where(d => !d.Split && !d.DifferentCounts).ToList();
        var verdicts = report
            .Select(candidate =>
                JudgeCopy(
                    candidate,
                    differences.Where(d => ReferenceEquals(d.Candidate, candidate)).ToList(),
                    seeds,
                    splitDates
                )
            )
            .ToList();
        return verdicts
            .Select(verdict => SettlePair(verdict, verdicts))
            .Select(verdict =>
                // A period relying on its cents proof must still have it after pairing.
                verdict.Candidate.Fault == PerShareScaleFault.UnscaledCopy
                && IsStatedInMinorUnit(verdict)
                && verdict.Unit == PerShareUnitProof.None
                    ? new PerShareScaleVerdict(verdict.Candidate, PerShareScaleProof.None, null)
                    : verdict
            )
            .ToList();
    }

    private static bool ConfirmedCopy(PerShareScaleCandidate candidate) =>
        IsConfirmed(candidate)
        || candidate.OwnRatio is { } ratio && IsNear(ratio, 1m)
        || candidate.Witnesses.Any(w =>
            w.Copy == PerShareScaleCopy.SameReport && w.InFiledUnit == candidate.Value
        );

    private static PerShareScaleVerdict JudgeCopy(
        PerShareScaleCandidate candidate,
        List<Difference> direct,
        List<Difference> seeds,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        var filed = new PerShareScaleVerdict(candidate, PerShareScaleProof.LeftAsFiled, null);
        if (ConfirmedCopy(candidate) || direct.Count > 0 && direct.All(d => d.Split))
            return filed with
            {
                Candidate = candidate with { Fault = PerShareScaleFault.MinorUnit },
            };

        var scales = seeds
            .Where(d =>
                d.Candidate.Tag == candidate.Tag
                && d.Candidate.Unit == candidate.Unit
                && Math.Abs((double)candidate.Value) * Math.Sqrt((double)Factor(d.Scale))
                    > Math.Abs((double)d.Candidate.Value)
            )
            .Select(d => d.Scale)
            .Distinct()
            .ToList();
        if (scales.Count == 0 && candidate.Fault != PerShareScaleFault.UnscaledCopy)
            return JudgeUnit(filed, splitDates);

        // A missing former witness is no confirmation. Zero records that no single scale is known.
        var doubtful = candidate with
        {
            Fault = PerShareScaleFault.UnscaledCopy,
            Scale = scales.Count == 1 ? scales[0] : 0,
            Product = PerShareScaleProduct.Silent,
        };
        var withheld = new PerShareScaleVerdict(doubtful, PerShareScaleProof.None, null);
        if (
            direct.Any(d => !d.Split && d.DifferentCounts)
            || candidate.OwnRatio is { } own
                && MisfiledScales.Any(scale =>
                    !scales.Contains(scale)
                    && (IsNear(own, Factor(scale)) || IsNear(own, Factor(scale + MinorUnitScale)))
                )
        )
            return withheld;

        var proofs = new List<PerShareScaleVerdict>();
        foreach (var scale in scales)
        {
            var product =
                candidate.OwnRatio == null && candidate.Scale == scale
                    ? candidate.Product
                    : Product(candidate.OwnRatio, scale);
            var scaled = doubtful with { Scale = scale, Product = product };
            var against = direct
                .Where(d => d.Scale == scale && !d.Split && !d.DifferentCounts)
                .Select(d => d.Witness)
                .ToList();
            var witness = against.FirstOrDefault(w =>
                scale > GroupScale
                || candidate.WeightedShares is > 0
                    && w.WeightedShares is > 0
                    && IsNear(candidate.WeightedShares.Value / w.WeightedShares.Value, 1m)
            );
            var combined =
                candidate.OwnRatio is { } ratio && IsNear(ratio, Factor(scale + MinorUnitScale));
            if (witness == null && product != PerShareScaleProduct.RefutesScale && !combined)
                continue;
            var proof =
                witness == null ? PerShareScaleProof.OwnProduct : PerShareScaleProof.OtherFiling;
            var verdict = JudgeUnit(
                new(scaled, proof, witness ?? against.FirstOrDefault()),
                splitDates
            );
            // The product alone cannot prove both steps, even if a paired line counts in cents.
            if (combined && verdict.UnitWitness == null)
                return withheld;
            proofs.Add(verdict);
        }

        // A year in cents can sit beside one mis-scaled by a thousand. Give its paired line a
        // chance to supply the exact digits before deciding whether the unit proof survives.
        var minor = new PerShareScaleVerdict(doubtful, PerShareScaleProof.LeftAsFiled, null);
        if (IsStatedInMinorUnit(minor))
            proofs.Add(JudgeUnit(minor, splitDates));
        return proofs.Count == 1 ? proofs[0] : withheld;
    }

    /// <summary>True when one figure is what the other states, a thousand or a million times larger.</summary>
    public static bool IsScaledCopyOf(decimal larger, decimal smaller) =>
        MisfiledScales.Any(scale => StatesTheSame(larger, scale, smaller));

    private static bool Contradicts(decimal value, int scale, PerShareScaleWitness witness)
    {
        // The JSON value was written out by software, so only the other figure's rounding counts.
        if (!IsRounded(WithoutScale(value, scale), witness.InFiledUnit))
            return false;
        // At a thousand, 0.3 against 300 is as good a chance match as a misfiled scale.
        return scale > GroupScale
            || Math.Abs(witness.InFiledUnit) >= SmallestTrustedFigure
                && SignificantDigits(witness.InFiledUnit) >= 2;
    }

    private static bool IsConfirmed(PerShareScaleCandidate candidate) =>
        candidate.Product == PerShareScaleProduct.ConfirmsFigure
        || candidate.Witnesses.Any(w =>
            w.Copy != PerShareScaleCopy.Json
            && (
                w.Copy == PerShareScaleCopy.SameReport
                    ? candidate.Fault == PerShareScaleFault.UnscaledCopy
                        && w.InFiledUnit == candidate.Value
                    : StatesInDigits(w.InFiledUnit) && IsRounded(candidate.Value, w.InFiledUnit)
            )
        );

    /// <summary>
    /// True for a value whose digits show no scale. A stored value keeps the places its text printed, so one multiplied
    /// by a thousand ends in three zeros, and one that lost its decimal separator has no places at all.
    /// </summary>
    public static bool StatesInDigits(decimal value) =>
        value.Scale > 0 && value * Factor(value.Scale) % Factor(GroupScale) != 0;

    private static bool IsRounded(decimal exact, decimal stated)
    {
        if (stated == 0 || Math.Sign(exact) != Math.Sign(stated))
            return false;
        var difference = Math.Abs(exact - stated);
        return difference <= HalfPlace(stated.Scale)
            && difference <= RoundingShare * Math.Abs(stated);
    }

    private static decimal HalfPlace(int places)
    {
        var half = 0.5m;
        for (var place = 0; place < places; place++)
            half /= 10;
        return half;
    }

    private static int SignificantDigits(decimal value)
    {
        var digits = Math.Abs(value);
        while (digits % 1 != 0)
            digits *= 10;
        while (digits != 0 && digits % 10 == 0)
            digits /= 10;
        var count = 0;
        for (; digits >= 1; digits = decimal.Floor(digits / 10))
            count++;
        return count;
    }

    private static bool SameFault(PerShareScaleFault one, PerShareScaleFault other) =>
        one == PerShareScaleFault.FiledScale == (other == PerShareScaleFault.FiledScale);

    // Hydratec's FY2025 report prints its count in full, 1.299.078, and files it with a scale of 3; others print
    // thousands and file no scale. Either makes the product a thousand times off, so such a count proves nothing.
    private static bool IsCoherentCount(ParsedXbrlFact fact)
    {
        var scale = Math.Max(fact.FiledScale ?? 0, 0);
        return Math.Abs(fact.Value) / Factor(scale) >= FullShareCount == (scale == 0);
    }

    private static bool Proves(
        PerShareScaleWitness witness,
        PerShareScaleCandidate candidate,
        IReadOnlyCollection<DateOnly> splitDates
    ) =>
        StatesTheSame(candidate.Value, candidate.Scale, witness.InFiledUnit)
        && !IsExplainedBySplit(witness, candidate, splitDates)
        && !CountsDifferBy(candidate.Scale, candidate, witness);

    // Share counts as far apart as the figures show a split or consolidation that is not stored.
    private static bool CountsDifferBy(
        int scale,
        PerShareScaleCandidate candidate,
        PerShareScaleWitness witness
    )
    {
        if (candidate.WeightedShares is not > 0 || witness.WeightedShares is not > 0)
            return false;
        var counts = candidate.WeightedShares.Value / witness.WeightedShares.Value;
        return IsNear(counts, Factor(scale)) || IsNear(1m / counts, Factor(scale));
    }

    private static bool IsExplainedBySplit(
        PerShareScaleWitness witness,
        PerShareScaleCandidate candidate,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        // From the period's end: a consolidation can precede the first filing that states the figure on the old basis.
        var later = witness.Filed > candidate.Filed ? witness.Filed : candidate.Filed;
        return splitDates.Any(date => date > candidate.PeriodEnd && date <= later);
    }

    private static bool StatesTheSame(decimal filed, int scale, decimal other)
    {
        var corrected = WithoutScale(filed, scale);
        if (Math.Sign(corrected) != Math.Sign(other) || other == 0)
            return false;
        var difference = Math.Abs(corrected - other);
        // A decimal keeps the digits its text printed, and multiplying by a scale keeps them too.
        return difference <= HalfPlace(Math.Min(filed.Scale, other.Scale))
            && difference <= RoundingShare * Math.Abs(other);
    }

    private static bool IsNear(decimal ratio, decimal factor) =>
        ratio >= factor / ProductTolerance && ratio <= factor * ProductTolerance;

    private static decimal Factor(int scale)
    {
        var factor = 1m;
        for (var power = 0; power < scale; power++)
            factor *= 10;
        return factor;
    }

    // The first listed concept the filing states, and only when it states one value for it.
    private static decimal? Single(
        IReadOnlyCollection<ParsedXbrlFact> period,
        IEnumerable<string> tags,
        string unit
    )
    {
        foreach (var tag in tags)
        {
            var values = period
                .Where(f => f.Tag == tag && f.Unit == unit)
                .Select(f => f.Value)
                .Distinct()
                .Take(2)
                .ToList();
            if (values.Count > 0)
                return values.Count == 1 ? values[0] : null;
        }
        return null;
    }

    private static string Currency(string unit) =>
        unit?.EndsWith(PerShareSuffix, StringComparison.Ordinal) == true
            ? unit[..^PerShareSuffix.Length]
            : unit;
}

/// <summary>What a filing's own EPS times weighted shares over profit says about a filed scale.</summary>
public enum PerShareScaleProduct
{
    Silent,
    RefutesScale,
    ConfirmsFigure,
}

/// <summary>How a figure was filed that can make it a thousand or a million times too large.</summary>
public enum PerShareScaleFault
{
    /// <summary>With a scale of thousands or millions.</summary>
    FiledScale,

    /// <summary>With a format that reads its decimal separator as grouping, after a lone zero: 0,818.</summary>
    GroupAfterZero,

    /// <summary>With a separator that groups three digits, as a figure in the thousands also has: 3,841.</summary>
    GroupAfterDigits,

    /// <summary>
    /// In an xBRL-JSON report, which states no scale, a thousand or a million times another filing's, or on the scale of
    /// another period of its line that is.
    /// </summary>
    UnscaledCopy,

    /// <summary>With no sign of a wrong scale, but perhaps in pence under a unit of pounds: 16.9 for 0.169.</summary>
    MinorUnit,
}

/// <summary>What settles a candidate; <see cref="None"/> leaves it withheld.</summary>
public enum PerShareScaleProof
{
    None,
    LeftAsFiled,
    OtherFiling,
    SameLine,
    OwnProduct,

    /// <summary>The inline copy of the same report shows the scale; a representation without one follows it.</summary>
    InlineCopy,
}

/// <summary>What proves that a figure is filed in pence or cents under a unit of pounds or euros.</summary>
public enum PerShareUnitProof
{
    None,
    OtherFilingAndPrintedUnit,
    OtherFilingAndOwnProduct,

    /// <summary>The report counts it in the minor unit, and both proofs hold for the diluted or basic line beside it.</summary>
    PairedLine,
}

/// <summary>A per-share figure that may be 10^<paramref name="Scale"/> times too large.</summary>
public sealed record PerShareScaleCandidate(
    PerShareScaleFault Fault,
    string Tag,
    string Unit,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal Value,
    int Scale,
    DateOnly Filed,
    decimal? WeightedShares,
    PerShareScaleProduct Product,
    IReadOnlyList<PerShareScaleWitness> Witnesses,
    PrintedPerShareUnit PrintedUnit = PrintedPerShareUnit.None,
    decimal? OwnRatio = null,
    bool IsRestated = false
);

/// <summary>The same concept, unit and period as another filing states it.</summary>
public sealed record PerShareScaleWitness(
    string Accession,
    DateOnly Filed,
    DateOnly PeriodEnd,
    decimal Value,
    decimal? WeightedShares,
    PerShareScaleCopy Copy = PerShareScaleCopy.OtherReport,
    bool IsTaggedReport = true,
    decimal? BeforeUnit = null
)
{
    /// <summary>
    /// The figure in the unit its report files it in. A scale is judged on it: two reports in pence state the same
    /// figure a thousand times apart, also once one of them is stored in pounds.
    /// </summary>
    public decimal InFiledUnit => BeforeUnit ?? Value;
}

/// <summary>What the filing a figure is compared with is to the one judged.</summary>
public enum PerShareScaleCopy
{
    /// <summary>Another report that prints its figures.</summary>
    OtherReport,

    /// <summary>The inline copy of the same report.</summary>
    SameReport,

    /// <summary>An xBRL-JSON report, whose digits software wrote out.</summary>
    Json,
}

public sealed record PerShareScaleVerdict(
    PerShareScaleCandidate Candidate,
    PerShareScaleProof Proof,
    PerShareScaleWitness Witness,
    PerShareUnitProof Unit = PerShareUnitProof.None,
    PerShareScaleWitness UnitWitness = null
)
{
    public bool IsCorrected => IsScaleCorrected || Unit != PerShareUnitProof.None;

    private bool IsScaleCorrected =>
        Proof
            is PerShareScaleProof.OtherFiling
                or PerShareScaleProof.SameLine
                or PerShareScaleProof.OwnProduct;

    /// <summary>The figure at its right scale, still in the unit it is filed in.</summary>
    public decimal InFiledUnit =>
        IsScaleCorrected
            ? PerShareScale.WithoutScale(Candidate.Value, Candidate.Scale)
            : Candidate.Value;

    public decimal Corrected =>
        Unit == PerShareUnitProof.None ? InFiledUnit : PerShareScale.InMainUnit(InFiledUnit);
}
