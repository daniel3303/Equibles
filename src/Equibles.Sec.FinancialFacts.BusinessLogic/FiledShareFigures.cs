using System.Text.RegularExpressions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Two mistakes SEC filers make in their own XBRL. An IFRS weighted average share count tagged without the scale its
/// statement prints it in: Royal Bank of Canada's 40-F for fiscal 2018 tags 1,450,485 diluted shares for the year, in
/// thousands. And a loss per share tagged positive, because the line is called "loss per share": TMC the metals
/// company, every year. US GAAP share counts are evidence as filed and never changed (<see cref="MayChange"/>).
/// </summary>
/// <remarks>
/// Judged on an issuer's figures as filed, all at once, so the verdicts never depend on which filing was read first.
/// Profit over earnings per share says that one of three figures is off, never which (Kentucky First Federal tags its
/// profit, not its shares, a thousand times too large), so a count needs another filing to prove the size.
/// </remarks>
public static partial class FiledShareFigures
{
    /// <summary>Recorded with each refusal; raise it when a verdict can change on the same filings.</summary>
    public const int Version = 1;

    private const string SharesUnit = "shares";
    private const string PerShareSuffix = "/" + SharesUnit;

    private static readonly decimal[] Factors = [1_000m, 1_000_000m, 0.001m, 0.000001m];

    // How far profit over earnings per share may lie from the count, or from a whole factor of it.
    private const decimal RatioTolerance = 0.02m;

    // Below ten cents, rounding to a cent alone moves the ratio past the tolerance.
    private const decimal SmallestScaleEarnings = 0.10m;

    // Issues and buybacks between two reports of the same or an adjacent period.
    private const decimal CountRange = 1.25m;

    // A count that confirms the filed size speaks against a correction from any period this near.
    private const int NearDays = 370;

    // Fiscal periods of 52 or 53 weeks start and end a few days off the calendar's.
    private const int PeriodDrift = 10;
    private const int YearDays = 365;

    private const decimal EarningsTolerance = 0.05m;
    private const int FewestDecimals = 2;
    private const int MostDecimals = 28;

    private enum Kind
    {
        Earnings,
        Shares,
        CommonProfit,
        ParentProfit,
        TotalProfit,
        Minority,
        Preferred,
        Discontinued,
    }

    private enum Basis
    {
        Any,
        Basic,
        Diluted,
        Both,
    }

    // Every line of the two taxonomies (US GAAP 2012 to 2025, IFRS 2024) that states what a discontinued operation earned,
    // lost or sold for, whole or per share, and the older names filers still use. Its cash flows, tax lines, assets and
    // the revenue and costs inside it are left out: none is tagged without one of these.
    private static readonly string[] DiscontinuedUsGaap =
    [
        "IncomeLossFromDiscontinuedOperationsNetOfTax",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxAttributableToReportingEntity",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxAttributableToNoncontrollingInterest",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxIncludingPortionAttributableToNoncontrollingInterest",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerBasicShare",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerDilutedShare",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerBasicAndDilutedShare",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerOutstandingGeneralPartnershipUnit1",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerOutstandingLimitedPartnershipAndGeneralPartnershipUnitBasic",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerOutstandingLimitedPartnershipAndGeneralPartnershipUnitBasicAndDiluted",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerOutstandingLimitedPartnershipUnitBasic",
        "IncomeLossFromDiscontinuedOperationsNetOfTaxPerOutstandingLimitedPartnershipUnitDiluted1",
        "IncomeLossFromDispositionOfDiscontinuedOperationsForOtherStockPerBasicShare",
        "NetIncomeLossFromDiscontinuedOperationsAvailableToCommonShareholdersBasic",
        "NetIncomeLossFromDiscontinuedOperationsAvailableToCommonShareholdersDiluted",
        "UndistributedDiscontinuedOperationEarningsLossBasic",
        "UndistributedDiscontinuedOperationEarningsLossDiluted",
        "UndistributedDiscontinuedOperationEarningsLossAllocationToParticipatingSecuritiesBasic",
        "UndistributedDiscontinuedOperationEarningsLossAllocationToParticipatingSecuritiesDiluted",
        "UndistributedEarningsLossFromDiscontinuedOperationsAvailableToCommonShareholdersBasic",
        "UndistributedEarningsLossFromDiscontinuedOperationsAvailableToCommonShareholdersDiluted",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationNetOfTax",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationNetOfTaxPerBasicShare",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationNetOfTaxPerDilutedShare",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationNetOfTaxPerBasicAndDilutedShare",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationBeforeIncomeTax",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationDuringPhaseOutPeriodBeforeIncomeTax",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationDuringPhaseOutPeriodBeforeIncomeTaxAttributableToNoncontrollingInterest",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationDuringPhaseOutPeriodBeforeIncomeTaxAttributableToParent",
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationDuringPhaseOutPeriodNetOfTax",
        "DiscontinuedOperationGainLossFromDisposalOfDiscontinuedOperationBeforeIncomeTax",
        "DiscontinuedOperationGainLossOnDisposalOfDiscontinuedOperationNetOfTax",
        "DiscontinuedOperationGainLossOnDisposalOfDiscontinuedOperationNetOfTaxPerBasicShare",
        "DiscontinuedOperationGainLossOnDisposalOfDiscontinuedOperationNetOfTaxPerDilutedShare",
        "DiscontinuedOperationGainLossOnDisposalOfDiscontinuedOperationNetOfTaxPerBasicAndDilutedShare",
        "DiscontinuedOperationProvisionForLossGainOnDisposalBeforeIncomeTax",
        "DiscontinuedOperationProvisionForLossGainOnDisposalNetOfTax",
        "DiscontinuedOperationAmountOfAdjustmentToPriorPeriodGainLossOnDisposalBeforeIncomeTax",
        "DiscontinuedOperationAmountOfAdjustmentToPriorPeriodGainLossOnDisposalNetOfTax",
        "DiscontinuedOperationAmountOfOtherIncomeLossFromDispositionOfDiscontinuedOperationNetOfTax",
        "DiscontinuedOperationAmountOfOtherIncomeLossFromDispositionOfDiscontinuedOperationsBeforeIncomeTax",
        "GainLossOnDispositionOfRealEstateDiscontinuedOperations",
        "ClosedBlockOperationsIncomeLossFromDiscontinuedOperationsNetOfTax",
    ];

    private static readonly string[] DiscontinuedIfrs =
    [
        "ProfitLossFromDiscontinuedOperations",
        "ProfitLossBeforeTaxDiscontinuedOperations",
        "ExpenseIncomeOnDiscontinuedOperations",
        "IncomeFromDiscontinuedOperationsAttributableToOwnersOfParent",
        "ProfitLossFromDiscontinuedOperationsAttributableToNoncontrollingInterests",
        "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntity",
        "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects",
        "ProfitLossFromDiscontinuedOperationsAttributableToParticipatingEquityInstrumentsOtherThanOrdinarySharesUsedInCalculatingBasicEarningsLossPerInstrument",
        "ProfitLossFromDiscontinuedOperationsAttributableToParticipatingEquityInstrumentsOtherThanOrdinarySharesUsedInCalculatingDilutedEarningsLossPerInstrument",
        "GainLossRecognisedOnMeasurementToFairValueLessCostsToSellOrOnDisposalOfAssetsOrDisposalGroupsConstitutingDiscontinuedOperation",
        "ComprehensiveIncomeFromDiscontinuedOperations",
        "ComprehensiveIncomeFromDiscontinuedOperationsAttributableToOwnersOfParent",
        "ComprehensiveIncomeFromDiscontinuedOperationsAttributableToNoncontrollingInterests",
        "BasicEarningsLossPerShareFromDiscontinuedOperations",
        "DilutedEarningsLossPerShareFromDiscontinuedOperations",
        "BasicAndDilutedEarningsLossPerShareFromDiscontinuedOperations",
        "BasicEarningsLossPerShareFromDiscontinuedOperationsIncludingNetMovementInRegulatoryDeferralAccountBalancesAndNetMovementInRelatedDeferredTax",
        "DilutedEarningsLossPerShareFromDiscontinuedOperationsIncludingNetMovementInRegulatoryDeferralAccountBalancesAndNetMovementInRelatedDeferredTax",
        "BasicEarningsLossPerInstrumentFromDiscontinuedOperationsParticipatingEquityInstrumentsOtherThanOrdinaryShares",
        "DilutedEarningsLossPerInstrumentFromDiscontinuedOperationsParticipatingEquityInstrumentsOtherThanOrdinaryShares",
    ];

    private static readonly Dictionary<
        (FactTaxonomy Taxonomy, string Tag),
        (Kind Kind, Basis Basis)
    > Lines = new(
        DiscontinuedUsGaap
            .Select(tag => (Taxonomy: FactTaxonomy.UsGaap, Tag: tag))
            .Concat(DiscontinuedIfrs.Select(tag => (Taxonomy: FactTaxonomy.IfrsFull, Tag: tag)))
            .Select(line => KeyValuePair.Create(line, (Kind.Discontinued, Basis.Any)))
    )
    {
        [(FactTaxonomy.UsGaap, "EarningsPerShareBasic")] = (Kind.Earnings, Basis.Basic),
        [(FactTaxonomy.UsGaap, "EarningsPerShareDiluted")] = (Kind.Earnings, Basis.Diluted),
        [(FactTaxonomy.UsGaap, "EarningsPerShareBasicAndDiluted")] = (Kind.Earnings, Basis.Both),
        [(FactTaxonomy.IfrsFull, "BasicEarningsLossPerShare")] = (Kind.Earnings, Basis.Basic),
        [(FactTaxonomy.IfrsFull, "DilutedEarningsLossPerShare")] = (Kind.Earnings, Basis.Diluted),
        [(FactTaxonomy.IfrsFull, "BasicAndDilutedEarningsLossPerShare")] = (
            Kind.Earnings,
            Basis.Both
        ),
        [(FactTaxonomy.UsGaap, "WeightedAverageNumberOfSharesOutstandingBasic")] = (
            Kind.Shares,
            Basis.Basic
        ),
        [(FactTaxonomy.UsGaap, "WeightedAverageNumberOfDilutedSharesOutstanding")] = (
            Kind.Shares,
            Basis.Diluted
        ),
        [(FactTaxonomy.UsGaap, "WeightedAverageNumberOfShareOutstandingBasicAndDiluted")] = (
            Kind.Shares,
            Basis.Both
        ),
        [(FactTaxonomy.IfrsFull, "WeightedAverageShares")] = (Kind.Shares, Basis.Basic),
        [(FactTaxonomy.IfrsFull, "AdjustedWeightedAverageShares")] = (Kind.Shares, Basis.Diluted),
        [(FactTaxonomy.UsGaap, "NetIncomeLossAvailableToCommonStockholdersBasic")] = (
            Kind.CommonProfit,
            Basis.Basic
        ),
        [(FactTaxonomy.UsGaap, "NetIncomeLossAvailableToCommonStockholdersDiluted")] = (
            Kind.CommonProfit,
            Basis.Diluted
        ),
        [(FactTaxonomy.IfrsFull, "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntity")] = (
            Kind.CommonProfit,
            Basis.Basic
        ),
        [
            (
                FactTaxonomy.IfrsFull,
                "ProfitLossAttributableToOrdinaryEquityHoldersOfParentEntityIncludingDilutiveEffects"
            )
        ] = (Kind.CommonProfit, Basis.Diluted),
        [(FactTaxonomy.UsGaap, "NetIncomeLoss")] = (Kind.ParentProfit, Basis.Any),
        [(FactTaxonomy.IfrsFull, "ProfitLossAttributableToOwnersOfParent")] = (
            Kind.ParentProfit,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "ProfitLoss")] = (Kind.TotalProfit, Basis.Any),
        [(FactTaxonomy.IfrsFull, "ProfitLoss")] = (Kind.TotalProfit, Basis.Any),
        [(FactTaxonomy.UsGaap, "NetIncomeLossAttributableToNoncontrollingInterest")] = (
            Kind.Minority,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "NetIncomeLossAttributableToRedeemableNoncontrollingInterest")] = (
            Kind.Minority,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "NetIncomeLossAttributableToNonredeemableNoncontrollingInterest")] =
            (Kind.Minority, Basis.Any),
        [(FactTaxonomy.IfrsFull, "ProfitLossAttributableToNoncontrollingInterests")] = (
            Kind.Minority,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "PreferredStockDividendsIncomeStatementImpact")] = (
            Kind.Preferred,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "PreferredStockDividendsAndOtherAdjustments")] = (
            Kind.Preferred,
            Basis.Any
        ),
        [(FactTaxonomy.UsGaap, "DividendsPreferredStock")] = (Kind.Preferred, Basis.Any),
        [(FactTaxonomy.UsGaap, "DividendsPreferredStockCash")] = (Kind.Preferred, Basis.Any),
        [(FactTaxonomy.UsGaap, "TemporaryEquityAccretionToRedemptionValueAdjustment")] = (
            Kind.Preferred,
            Basis.Any
        ),
        [
            (
                FactTaxonomy.IfrsFull,
                "DividendsRecognisedAsDistributionsToOwnersOfParentPreferenceShares"
            )
        ] = (Kind.Preferred, Basis.Any),
        [(FactTaxonomy.IfrsFull, "AdjustmentForPreferenceShareDividends")] = (
            Kind.Preferred,
            Basis.Any
        ),
    };

    /// <summary>Every concept a judgement reads; a caller loads all of an issuer's consolidated facts of them.</summary>
    public static IReadOnlyCollection<(FactTaxonomy Taxonomy, string Tag)> ConceptsRead =>
        Lines.Keys;

    /// <summary>
    /// True for a consolidated fact of an SEC filing. The accession tells them apart: European, Chinese and Hong Kong
    /// reports are stored under the same sources with identifiers of their own.
    /// </summary>
    public static bool Reads(FinancialFact fact) =>
        fact.DimensionsKey == "" && SecAccession().IsMatch(fact.AccessionNumber ?? "");

    [GeneratedRegex(@"\A[0-9]{10}-[0-9]{2}-[0-9]{6}\z")]
    private static partial Regex SecAccession();

    /// <summary>
    /// True for a line a verdict may change: earnings per share, and an IFRS weighted share count. A US GAAP count is
    /// evidence at the size its filing tags, and no figure is judged at any other size of it.
    /// </summary>
    public static bool MayChange(FactTaxonomy taxonomy, string tag) =>
        Lines.TryGetValue((taxonomy, tag), out var line)
        && (
            line.Kind == Kind.Earnings
            || (line.Kind == Kind.Shares && taxonomy == FactTaxonomy.IfrsFull)
        );

    /// <summary>
    /// The verdicts on one issuer's figures. <paramref name="asFiled"/> holds its facts of <see cref="ConceptsRead"/>,
    /// each at the value its filing tags, whatever is stored; a fact without a verdict stays as filed.
    /// </summary>
    public static IReadOnlyList<FiledShareVerdict> Judge(
        IReadOnlyCollection<FinancialFact> asFiled,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        IReadOnlyCollection<StockSplit> splits
    )
    {
        var periods = asFiled
            .Where(Reads)
            .Select(fact =>
                concepts.TryGetValue(fact.FinancialConceptId, out var concept)
                && Lines.TryGetValue(concept, out var line)
                    ? new Figure(fact, line.Kind, line.Basis)
                    : null
            )
            // A zero says nothing as a profit, a count or earnings; as a minority, a preferred dividend or a discontinued
            // operation it says that the filing has the line.
            .Where(figure =>
                figure != null
                && (
                    figure.Fact.Value != 0
                    || figure.Kind is Kind.Minority or Kind.Preferred or Kind.Discontinued
                )
            )
            .GroupBy(figure =>
                (figure.Fact.AccessionNumber, figure.Fact.PeriodStart, figure.Fact.PeriodEnd)
            )
            .Select(period => new Period([.. period]))
            .ToList();

        var counts = JudgeCounts(periods, concepts, splits);
        var corrected = new Dictionary<FinancialFact, decimal>(ReferenceEqualityComparer.Instance);
        foreach (var (verdict, size) in counts)
            corrected.Add(verdict.Fact, size);
        var misSigned = MisSignedOwners(asFiled, concepts);
        return
        [
            .. counts.Select(count => count.Verdict),
            .. periods.SelectMany(period => JudgeEarnings(period, corrected, misSigned)),
        ];
    }

    // Each verdict with the size it proves, which a count always has.
    private static List<(FiledShareVerdict Verdict, decimal Size)> JudgeCounts(
        List<Period> periods,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts,
        IReadOnlyCollection<StockSplit> splits
    )
    {
        var counts = periods.SelectMany(period => period.Counts()).ToList();
        var suspects = counts
            .Where(count =>
                concepts[count.Shares.FinancialConceptId] is var concept
                && MayChange(concept.Taxonomy, concept.Tag)
            )
            .Select(count => (Count: count, Factor: FactorOf(count.Ratio)))
            .Where(suspect =>
                suspect.Factor != null
                && Math.Abs(suspect.Count.Earnings.Value) >= SmallestScaleEarnings
            )
            .ToList();
        if (suspects.Count == 0)
            return [];
        var proven = counts.Where(count => IsNear(count.Ratio, 1m)).ToList();
        var verdicts = new List<(FiledShareVerdict Verdict, decimal Size)>();
        foreach (var (count, factor) in suspects)
        {
            var fact = count.Shares;
            var right = fact.Value * factor.Value;
            var others = proven
                .Where(other =>
                    other.Shares.AccessionNumber != fact.AccessionNumber
                    && DaysApart(other.Shares, fact) <= NearDays
                )
                .ToList();
            // A statement restates its counts for the splits before its filing, so each is on its filing date's basis.
            // A split on record with the wrong day must not turn a count that confirms the filed size into one that
            // does not, so that side is asked with and without it.
            if (
                others.Any(other =>
                    AreOneCount(other.Shares.Value, fact.Value)
                    || AreOneCount(OnOneBasis(other.Shares), OnOneBasis(fact))
                )
            )
                continue;
            var witness = others
                .Where(other =>
                    AreSameOrAdjacent(other.Shares, fact)
                    && AreOneCount(
                        OnOneBasis(other.Shares),
                        right * SplitAdjustment.ShareCountFactor(fact.FiledDate, splits)
                    )
                )
                .OrderBy(other => DaysApart(other.Shares, fact))
                .ThenBy(other => other.Shares.FiledDate)
                .ThenBy(other => other.Shares.AccessionNumber, StringComparer.Ordinal)
                .ThenBy(other => other.Shares.PeriodStart)
                .ThenBy(other => other.Shares.FinancialConceptId)
                .FirstOrDefault();
            if (witness != null)
                verdicts.Add(
                    (
                        new FiledShareVerdict(
                            fact,
                            FiledShareRule.CorrectedShareCount,
                            right,
                            count.Profit,
                            count.Earnings,
                            fact,
                            fact.Value,
                            count.Ratio,
                            new FiledShareWitness(witness.Shares, witness.Profit, witness.Earnings)
                        ),
                        right
                    )
                );
        }
        return verdicts;

        decimal OnOneBasis(FinancialFact fact) =>
            fact.Value * SplitAdjustment.ShareCountFactor(fact.FiledDate, splits);
    }

    private static IEnumerable<FiledShareVerdict> JudgeEarnings(
        Period period,
        Dictionary<FinancialFact, decimal> corrected,
        HashSet<string> misSigned
    )
    {
        foreach (var figure in period.Of(Kind.Earnings).Where(figure => figure.Fact.Value > 0))
        {
            var earnings = figure.Fact;
            var currency = CurrencyOf(earnings.Unit);
            // Where two profit lines differ in sign, or a filing of the issuer proves the owners' line tagged with the
            // wrong one (OwnersProfitSign: PicPay tags each profit as a loss), the loss is in doubt and not the EPS.
            if (
                currency == null
                || misSigned.Contains(currency)
                || !period.StatesOnlyLosses(currency)
                || period.Profit(figure.Basis, currency) is not { } profit
            )
                continue;
            // A total shared with a minority is not what the earnings per share divide.
            var isTotal = profit.Kind == Kind.TotalProfit;
            if (isTotal && period.Of(Kind.Minority).Any())
                continue;
            var shares = period.Shares(figure.Basis);
            var count =
                shares == null ? (decimal?)null : corrected.GetValueOrDefault(shares, shares.Value);
            var ratio = count is { } read ? RatioOf(profit.Fact, earnings, read) : null;
            // The product is the same with the two tags swapped: Visium files 0.21 shares beside 777,893 a share.
            var isProven =
                ratio is { } size
                && (
                    Math.Abs(size - 1m) <= EarningsTolerance
                    || RoundsTo(earnings, profit.Fact.Value, count.Value)
                )
                && count > earnings.Value
                && !period.Of(Kind.Preferred).Any()
                && !period.Of(Kind.Discontinued).Any();
            if (!isProven && isTotal)
                continue;
            yield return new FiledShareVerdict(
                earnings,
                isProven
                    ? FiledShareRule.CorrectedLossPerShare
                    : FiledShareRule.UnprovenLossPerShare,
                isProven ? -earnings.Value : null,
                profit.Fact,
                earnings,
                shares,
                count,
                ratio,
                null
            );
        }
    }

    // The currencies in which one of the issuer's filings proves its owners' profit tagged with the opposite sign.
    private static HashSet<string> MisSignedOwners(
        IReadOnlyCollection<FinancialFact> asFiled,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> concepts
    )
    {
        var ownersIds = concepts
            .Where(concept =>
                OwnersProfitSign.IsOwnersProfit(concept.Value.Taxonomy, concept.Value.Tag)
            )
            .Select(concept => concept.Key)
            .ToHashSet();
        return OwnersProfitSign
            .Read(
                [
                    .. asFiled.Where(fact =>
                        Reads(fact) && ownersIds.Contains(fact.FinancialConceptId)
                    ),
                ],
                ownersIds,
                [.. asFiled.Where(Reads)],
                concepts
            )
            .Negated.Select(fact => fact.Unit)
            .ToHashSet(StringComparer.Ordinal);
    }

    // Whether the loss per share, printed as the filing prints it, is the tagged figure: 0.0545 is 0.05 to the cent.
    private static bool RoundsTo(FinancialFact earnings, decimal profit, decimal shares)
    {
        var perShare = Math.Abs((double)profit / (double)shares);
        return perShare < 1e12
            && Math.Round(
                (decimal)perShare,
                PrintedDecimals(earnings),
                MidpointRounding.AwayFromZero
            ) == earnings.Value;
    }

    // The decimals the filing reports, and never fewer than the value shows: some report 0 or less beside 0.05. Without
    // a number of them (none stored, or an exact value), at least cents, because Company Facts states 0.10 as 0.1.
    private static int PrintedDecimals(FinancialFact earnings)
    {
        var shown = (int)earnings.Value.Scale;
        while (shown > 0 && earnings.Value == Math.Round(earnings.Value, shown - 1))
            shown--;
        return Math.Max(
            shown,
            earnings.Decimals is >= 0 and <= MostDecimals and var reported
                ? reported
                : FewestDecimals
        );
    }

    // In double: a mistagged figure can leave the quotient outside what a decimal holds.
    private static decimal? RatioOf(FinancialFact profit, FinancialFact earnings, decimal shares)
    {
        var ratio = Math.Abs((double)profit.Value / (double)earnings.Value / (double)shares);
        return ratio is > 1e-12 and < 1e12 ? (decimal)ratio : null;
    }

    private static decimal? FactorOf(decimal ratio) =>
        Factors
            .Where(factor => IsNear(ratio, factor))
            .Select(factor => (decimal?)factor)
            .FirstOrDefault();

    private static bool IsNear(decimal ratio, decimal factor) =>
        Math.Abs(ratio - factor) <= factor * RatioTolerance;

    private static bool AreOneCount(decimal left, decimal right) =>
        left <= right * CountRange && right <= left * CountRange;

    // The same reporting period, the one just before or after it, or the same one a year apart, each of one length: a
    // first quarter is beside the second and the next year's first, and never beside the fourth of its own year.
    private static bool AreSameOrAdjacent(FinancialFact left, FinancialFact right)
    {
        var (earlier, later) =
            left.PeriodStart <= right.PeriodStart ? (left, right) : (right, left);
        var starts = later.PeriodStart.DayNumber - earlier.PeriodStart.DayNumber;
        var ends = later.PeriodEnd.DayNumber - earlier.PeriodEnd.DayNumber;
        if (Math.Abs(starts - ends) > PeriodDrift)
            return false;
        var gap = later.PeriodStart.DayNumber - earlier.PeriodEnd.DayNumber;
        return starts <= PeriodDrift
            || Math.Abs(gap) <= PeriodDrift
            || Math.Abs(starts - YearDays) <= PeriodDrift;
    }

    private static int DaysApart(FinancialFact left, FinancialFact right) =>
        Math.Abs(left.PeriodEnd.DayNumber - right.PeriodEnd.DayNumber);

    private static string CurrencyOf(string perShareUnit) =>
        perShareUnit?.EndsWith(PerShareSuffix, StringComparison.Ordinal) == true
            ? perShareUnit[..^PerShareSuffix.Length]
            : null;

    private sealed record Figure(FinancialFact Fact, Kind Kind, Basis Basis);

    // A count beside the profit and earnings per share its filing states for it; the ratio is profit over earnings per
    // share over the count, so 1 where the three agree.
    private sealed record Count(
        FinancialFact Shares,
        FinancialFact Profit,
        FinancialFact Earnings,
        decimal Ratio
    );

    // What one filing states for one exact period.
    private sealed class Period(List<Figure> figures)
    {
        private static readonly Basis[] BasicFirst = [Basis.Basic, Basis.Diluted];
        private static readonly Basis[] DilutedFirst = [Basis.Diluted, Basis.Basic];

        public IEnumerable<Figure> Of(Kind kind) => figures.Where(figure => figure.Kind == kind);

        public bool StatesOnlyLosses(string currency) =>
            Profits(currency).All(figure => figure.Fact.Value < 0);

        /// <summary>The profit the earnings per share divide: the common holders', else the parent's, else the total.</summary>
        public Figure Profit(Basis basis, string currency)
        {
            var profits = Profits(currency).ToList();
            return (basis == Basis.Diluted ? DilutedFirst : BasicFirst)
                    .Select(line =>
                        profits.Find(figure =>
                            figure.Kind == Kind.CommonProfit && figure.Basis == line
                        )
                    )
                    .FirstOrDefault(figure => figure != null)
                ?? profits.Find(figure => figure.Kind == Kind.ParentProfit)
                ?? profits.Find(figure => figure.Kind == Kind.TotalProfit);
        }

        public FinancialFact Shares(Basis basis) =>
            First(
                Kind.Shares,
                basis switch
                {
                    Basis.Diluted => [Basis.Diluted, Basis.Both, Basis.Basic],
                    Basis.Basic => [Basis.Basic, Basis.Both, Basis.Diluted],
                    _ => [Basis.Both, Basis.Basic, Basis.Diluted],
                },
                SharesUnit
            );

        // Each share count with the earnings per share of its own line: a basic figure never judges a diluted count.
        public IEnumerable<Count> Counts()
        {
            var currency = Of(Kind.Earnings)
                .Select(figure => CurrencyOf(figure.Fact.Unit))
                .Where(unit => unit != null && Profits(unit).Any())
                .OrderBy(unit => unit != "USD")
                .ThenBy(unit => unit, StringComparer.Ordinal)
                .FirstOrDefault();
            if (currency == null)
                yield break;
            foreach (
                var figure in Of(Kind.Shares)
                    .Where(figure => figure.Fact.Unit == SharesUnit && figure.Fact.Value > 0)
            )
            {
                var earnings = First(
                    Kind.Earnings,
                    figure.Basis == Basis.Both
                        ? [Basis.Both, Basis.Diluted, Basis.Basic]
                        : [figure.Basis, Basis.Both],
                    currency + PerShareSuffix
                );
                if (earnings == null)
                    continue;
                var profit = Profit(figure.Basis, currency).Fact;
                if (RatioOf(profit, earnings, figure.Fact.Value) is { } ratio)
                    yield return new Count(figure.Fact, profit, earnings, ratio);
            }
        }

        private IEnumerable<Figure> Profits(string currency) =>
            figures.Where(figure =>
                figure.Kind is Kind.CommonProfit or Kind.ParentProfit or Kind.TotalProfit
                && figure.Fact.Unit == currency
            );

        // A count below zero is another figure under the tag, the loss per share as a rule.
        private FinancialFact First(Kind kind, Basis[] bases, string unit) =>
            bases
                .Select(basis =>
                    figures
                        .Find(figure =>
                            figure.Kind == kind
                            && figure.Basis == basis
                            && figure.Fact.Unit == unit
                            && (kind != Kind.Shares || figure.Fact.Value > 0)
                        )
                        ?.Fact
                )
                .FirstOrDefault(fact => fact != null);
    }
}

/// <summary>
/// A figure that is not stored as filed: <paramref name="Corrected"/> is what is stored instead, or null where nothing
/// is. <paramref name="Ratio"/> is profit over earnings per share over the shares, which a count is judged by as filed
/// and earnings per share at <paramref name="SharesRead"/>: a US GAAP count as filed, an IFRS one after its own
/// correction.
/// </summary>
public sealed record FiledShareVerdict(
    FinancialFact Fact,
    FiledShareRule Rule,
    decimal? Corrected,
    FinancialFact Profit,
    FinancialFact Earnings,
    FinancialFact Shares,
    decimal? SharesRead,
    decimal? Ratio,
    FiledShareWitness Witness
)
{
    /// <summary>The value as filed.</summary>
    public decimal Filed { get; } = Fact.Value;
}

/// <summary>Another filing's count that agrees with its own profit and earnings per share.</summary>
public sealed record FiledShareWitness(
    FinancialFact Shares,
    FinancialFact Profit,
    FinancialFact Earnings
);
