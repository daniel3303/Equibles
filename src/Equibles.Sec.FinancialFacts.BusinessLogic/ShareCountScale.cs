using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The one verdict on the scale of the share counts an SEC filer tags: as filed, read at the scale the filings prove, or
/// refused. Acadia's 10-Q for June 2025 tags a six-month count of 168,219 beside a quarter of 168,681,000, and Green
/// Brick's for September 2026 tags 264,215,000 repurchased shares where its year to date leaves 264,215.
/// </summary>
/// <remarks>
/// Pure, over all of an issuer's figures at once, so a verdict never depends on which filing arrived first. It goes
/// through the filing days and judges each on what had been filed by then: a view of the past never sees a later proof or
/// a later guard. A count is only ever read at another scale on two proofs of different kinds that give the same one: a
/// filer repeats a mistake across its filings, and a figure that disagrees can be the wrong side itself.
/// </remarks>
public static class ShareCountScale
{
    /// <summary>Recorded with each decision; raise it when a verdict can change on the same filings.</summary>
    public const int Version = 2;

    public const string CoverCount = "EntityCommonStockSharesOutstanding";

    private const string Shares = "shares";
    private const string PerShareSuffix = "/shares";
    private const string PriceCurrency = "USD";

    private const string Basic = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string Diluted = "WeightedAverageNumberOfDilutedSharesOutstanding";
    private const string BasicAndDiluted = "WeightedAverageNumberOfShareOutstandingBasicAndDiluted";

    // What the filed count is multiplied by. Never a hundred: cents and percentages produce that on right figures.
    private static readonly decimal[] Factors =
    [
        .. ScaleErrors.Factors,
        .. ScaleErrors.Factors.Select(factor => 1m / factor),
    ];

    // The guards place a count between two readings at least a thousand apart, so they speak for the one within this.
    private const decimal GuardBand = 30m;

    // A split reaches a figure late or only in part, as when new shares are issued between two filings.
    private const decimal SplitBand = 1.35m;

    // A filing drawn up around a split can already state the new shares.
    private const int SplitNoticeDays = 90;

    // Beyond any company's shares even a million times over, and far from where the arithmetic overflows.
    private const decimal Uncountable = 1e18m;

    // A cover page count proves a scale only near the weighted period and while the shares hardly move.
    private const int MaxCoverDistanceDays = 210;
    private const decimal CoverBand = 2m;

    private const int MaxCumulativeSpanDays = FiscalPeriodSpanDays.MaxAnnual;
    private const int CentPlaces = 2;
    private const int MaxZeros = 6;

    // A figure of one or two digits is rounded by more than this, and then it is near too many others to prove one.
    private const decimal MostRounding = 0.05m;

    // Parts rounded to a good share of what they leave say nothing: 1,400,000 less 1,300,000 is anything to 200,000.
    private const decimal MostComponentSlack = 0.25m;

    private sealed record Earnings(string PerShare, string[] Income);

    private static readonly Earnings BasicEarnings = new(
        "EarningsPerShareBasic",
        ["NetIncomeLossAvailableToCommonStockholdersBasic", "NetIncomeLoss", "ProfitLoss"]
    );

    private static readonly Earnings DilutedEarnings = new(
        "EarningsPerShareDiluted",
        [
            "NetIncomeLossAvailableToCommonStockholdersDiluted",
            "NetIncomeLossAvailableToCommonStockholdersBasic",
            "NetIncomeLoss",
            "ProfitLoss",
        ]
    );

    private static readonly Earnings JointEarnings = new(
        "EarningsPerShareBasicAndDiluted",
        BasicEarnings.Income
    );

    private static readonly Earnings BasicContinuing = new(
        "IncomeLossFromContinuingOperationsPerBasicShare",
        ["IncomeLossFromContinuingOperations"]
    );

    private static readonly Earnings DilutedContinuing = new(
        "IncomeLossFromContinuingOperationsPerDilutedShare",
        ["IncomeLossFromContinuingOperations"]
    );

    private static readonly Dictionary<string, Earnings[]> EarningsOf = new(StringComparer.Ordinal)
    {
        [Basic] = [BasicEarnings, JointEarnings, BasicContinuing],
        [Diluted] = [DilutedEarnings, JointEarnings, DilutedContinuing],
        [BasicAndDiluted] =
        [
            JointEarnings,
            BasicEarnings,
            DilutedEarnings,
            BasicContinuing,
            DilutedContinuing,
        ],
    };

    // A joint line counts both bases, so it is a statement of either.
    private static readonly Dictionary<string, string[]> SameBasis = new(StringComparer.Ordinal)
    {
        [Basic] = [Basic, BasicAndDiluted],
        [Diluted] = [Diluted, BasicAndDiluted],
        [BasicAndDiluted] = [BasicAndDiluted, Basic, Diluted],
    };

    // Each repurchase count with the cost lines of the same programme. One programme is never compared with another.
    private static readonly Dictionary<string, string[]> CostOf = new(StringComparer.Ordinal)
    {
        ["StockRepurchasedDuringPeriodShares"] = ["StockRepurchasedDuringPeriodValue"],
        ["StockRepurchasedAndRetiredDuringPeriodShares"] =
        [
            "StockRepurchasedAndRetiredDuringPeriodValue",
        ],
        ["TreasuryStockSharesAcquired"] = ["TreasuryStockValueAcquiredCostMethod"],
    };

    private const string CashPaid = "PaymentsForRepurchaseOfCommonStock";

    /// <summary>The US GAAP tags of a family's counts.</summary>
    public static IReadOnlyCollection<string> CountTags(ShareCountFamily family) =>
        family == ShareCountFamily.WeightedAverage ? EarningsOf.Keys : CostOf.Keys;

    /// <summary>
    /// The lines that show a filing has several classes of stock when it states one of them for a class: its weighted
    /// counts, its earnings per share and its cover page count.
    /// </summary>
    public static IReadOnlyCollection<string> ClassTags { get; } =
        EarningsOf
            .Keys.Concat(EarningsOf.Values.SelectMany(lines => lines).Select(line => line.PerShare))
            .Append(CoverCount)
            .Distinct()
            .ToList();

    /// <summary>The US GAAP tags the verdict reads; <see cref="CoverCount"/> comes from the cover page taxonomy.</summary>
    public static IReadOnlyCollection<string> UsGaapTagsRead { get; } =
        EarningsOf
            .SelectMany(line =>
                line.Value.SelectMany(earnings => earnings.Income.Append(earnings.PerShare))
                    .Append(line.Key)
            )
            .Concat(CostOf.SelectMany(line => line.Value.Append(line.Key)))
            .Append(CashPaid)
            .Distinct()
            .ToList();

    /// <summary>
    /// Every verdict the issuer's filings supported on a share count that another figure contradicts by a thousand or a
    /// million, each for the days it held; those with no last day stand now. A count has none for the days nothing
    /// contradicted it, and is read as filed.
    /// </summary>
    public static List<ShareCountScaleVerdict> Judge(ShareCountEvidence evidence)
    {
        var all = Issuer.On(DateOnly.MaxValue, evidence);
        // Filings only add proofs, so a count that has none with every filing in hand never had one.
        var counts = evidence
            .Figures.Where(figure => figure.Unit == Shares && figure.Value is > 0 and < Uncountable)
            .Where(figure => HasProof(figure, all))
            .ToList();
        if (counts.Count == 0)
            return [];

        var open = new Dictionary<ShareCountFigure, ShareCountScaleVerdict>(
            ReferenceEqualityComparer.Instance
        );
        var verdicts = new List<ShareCountScaleVerdict>();
        var first = counts.Min(count => count.Filed);
        var days = evidence
            .Figures.Select(figure => figure.Filed)
            .Concat(evidence.Splits.Select(split => split.Effective))
            .Concat((evidence.Filings ?? []).Select(filing => filing.Filed))
            .Where(day => day >= first)
            .Distinct()
            .Order();
        foreach (var day in days)
        {
            var issuer = Issuer.On(day, evidence);
            foreach (var count in counts.Where(count => count.Filed <= day))
            {
                var verdict = EarningsOf.ContainsKey(count.Tag)
                    ? JudgeWeighted(count, issuer)
                    : JudgeRepurchased(count, issuer);
                open.TryGetValue(count, out var before);
                if (
                    before?.Outcome == verdict?.Outcome
                    && before?.Reason == verdict?.Reason
                    && before?.Factor == verdict?.Factor
                )
                    continue;
                if (before != null)
                    verdicts.Add(before with { KnownUntil = day });
                open.Remove(count);
                if (verdict != null)
                    open[count] = verdict with { KnownFrom = day };
            }
        }
        verdicts.AddRange(open.Values);
        return verdicts;
    }

    // The issuer's filings as they stood on a day.
    private sealed record Issuer(
        ILookup<(string Tag, DateOnly Start, DateOnly End), ShareCountFigure> ByPeriod,
        ILookup<string, ShareCountFigure> ByTag,
        List<ShareCountSplit> Splits,
        // With the announced and the later ones, which today's prices are adjusted for.
        List<ShareCountSplit> EverySplit,
        Dictionary<string, ShareCountFiling> Filings,
        Func<DateOnly, DateOnly, decimal?> TypicalClose
    )
    {
        public static Issuer On(DateOnly day, ShareCountEvidence evidence)
        {
            var figures = evidence.Figures.Where(figure => figure.Filed <= day).ToList();
            var splits = evidence
                .Splits.Where(split => split.Ratio > 0)
                .OrderBy(split => split.Effective)
                .ToList();
            return new Issuer(
                figures.ToLookup(figure => (figure.Tag, figure.Start, figure.End)),
                figures.ToLookup(figure => figure.Tag),
                splits.Where(split => split.Effective <= day).ToList(),
                splits,
                (evidence.Filings ?? [])
                    .Where(filing => filing.Filed <= day)
                    .GroupBy(filing => filing.Accession, StringComparer.Ordinal)
                    .ToDictionary(
                        filing => filing.Key,
                        filing => new ShareCountFiling(
                            filing.Key,
                            filing.Max(copy => copy.Filed),
                            filing.Any(copy => copy.IsRead),
                            filing.Any(copy => copy.StatesClasses)
                        ),
                        StringComparer.Ordinal
                    ),
                evidence.TypicalClose
            );
        }
    }

    private static bool HasProof(ShareCountFigure count, Issuer issuer) =>
        EarningsOf.ContainsKey(count.Tag)
            ? ComparativeProofs(count, SameBasis[count.Tag], issuer).Any()
                || EarningsProofs(count, EarningsPairs(count, issuer), ownFiling: false).Count > 0
            : CostOf.ContainsKey(count.Tag)
                && (
                    ComparativeProofs(count, [count.Tag], issuer).Any()
                    || Components(count, issuer)
                        .Any(component => Factors.Any(factor => component.Agrees(count, factor)))
                );

    private static ShareCountScaleVerdict JudgeWeighted(ShareCountFigure count, Issuer issuer)
    {
        var pairs = EarningsPairs(count, issuer);
        var own = pairs.Where(pair => pair.PerShare.Accession == count.Accession).ToList();
        var proofs = EarningsProofs(count, own, ownFiling: true);
        // A filing that tags its whole table of earnings per share in thousands vouches for the wrong count, and states the
        // full income elsewhere. One whose figures all vouch for the count settles it: whatever disagrees is wrong.
        var filedHolds = own.Any(pair => Gives(pair, count, 1m));
        if (proofs.Count == 0)
        {
            var others = pairs.Except(own).ToList();
            if (filedHolds || others.Any(pair => Gives(pair, count, 1m)))
                return null;
            proofs = EarningsProofs(count, others, ownFiling: false);
        }
        // Only the count's own earnings pair with a cover page: an earlier filing's can share its basis with the cover against
        // a count that was restated since. A filing whose own figures disagree proves nothing with one.
        else if (!filedHolds)
            proofs.AddRange(
                proofs
                    .Select(proof => proof.Factor)
                    .Distinct()
                    .Select(factor => CoverProof(count, factor, issuer))
                    .Where(proof => proof != null)
                    .ToList()
            );
        proofs.AddRange(ComparativeProofs(count, SameBasis[count.Tag], issuer));
        return Settle(
            ShareCountFamily.WeightedAverage,
            count,
            proofs,
            filedHolds,
            issuer,
            (factor, used) =>
                CoverGuard(count, factor, issuer) is var cover
                && (cover.Says != ShareCountScaleGuard.Silent || filedHolds)
                    ? cover
                    : EarningsGuard(count, factor, used, issuer)
        );
    }

    private static ShareCountScaleVerdict JudgeRepurchased(ShareCountFigure count, Issuer issuer)
    {
        var components = Components(count, issuer);
        var proofs = Factors
            .SelectMany(factor =>
                components
                    .Where(component => component.Agrees(count, factor))
                    .Select(component => new ShareCountScaleProof(
                        ShareCountScaleProofKind.CumulativeComponents,
                        factor,
                        component.Figures.All(figure => figure.Accession == count.Accession),
                        component.Figures
                    ))
            )
            .ToList();
        proofs.AddRange(ComparativeProofs(count, [count.Tag], issuer));
        return Settle(
            ShareCountFamily.Repurchased,
            count,
            proofs,
            // A filer that misstates every period alike confirms the wrong count with itself.
            filedHolds: components.Any(component => component.Agrees(count, 1m)),
            issuer,
            (factor, _) => PriceGuard(count, factor, issuer)
        );
    }

    private static ShareCountScaleVerdict Settle(
        ShareCountFamily family,
        ShareCountFigure count,
        List<ShareCountScaleProof> proofs,
        bool filedHolds,
        Issuer issuer,
        Func<decimal, List<ShareCountScaleProof>, ShareCountScaleGuardReading> guardOf
    )
    {
        if (proofs.Count == 0)
            return null;
        // The earliest proof of a scale counts, and ties never depend on the order the figures came in.
        proofs =
        [
            .. proofs
                .OrderBy(proof => proof.KnownOn)
                .ThenBy(proof => proof.Figures[0].Accession, StringComparer.Ordinal)
                .ThenBy(proof => proof.Figures[^1].Accession, StringComparer.Ordinal)
                .ThenBy(proof => proof.Figures[0].Tag, StringComparer.Ordinal)
                .ThenBy(proof => proof.Figures[0].Start)
                .ThenBy(proof => proof.Figures[0].End),
        ];
        var byFactor = proofs.GroupBy(proof => proof.Factor).ToList();
        if (byFactor.Count > 1)
            return new ShareCountScaleVerdict(
                family,
                count,
                ShareCountScaleOutcome.AsFiled,
                ShareCountScaleReason.SeveralScales,
                null,
                [.. byFactor.OrderBy(group => group.Key).Select(group => group.First())],
                ShareCountScaleGuardReading.Silent
            );

        var factor = byFactor[0].Key;
        var pair = IndependentPair(proofs);
        var used = pair ?? [proofs[0]];
        var guard = guardOf(factor, used);
        var (outcome, reason) =
            IsSplit(count, factor, used, issuer.Splits)
                ? (ShareCountScaleOutcome.AsFiled, ShareCountScaleReason.RecordedSplit)
            : guard.Says == ShareCountScaleGuard.SpeaksForFiled
                ? (ShareCountScaleOutcome.AsFiled, ShareCountScaleReason.GuardSpeaksForFiled)
            // One proof is one figure against others, and any of them can be the wrong side: only a guard tells.
            : guard.Says == ShareCountScaleGuard.Silent && (filedHolds || pair == null)
                ? (ShareCountScaleOutcome.AsFiled, ShareCountScaleReason.Undecided)
            : pair != null
                ? (ShareCountScaleOutcome.ReadAtProvenScale, ShareCountScaleReason.TwoProofs)
            : (ShareCountScaleOutcome.Refused, ShareCountScaleReason.OneProof);
        return new ShareCountScaleVerdict(family, count, outcome, reason, factor, used, guard);
    }

    // Two proofs of different kinds that no filing takes part in twice: one filing that misstates everything alike would
    // otherwise prove a right count wrong by itself. A count of the same period comes before one of a day near it.
    private static List<ShareCountScaleProof> IndependentPair(List<ShareCountScaleProof> proofs) =>
        proofs
            .Where(proof => proof.Kind == ShareCountScaleProofKind.Comparative)
            .Concat(proofs.Where(proof => proof.Kind == ShareCountScaleProofKind.CoverCount))
            .SelectMany(
                _ =>
                    proofs.Where(proof =>
                        proof.Kind
                            is ShareCountScaleProofKind.EarningsPerShare
                                or ShareCountScaleProofKind.CumulativeComponents
                    ),
                (count, other) => new List<ShareCountScaleProof> { count, other }
            )
            .FirstOrDefault(pair =>
                !pair[1].Figures.Any(figure => figure.Accession == pair[0].Figures[0].Accession)
            );

    // Another filing's cover page count near the period. It counts the shares of one day, not their average, so it tells a
    // thousand from one and nothing finer, and only while every cover page around agrees and no split is near.
    private static ShareCountScaleProof CoverProof(
        ShareCountFigure count,
        decimal factor,
        Issuer issuer
    )
    {
        var proposal = count.Value * factor;
        var window = Covers(issuer)
            .Where(cover => Math.Abs(Span(count.End, cover.End)) <= MaxCoverDistanceDays)
            .OrderBy(cover => cover.End >= count.Start && cover.End <= count.End ? 0 : 1)
            .ThenBy(cover => Math.Abs(Span(count.End, cover.End)))
            .ThenBy(cover => cover.Filed)
            .ThenBy(cover => cover.Accession, StringComparer.Ordinal)
            .ThenBy(cover => cover.Value)
            .ToList();
        if (
            window.Count == 0
            || window.Any(cover => !Within(cover.Value, proposal, CoverBand))
            || window.Max(cover => cover.Value) > window.Min(cover => cover.Value) * CoverBand
        )
            return null;
        var proof = window.Find(cover =>
            cover.Accession != count.Accession
            && cover.End <= cover.Filed
            && window.Count(other => other.Accession == cover.Accession) == 1
            && IsOneClass(count, cover, issuer)
            && !issuer.Splits.Exists(split =>
                split.Ratio != 1m
                && split.Effective >= Earlier(count.Start, cover.End)
                && split.Effective <= Later(count.Filed, cover.Filed)
            )
        );
        return proof == null
            ? null
            : new ShareCountScaleProof(ShareCountScaleProofKind.CoverCount, factor, false, [proof])
            {
                Checked = [.. window.Where(cover => cover != proof)],
            };
    }

    // Both filings were read with their dimensions, and neither they nor any other read between them states a class.
    private static bool IsOneClass(ShareCountFigure count, ShareCountFigure cover, Issuer issuer)
    {
        bool IsRead(string accession) =>
            issuer.Filings.TryGetValue(accession, out var filing) && filing.IsRead;
        var from = Earlier(count.Filed, cover.Filed);
        var to = Later(count.Filed, cover.Filed);
        return IsRead(count.Accession)
            && IsRead(cover.Accession)
            && !issuer.Filings.Values.Any(filing =>
                filing.StatesClasses && filing.Filed >= from && filing.Filed <= to
            );
    }

    private static DateOnly Earlier(DateOnly left, DateOnly right) => left < right ? left : right;

    private static DateOnly Later(DateOnly left, DateOnly right) => left > right ? left : right;

    // The same count of the same period in another filing, a thousand or a million times this one within rounding.
    private static IEnumerable<ShareCountScaleProof> ComparativeProofs(
        ShareCountFigure count,
        string[] tags,
        Issuer issuer
    ) =>
        tags.SelectMany(tag => issuer.ByPeriod[(tag, count.Start, count.End)])
            .Where(other =>
                other.Accession != count.Accession && other.Unit == count.Unit && other.Value > 0
            )
            .SelectMany(_ => Factors, (other, factor) => (Other: other, Factor: factor))
            .Where(pair =>
                Math.Abs(count.Value * pair.Factor - pair.Other.Value)
                <= Math.Max(Rounding(count) * pair.Factor, Rounding(pair.Other))
            )
            .Select(pair => new ShareCountScaleProof(
                ShareCountScaleProofKind.Comparative,
                pair.Factor,
                false,
                [pair.Other]
            ));

    // Earnings beside earnings per share of one filing, with the range of counts that gives both as printed.
    private sealed record EarningsPair(
        ShareCountFigure Income,
        ShareCountFigure PerShare,
        decimal Least,
        decimal Most,
        bool IsSmallest
    );

    private static List<EarningsPair> EarningsPairs(ShareCountFigure count, Issuer issuer)
    {
        var pairs = new List<EarningsPair>();
        foreach (var earnings in EarningsOf[count.Tag])
        {
            foreach (var perShare in issuer.ByPeriod[(earnings.PerShare, count.Start, count.End)])
            {
                if (!perShare.Unit.EndsWith(PerShareSuffix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var stated = Math.Abs(perShare.Value);
                var slack = PerShareRounding(perShare, issuer);
                // Below two rounding steps the range is too wide to say anything.
                if (stated < 2m * slack)
                    continue;
                foreach (var tag in earnings.Income)
                {
                    var income = issuer
                        .ByPeriod[(tag, count.Start, count.End)]
                        .FirstOrDefault(figure =>
                            figure.Accession == perShare.Accession
                            && perShare.Unit.Equals(
                                figure.Unit + PerShareSuffix,
                                StringComparison.OrdinalIgnoreCase
                            )
                            && Math.Sign(figure.Value) == Math.Sign(perShare.Value)
                        );
                    if (income == null)
                        continue;
                    var amount = Math.Abs(income.Value);
                    var rounding = Rounding(income);
                    pairs.Add(
                        new EarningsPair(
                            income,
                            perShare,
                            Math.Max(0m, amount - rounding) / (stated + slack),
                            (amount + rounding) / (stated - slack),
                            stated <= 2m * slack
                        )
                    );
                }
            }
        }
        return pairs;
    }

    private static List<ShareCountScaleProof> EarningsProofs(
        ShareCountFigure count,
        List<EarningsPair> pairs,
        bool ownFiling
    ) =>
        Factors
            .SelectMany(factor =>
                pairs
                    .Where(pair => Gives(pair, count, factor))
                    // A loss too small to print is often printed as the smallest cent, and would make any count too large.
                    .Where(pair => factor > 1m || !pair.IsSmallest)
                    .Select(pair => new ShareCountScaleProof(
                        ShareCountScaleProofKind.EarningsPerShare,
                        factor,
                        ownFiling,
                        [pair.Income, pair.PerShare]
                    ))
            )
            .ToList();

    private static bool Gives(EarningsPair pair, ShareCountFigure count, decimal factor)
    {
        var slack = Rounding(count);
        return (count.Value + slack) * factor >= pair.Least
            && (count.Value - slack) * factor <= pair.Most;
    }

    // What the other counts of the programme make of this period, and how far rounding can move it.
    private sealed record Component(
        decimal Value,
        decimal Slack,
        IReadOnlyList<ShareCountFigure> Figures
    )
    {
        public bool Agrees(ShareCountFigure count, decimal factor) =>
            Math.Abs(count.Value * factor - Value) <= Slack + Rounding(count) * factor;
    }

    private static List<Component> Components(ShareCountFigure count, Issuer issuer)
    {
        var programme = issuer
            .ByTag[count.Tag]
            .Where(figure => figure.Unit == count.Unit && figure.Value > 0)
            .ToList();
        var components = new List<Component>();
        foreach (var figure in programme)
        {
            // The year to date less the one before it, and a whole less the part that follows.
            var isWhole =
                Span(figure.Start, figure.End) <= MaxCumulativeSpanDays
                && (
                    figure.End == count.End && figure.Start < count.Start
                    || figure.Start == count.Start && figure.End > count.End
                );
            if (isWhole)
            {
                var (start, end) =
                    figure.End == count.End
                        ? (figure.Start, count.Start.AddDays(-1))
                        : (count.End.AddDays(1), figure.End);
                components.AddRange(
                    issuer
                        .ByPeriod[(count.Tag, start, end)]
                        .Where(part => part.Unit == count.Unit && part.Value > 0)
                        .Where(part => part.Value < figure.Value)
                        .Select(part => new Component(
                            figure.Value - part.Value,
                            Rounding(figure) + Rounding(part),
                            [figure, part]
                        ))
                );
            }
            // Two adjoining parts together.
            if (figure.Start == count.Start && figure.End < count.End)
                components.AddRange(
                    issuer
                        .ByPeriod[(count.Tag, figure.End.AddDays(1), count.End)]
                        .Where(part => part.Unit == count.Unit && part.Value > 0)
                        .Select(part => new Component(
                            figure.Value + part.Value,
                            Rounding(figure) + Rounding(part),
                            [figure, part]
                        ))
                );
        }
        components.RemoveAll(component => component.Slack > component.Value * MostComponentSlack);
        return components;
    }

    private static IEnumerable<ShareCountFigure> Covers(Issuer issuer) =>
        issuer
            .ByTag[CoverCount]
            .Where(figure => figure.Unit == Shares && figure.Value is > 0 and < Uncountable);

    // The cover page count of the count's own filing, or of the one filed nearest to it: an interim report abroad has none.
    private static ShareCountFigure Cover(ShareCountFigure count, Issuer issuer) =>
        Covers(issuer)
            .OrderBy(figure => figure.Accession == count.Accession ? 0 : 1)
            .ThenBy(figure => Math.Abs(Span(count.Filed, figure.Filed)))
            .ThenByDescending(figure => figure.Value)
            .ThenBy(figure => figure.Accession, StringComparer.Ordinal)
            .FirstOrDefault();

    private static ShareCountScaleGuardReading CoverGuard(
        ShareCountFigure count,
        decimal factor,
        Issuer issuer
    ) =>
        Cover(count, issuer) is { } cover
            ? new(Nearer(cover.Value, count.Value, count.Value * factor), [cover])
            : ShareCountScaleGuardReading.Silent;

    // A filer of several classes states no one cover count. Then the earnings and the earnings per share that contradict
    // the count have to be the size its other filings give them, or one of those two is the figure at the wrong scale.
    // One that always tags its income in thousands passes that, so a cover count far from both readings still has a say.
    private static ShareCountScaleGuardReading EarningsGuard(
        ShareCountFigure count,
        decimal factor,
        List<ShareCountScaleProof> proofs,
        Issuer issuer
    )
    {
        var earnings = proofs.Find(proof =>
            proof.Kind == ShareCountScaleProofKind.EarningsPerShare
        );
        if (earnings == null)
            return ShareCountScaleGuardReading.Silent;
        var usual = earnings.Figures.Select(figure => Usual(figure, issuer)).ToList();
        var cover = Cover(count, issuer);
        List<ShareCountFigure> read =
        [
            .. usual.Where(figure => figure != null),
            .. cover == null ? Array.Empty<ShareCountFigure>() : [cover],
        ];
        var speaks =
            earnings
                .Figures.Zip(usual)
                .All(pair =>
                    pair.Second != null
                    && Within(Math.Abs(pair.First.Value), Math.Abs(pair.Second.Value), GuardBand)
                )
            && (
                cover == null
                || Apart(cover.Value, count.Value * factor) < Apart(cover.Value, count.Value)
            );
        return new(
            speaks ? ShareCountScaleGuard.SpeaksForProven : ShareCountScaleGuard.Silent,
            read
        );
    }

    // The middle one, by size, of what the issuer's other filings state on the same line.
    private static ShareCountFigure Usual(ShareCountFigure figure, Issuer issuer)
    {
        var others = issuer
            .ByTag[figure.Tag]
            .Where(other =>
                other.Accession != figure.Accession && other.Unit == figure.Unit && other.Value != 0
            )
            .OrderBy(other => Math.Abs(other.Value))
            .ThenBy(other => other.Filed)
            .ThenBy(other => other.Accession, StringComparer.Ordinal)
            .ThenBy(other => other.Start)
            .ThenBy(other => other.End)
            .ToList();
        return others.Count == 0 ? null : others[others.Count / 2];
    }

    // What one share cost in the count's own filing, against a typical close of the period.
    private static ShareCountScaleGuardReading PriceGuard(
        ShareCountFigure count,
        decimal factor,
        Issuer issuer
    )
    {
        var cost = CostOf[count.Tag]
            .Append(CashPaid)
            .Select(tag =>
                issuer
                    .ByPeriod[(tag, count.Start, count.End)]
                    .FirstOrDefault(figure =>
                        figure.Accession == count.Accession
                        && figure.Unit == PriceCurrency
                        && figure.Value != 0
                    )
            )
            .FirstOrDefault(figure => figure != null);
        if (
            cost == null
            || issuer.TypicalClose?.Invoke(count.Start, count.End) is not { } today
            || today <= 0m
        )
            return ShareCountScaleGuardReading.Silent;
        // The filing counts shares as they stood when it was filed; the close is on today's.
        var close = issuer
            .EverySplit.Where(split => split.Effective > count.Filed)
            .Aggregate(today, (price, split) => price * split.Ratio);
        return new(
            Nearer(Math.Abs(cost.Value) / close, count.Value, count.Value * factor),
            [cost],
            close
        );
    }

    private static ShareCountScaleGuard Nearer(decimal expected, decimal filed, decimal proven)
    {
        if (expected is <= 0 or >= Uncountable)
            return ShareCountScaleGuard.Silent;
        return Within(expected, filed, GuardBand) ? ShareCountScaleGuard.SpeaksForFiled
            : Within(expected, proven, GuardBand) ? ShareCountScaleGuard.SpeaksForProven
            : ShareCountScaleGuard.Silent;
    }

    // Any run of recorded splits, in either direction, that is about as large as the scale.
    private static bool IsSplit(
        ShareCountFigure count,
        decimal factor,
        List<ShareCountScaleProof> proofs,
        List<ShareCountSplit> splits
    )
    {
        var last = proofs
            .Select(proof => proof.KnownOn)
            .Append(count.Filed)
            .Max()
            .AddDays(SplitNoticeDays);
        var inReach = splits
            .Where(split => split.Effective >= count.Start && split.Effective <= last)
            .ToList();
        for (var first = 0; first < inReach.Count; first++)
        {
            var ratio = 1m;
            foreach (var split in inReach.Skip(first))
            {
                ratio *= split.Ratio;
                if (Within(ratio, factor, SplitBand) || Within(1m / ratio, factor, SplitBand))
                    return true;
            }
        }
        return false;
    }

    private static bool Within(decimal left, decimal right, decimal band) =>
        Apart(left, right) <= band;

    // How many times the larger of two positive figures is the smaller.
    private static decimal Apart(decimal left, decimal right) =>
        Math.Max(left, right) / Math.Min(left, right);

    private static int Span(DateOnly start, DateOnly end) => end.DayNumber - start.DayNumber;

    // Half the last digit a figure is stated to. Its own zeros say how far it is rounded, since Company Facts carries no
    // precision, and a filed rounding only narrows that: a count tagged in the wrong scale can claim one coarser than
    // itself.
    private static decimal Rounding(ShareCountFigure figure)
    {
        var places = Places(figure.Value);
        if (places > 0)
            return Math.Min(1m / Power(places) / 2m, Math.Abs(figure.Value) * MostRounding);
        var most = figure.Decimals is < 0 ? Math.Min(-figure.Decimals.Value, MaxZeros) : MaxZeros;
        var zeros = 0;
        for (
            var value = Math.Abs(figure.Value);
            zeros < most && value != 0 && value % 10m == 0;
            value /= 10m
        )
            zeros++;
        return Math.Min(Power(zeros) / 2m, Math.Abs(figure.Value) * MostRounding);
    }

    // Earnings per share are printed to the cent, or finer where the filing shows one that is.
    private static decimal PerShareRounding(ShareCountFigure perShare, Issuer issuer) =>
        1m
        / Power(
            issuer
                .ByTag[perShare.Tag]
                .Where(figure => figure.Accession == perShare.Accession)
                .Select(figure => Places(figure.Value))
                .Append(CentPlaces)
                .Max()
        )
        / 2m;

    private static int Places(decimal value)
    {
        value = Math.Abs(value);
        var places = 0;
        while (places < MaxZeros && value != decimal.Truncate(value))
        {
            value *= 10m;
            places++;
        }
        return places;
    }

    private static decimal Power(int exponent)
    {
        var power = 1m;
        for (var i = 0; i < exponent; i++)
            power *= 10m;
        return power;
    }
}
