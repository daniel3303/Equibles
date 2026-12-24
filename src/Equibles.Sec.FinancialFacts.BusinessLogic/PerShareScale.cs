using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Some European reports file a per-share figure a hundred, a thousand or more times too large. LU-VE's FY2025 report prints 1,72 and
/// tags it with the statement's scale of 3, so it reads 1720; Revenio's FY2022 report files 0,818 under a dot-decimal
/// format, so it reads 818. The filed attributes only make a figure a candidate: a second fact has to prove it wrong,
/// because a real figure can be a thousand times another filing's after a share consolidation. Precision
/// (<c>decimals</c>) proves nothing: filers put a negative one on correct figures too.
/// </summary>
public static class PerShareScale
{
    /// <summary>Recorded with each refusal; raise it when a verdict can change on the same filings.</summary>
    public const int Version = 2;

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

    // A filed scale of hundreds is no fault: pence and cents produce it on correct figures.
    private static readonly int[] MisfiledScales = [3, 6];
    private const int GroupScale = 3;
    private const int MinorUnitScale = 2;

    private sealed record Statement(string[] Profits, string[] Shares);

    // Each per-share line with the profit lines it divides, the closest first, and its own weighted average. Shares
    // issued or outstanding are not a weighted average, whatever they equal. A dividend divides no profit line, so only
    // other per-share figures can prove it.
    private static readonly Dictionary<string, Statement> Judged = new(StringComparer.Ordinal)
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
        ["DividendsRecognisedAsDistributionsToOwnersPerShare"] = new([], []),
    };

    /// <summary>The IFRS per-share concepts this rule covers.</summary>
    public static IReadOnlyList<string> Tags { get; } = Judged.Keys.ToList();

    /// <summary>True for a consolidated IFRS per-share figure this rule covers, whatever its scale.</summary>
    public static bool Judges(ParsedXbrlFact fact) =>
        fact.Dimensions.Count == 0 && Judges(fact.Taxonomy, fact.Tag);

    internal static bool Judges(string taxonomy, string tag) =>
        string.Equals(taxonomy, IfrsPrefix, StringComparison.OrdinalIgnoreCase)
        && tag != null
        && Judged.ContainsKey(tag);

    /// <summary>What makes a figure filed this way worth a proof, or null when nothing does.</summary>
    public static PerShareScaleFault? Fault(ParsedXbrlFact fact)
    {
        if (fact.Value == 0 || !Judges(fact))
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

    /// <summary>
    /// The power of ten the figure is too large by, if its fault is one: for a figure without one, that of a minor unit.
    /// </summary>
    public static int SuspectScale(ParsedXbrlFact fact) =>
        Fault(fact) switch
        {
            PerShareScaleFault.FiledScale => fact.FiledScale!.Value,
            null => MinorUnitScale,
            _ => GroupScale,
        };

    /// <summary>The figure as filed, without its scale.</summary>
    public static decimal WithoutScale(decimal value, int scale) => value / Factor(scale);

    /// <summary>
    /// What the same filing's profit and weighted-average shares, for the same period and currency, say about a
    /// candidate: that its scale is wrong, that the figure is right as filed, or nothing.
    /// </summary>
    public static PerShareScaleProduct OwnProduct(
        ParsedXbrlFact candidate,
        IEnumerable<ParsedXbrlFact> filing
    )
    {
        var statement = Judged[candidate.Tag];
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
            return PerShareScaleProduct.Silent;
        var ratio = candidate.Value * shares / profit;
        if (IsNear(ratio, Factor(SuspectScale(candidate))))
            return PerShareScaleProduct.RefutesScale;
        return IsNear(ratio, 1m)
            ? PerShareScaleProduct.ConfirmsFigure
            : PerShareScaleProduct.Silent;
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
            Judged[tag].Shares,
            "shares"
        );

    /// <summary>The weighted-average concepts that count the shares of a per-share line, the closest first.</summary>
    public static IReadOnlyList<string> WeightedShareTags(string tag) => Judged[tag].Shares;

    /// <summary>
    /// Judges one filing's candidates together. Another filing stating the figure without the scale proves it, unless a
    /// share split or consolidation, stored or visible in the weighted-average counts, could explain the difference.
    /// A line so proven for one period proves the same concept's other periods filed with the same scale. The filing's
    /// own product decides only what other filings leave open: where it holds, the shares can carry the same mistake.
    /// </summary>
    public static IReadOnlyList<PerShareScaleVerdict> Judge(
        IReadOnlyCollection<PerShareScaleCandidate> candidates,
        IReadOnlyCollection<DateOnly> splitDates
    )
    {
        var witnessed = candidates.ToDictionary<
            PerShareScaleCandidate,
            PerShareScaleCandidate,
            PerShareScaleWitness
        >(
            candidate => candidate,
            candidate => candidate.Witnesses.FirstOrDefault(w => Proves(w, candidate, splitDates)),
            ReferenceEqualityComparer.Instance
        );
        return candidates.Select(Verdict).ToList();

        PerShareScaleVerdict Verdict(PerShareScaleCandidate candidate)
        {
            var witness = witnessed[candidate];
            if (candidate.Fault == PerShareScaleFault.MinorUnit)
                return new(candidate, MinorUnitProof(candidate, witness), witness);
            if (witness != null)
                return new(candidate, PerShareScaleProof.OtherFiling, witness);
            var sibling = witnessed.Keys.FirstOrDefault(other =>
                witnessed[other] != null
                && other.Tag == candidate.Tag
                && other.Unit == candidate.Unit
                && other.Scale == candidate.Scale
                && SameFault(other.Fault, candidate.Fault)
            );
            if (sibling != null)
                return new(candidate, PerShareScaleProof.SameLine, witnessed[sibling]);
            return new(
                candidate,
                (candidate.Product, candidate.Fault) switch
                {
                    (PerShareScaleProduct.ConfirmsFigure, _) => PerShareScaleProof.LeftAsFiled,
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
    }

    // Pence and cents are ordinary figures, so nothing about one figure makes it suspect. It takes two proofs: another
    // report stating the same digits at one hundredth, which a share consolidation also looks like, and this report's
    // own word that it counts in the minor unit, printed on the page or shown by its profit and share count. A figure
    // printed in the main unit is right (Akzo Nobel's 4.48 euros, which another of its reports files as 0.0448).
    private static PerShareScaleProof MinorUnitProof(
        PerShareScaleCandidate candidate,
        PerShareScaleWitness witness
    ) =>
        witness == null
        || candidate.PrintedUnit == PrintedPerShareUnit.Main
        || candidate.Product == PerShareScaleProduct.ConfirmsFigure
            ? PerShareScaleProof.LeftAsFiled
        : candidate.PrintedUnit == PrintedPerShareUnit.Minor
            ? PerShareScaleProof.OtherFilingAndPrintedUnit
        : candidate.Product == PerShareScaleProduct.RefutesScale
            ? PerShareScaleProof.OtherFilingAndOwnProduct
        : PerShareScaleProof.LeftAsFiled;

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
    )
    {
        if (
            candidate.Fault == PerShareScaleFault.MinorUnit
                // Pence keep fewer digits than the currency they are a hundredth of, so a rounded match proves less.
                ? !witness.IsTaggedReport
                    || witness.Value * Factor(MinorUnitScale) != candidate.Value
                : !StatesTheSame(candidate.Value, candidate.Scale, witness.Value)
        )
            return false;
        // From the period's end: a consolidation can precede the first filing that states the figure on the old basis.
        var later = witness.Filed > candidate.Filed ? witness.Filed : candidate.Filed;
        if (splitDates.Any(date => date > candidate.PeriodEnd && date <= later))
            return false;
        if (candidate.WeightedShares is not > 0 || witness.WeightedShares is not > 0)
            return true;
        var counts = candidate.WeightedShares.Value / witness.WeightedShares.Value;
        var factor = Factor(candidate.Scale);
        return !(IsNear(counts, factor) || IsNear(1m / counts, factor));
    }

    private static bool StatesTheSame(decimal filed, int scale, decimal other)
    {
        var corrected = WithoutScale(filed, scale);
        if (Math.Sign(corrected) != Math.Sign(other) || other == 0)
            return false;
        var difference = Math.Abs(corrected - other);
        // A decimal keeps the digits its text printed, and multiplying by a scale keeps them too.
        var printed = Math.Min(filed.Scale, other.Scale);
        var rounding = 0.5m;
        for (var place = 0; place < printed; place++)
            rounding /= 10;
        return difference <= rounding && difference <= RoundingShare * Math.Abs(other);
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

    /// <summary>In pence or cents under a unit that says pounds or euros: 16.9 for 0.169.</summary>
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
    OtherFilingAndPrintedUnit,
    OtherFilingAndOwnProduct,

    /// <summary>The inline copy of the same report shows the scale; a representation without one follows it.</summary>
    InlineCopy,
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
    PrintedPerShareUnit PrintedUnit = PrintedPerShareUnit.None
);

/// <summary>The same concept, unit and period as another filing states it.</summary>
public sealed record PerShareScaleWitness(
    string Accession,
    DateOnly Filed,
    DateOnly PeriodEnd,
    decimal Value,
    decimal? WeightedShares,
    bool IsTaggedReport = true
);

public sealed record PerShareScaleVerdict(
    PerShareScaleCandidate Candidate,
    PerShareScaleProof Proof,
    PerShareScaleWitness Witness
)
{
    public bool IsCorrected =>
        Proof
            is PerShareScaleProof.OtherFiling
                or PerShareScaleProof.SameLine
                or PerShareScaleProof.OwnProduct
                or PerShareScaleProof.OtherFilingAndPrintedUnit
                or PerShareScaleProof.OtherFilingAndOwnProduct;

    public decimal Corrected => PerShareScale.WithoutScale(Candidate.Value, Candidate.Scale);
}
