using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Whether a report itself proves that a class counted on its cover page is not common stock. Filers list
/// every registered security there, so preferred stock, notes and warrants stand beside the common classes.
/// The proof is what the report's own figures say about the class, never the wording of its member, and a
/// class the report proves nothing about stays a common one.
/// </summary>
internal static class NonCommonShareClass
{
    internal const FactTaxonomy EvidenceTaxonomy = FactTaxonomy.UsGaap;

    // Common stock by the taxonomy's own definition.
    private static readonly string[] CommonMembers =
    [
        ShareClassTotal.CommonStockMember,
        "us-gaap:CommonClassAMember",
        "us-gaap:CommonClassBMember",
        "us-gaap:CommonClassCMember",
        "us-gaap:NonvotingCommonStockMember",
    ];

    private static readonly string[] CommonCounts =
    [
        "CommonStockSharesOutstanding",
        "CommonStockSharesIssued",
        "CommonUnitOutstanding",
        "CommonUnitIssued",
    ];

    // A charter authorizes shares of a stock. Warrants and rights stand among the classes too, but never have such a count.
    internal static readonly string[] AuthorizedCounts =
    [
        "CommonStockSharesAuthorized",
        "CommonUnitAuthorized",
    ];

    private static readonly string[] CommonConcepts =
    [
        .. CommonCounts,
        .. AuthorizedCounts,
        "CommonStockValue",
        "CommonStockParOrStatedValuePerShare",
        "CommonStockNoParValue",
        "LimitedPartnersCapitalAccountUnitsOutstanding",
        "LimitedPartnersCapitalAccountUnitsIssued",
    ];

    private static readonly string[] PreferredCounts =
    [
        "PreferredStockSharesOutstanding",
        "PreferredStockSharesIssued",
        "PreferredUnitsOutstanding",
        "PreferredUnitsIssued",
    ];

    private static readonly string[] PreferredTerms =
    [
        "PreferredStockValue",
        "PreferredStockParOrStatedValuePerShare",
        "PreferredStockDividendRatePercentage",
        "PreferredStockDividendRatePerDollarAmount",
        "PreferredStockLiquidationPreference",
        "PreferredStockLiquidationPreferenceValue",
        "PreferredStockRedemptionPricePerShare",
    ];

    private static readonly string[] TemporaryEquityCounts =
    [
        "TemporaryEquitySharesOutstanding",
        "TemporaryEquitySharesIssued",
    ];

    private static readonly string[] DebtConcepts =
    [
        "DebtInstrumentCarryingAmount",
        "DebtInstrumentFaceAmount",
        "DebtInstrumentInterestRateStatedPercentage",
        "LongTermDebt",
        "SeniorNotes",
    ];

    private static readonly string[] DebtAxes =
    [
        "us-gaap:DebtInstrumentAxis",
        "us-gaap:LongtermDebtTypeAxis",
    ];

    private const string WarrantCount = "ClassOfWarrantOrRightOutstanding";

    // The concepts whose figure is a count that may equal the cover page's.
    internal static readonly string[] CountConcepts =
    [
        .. CommonCounts,
        .. PreferredCounts,
        .. TemporaryEquityCounts,
    ];

    internal static readonly string[] EvidenceConcepts =
    [
        .. CommonConcepts,
        .. PreferredCounts,
        .. PreferredTerms,
        .. TemporaryEquityCounts,
        .. DebtConcepts,
        WarrantCount,
    ];

    /// <summary>Whether the member needs its report's figures at all to be told from a common class.</summary>
    public static bool IsInDoubt(string member) =>
        !CommonMembers.Contains(member, StringComparer.Ordinal)
        && !ShareClassTotal.ExcludedMembers.Contains(member, StringComparer.Ordinal);

    /// <param name="member">The class on the cover page's class-of-stock axis.</param>
    /// <param name="count">What the cover page counts of it.</param>
    /// <param name="report">The same report's figures on <see cref="EvidenceConcepts"/>.</param>
    public static bool IsProven(
        string member,
        decimal count,
        IReadOnlyCollection<ReportFigure> report
    )
    {
        if (!IsInDoubt(member) || StatesAsCommon(member, report))
            return false;
        var onMember = report.Where(figure => figure.Names(member)).ToList();
        if (
            onMember.Exists(figure =>
                PreferredTerms.Contains(figure.Tag)
                || (DebtConcepts.Contains(figure.Tag) && figure.Names(member, DebtAxes))
                // On the class axis a warrant count is cut by the class the warrant buys.
                || (
                    figure.Tag == WarrantCount
                    && figure.Value > 0
                    && !figure.Names(member, SharesOutstandingProvider.ClassOfStockAxes)
                )
            )
        )
            return true;

        // A sheet often states the class without its member, or under another one, so its count is
        // recognised by the number. One a common class carries too tells nothing.
        var sameNumber = report.Where(figure => States(figure.Value, count)).ToList();
        return !sameNumber.Exists(figure =>
                CommonCounts.Contains(figure.Tag) && figure.Value == count
            )
            && sameNumber.Exists(figure =>
                PreferredCounts.Contains(figure.Tag)
                || (
                    TemporaryEquityCounts.Contains(figure.Tag)
                    // Redeemable common stock is temporary equity as well, stated for its own class.
                    && !figure.Pairs.Any(pair =>
                        pair.Member != member
                        && SharesOutstandingProvider.ClassOfStockAxes.Contains(pair.Axis)
                    )
                )
            );
    }

    /// <summary>Whether the report states a figure for the class that only common stock has.</summary>
    public static bool StatesAsCommon(string member, IEnumerable<ReportFigure> report) =>
        report.Any(figure => CommonConcepts.Contains(figure.Tag) && figure.Names(member));

    /// <summary>
    /// Whether the report itself proves the class to be common stock, which adding it to a count needs. A class can be
    /// proven neither way.
    /// </summary>
    public static bool IsProvenCommon(string member, IEnumerable<ReportFigure> report) =>
        CommonMembers.Contains(member, StringComparer.Ordinal)
        || report.Any(figure =>
            AuthorizedCounts.Contains(figure.Tag) && figure.Value > 0 && figure.Names(member)
        );

    /// <summary>The figures that state <paramref name="count"/>: itself, or its thousands from half a million on.</summary>
    internal static IEnumerable<decimal> StatedAs(decimal count)
    {
        yield return count;
        if (count < SmallestCountInThousands)
            yield break;
        yield return Math.Floor(count / 1_000) * 1_000;
        yield return Math.Ceiling(count / 1_000) * 1_000;
    }

    // Below this, rounding to thousands could move a count by more than a tenth of a percent.
    private const decimal SmallestCountInThousands = 500_000;

    private static bool States(decimal figure, decimal count) =>
        count > 0 && StatedAs(count).Contains(figure) && Math.Abs(figure - count) <= 500;
}

/// <summary>One figure of a report, with the (axis, member) pairs that qualify it.</summary>
internal sealed record ReportFigure(
    string Tag,
    decimal Value,
    IReadOnlyList<(string Axis, string Member)> Pairs
)
{
    public string Unit { get; init; }
    public DateOnly PeriodStart { get; init; }
    public DateOnly PeriodEnd { get; init; }

    public bool Names(string member) => Pairs.Any(pair => pair.Member == member);

    public bool Names(string member, string[] axes) =>
        Pairs.Any(pair => pair.Member == member && axes.Contains(pair.Axis));
}
