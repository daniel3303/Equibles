using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;

/// <summary>
/// Tells a statement's kind from the standard lines it states. A balance sheet and a cash flow
/// statement are proven by the totals they close on, an income statement by a profit per share
/// under its revenue or costs, and an equity statement by the balance it rolls forward. Lines the
/// filer names itself prove nothing.
/// </summary>
internal static class ReportedStatementContent
{
    private static readonly HashSet<string> BalancingTotals = new(StringComparer.Ordinal)
    {
        "LiabilitiesAndStockholdersEquity",
        "EquityAndLiabilities",
    };

    private static readonly HashSet<string> BalanceSheetParts = new(StringComparer.Ordinal)
    {
        "Assets",
        "AssetsCurrent",
        "CurrentAssets",
        "Liabilities",
        "LiabilitiesCurrent",
        "CurrentLiabilities",
    };

    private static readonly HashSet<string> EquityBalances = new(StringComparer.Ordinal)
    {
        "StockholdersEquity",
        "StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest",
        "PartnersCapital",
        "PartnersCapitalIncludingPortionAttributableToNoncontrollingInterest",
        "MembersEquity",
        "LimitedLiabilityCompanyLLCMembersEquity",
        "AssetsNet",
        "Equity",
    };

    private static readonly HashSet<string> CashChanges = new(StringComparer.Ordinal)
    {
        "CashAndCashEquivalentsPeriodIncreaseDecrease",
        "CashAndCashEquivalentsPeriodIncreaseDecreaseExcludingExchangeRateEffect",
        "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalentsPeriodIncreaseDecreaseIncludingExchangeRateEffect",
        "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalentsPeriodIncreaseDecreaseExcludingExchangeRateEffect",
        "CashPeriodIncreaseDecrease",
        "CashPeriodIncreaseDecreaseExcludingExchangeRateEffect",
        "IncreaseDecreaseInCashAndCashEquivalents",
        "IncreaseDecreaseInCashAndCashEquivalentsBeforeEffectOfExchangeRateChanges",
    };

    private static readonly string[] CashFlowSubtotals =
    [
        "NetCashProvidedByUsedInOperatingActivities",
        "NetCashProvidedByUsedInInvestingActivities",
        "NetCashProvidedByUsedInFinancingActivities",
        "CashFlowsFromUsedInOperatingActivities",
        "CashFlowsFromUsedInInvestingActivities",
        "CashFlowsFromUsedInFinancingActivities",
    ];

    private static readonly HashSet<string> Profits = new(StringComparer.Ordinal)
    {
        "NetIncomeLoss",
        "ProfitLoss",
        "NetIncomeLossAvailableToCommonStockholdersBasic",
        "NetIncomeLossIncludingPortionAttributableToNonredeemableNoncontrollingInterest",
    };

    private static readonly HashSet<string> ProfitsPerShare = new(StringComparer.Ordinal)
    {
        "EarningsPerShareBasic",
        "EarningsPerShareDiluted",
        "EarningsPerShareBasicAndDiluted",
        "BasicEarningsLossPerShare",
        "DilutedEarningsLossPerShare",
        "BasicAndDilutedEarningsLossPerShare",
    };

    private static readonly string[] RevenueAndCosts =
    [
        "Revenue",
        "SalesRevenue",
        "CostOf",
        "CostsAndExpenses",
        "OperatingExpenses",
        "OperatingIncomeLoss",
        "GeneralAndAdministrativeExpense",
        "SellingGeneralAndAdministrativeExpense",
        "InterestExpense",
        "IncomeTaxExpenseBenefit",
        "IncomeLossFromContinuingOperationsBeforeIncomeTaxes",
        "ProfitLossBeforeTax",
    ];

    private static readonly string[] ComprehensiveTotals =
    [
        "ComprehensiveIncome",
        "OtherComprehensiveIncome",
    ];

    // What owners put in or take out: the lines beside the profit in an equity statement.
    private static readonly string[] OwnerFlows =
    [
        "StockIssued",
        "StockRepurchased",
        "StockRedeemed",
        "StockGranted",
        "TreasuryStock",
        "PartnersCapitalAccount",
        "Contribution",
        "Distribution",
        "Dividend",
        "AdjustmentsToAdditionalPaidInCapital",
        "AdjustmentToAdditionalPaidInCapital",
        "IssueOfEquity",
        "IncreaseDecreaseThrough",
        "TemporaryEquityAccretion",
        "NoncontrollingInterestIncrease",
        "NoncontrollingInterestDecrease",
    ];

    private static readonly HashSet<string> EquityRollForwards = new(StringComparer.Ordinal)
    {
        "IncreaseDecreaseInStockholdersEquityRollForward",
        "IncreaseDecreaseInPartnersCapitalRollForward",
        "IncreaseDecreaseInTemporaryEquityRollForward",
    };

    private static readonly HashSet<string> EquityChanges = new(StringComparer.Ordinal)
    {
        "StockholdersEquityPeriodIncreaseDecrease",
        "PartnersCapitalPeriodIncreaseDecrease",
        "ChangesInEquity",
    };

    /// <summary>
    /// The kind the statement's lines prove, or null when they prove none. Whether an income
    /// statement that also states comprehensive income is filed as one or the other follows
    /// <paramref name="named"/>, the kind its title gives it.
    /// </summary>
    public static ReportedStatementKind? Kind(
        ReportedStatementPayload payload,
        ReportedStatementKind named
    )
    {
        if (payload == null)
            return null;
        var standard = payload
            .Rows.Where(row => row.Concept != null && row.Taxonomy is "us-gaap" or "ifrs-full")
            .ToList();
        var stated = standard.Where(row => !row.IsAbstract).ToList();
        var lines = stated.Select(row => row.Concept).ToHashSet(StringComparer.Ordinal);
        // A section or a consolidated entity can state its own assets or cash; only the unqualified
        // rows close the statement.
        var own = stated
            .Where(row => row.PresentationContext == null)
            .Select(row => row.Concept)
            .ToHashSet(StringComparer.Ordinal);

        var balances =
            own.Contains("Assets")
            && (
                own.Overlaps(BalancingTotals)
                || (own.Contains("Liabilities") && own.Overlaps(EquityBalances))
            );
        var movesCash =
            own.Overlaps(CashChanges) && own.Any(line => StartsWithAny(line, CashFlowSubtotals));
        ReportedStatementKind? proven = null;
        if (balances != movesCash)
        {
            proven = balances ? ReportedStatementKind.BalanceSheet : ReportedStatementKind.CashFlow;
        }
        else if (
            !lines.Contains("Assets") && !lines.Any(line => StartsWithAny(line, CashFlowSubtotals))
        )
        {
            var profit = lines.Overlaps(Profits);
            var revenueOrCosts = lines.Any(line => StartsWithAny(line, RevenueAndCosts));
            if (profit && revenueOrCosts && lines.Overlaps(ProfitsPerShare))
                proven = IncomeKind(lines, named);
            else if (RollsEquityForward(payload, standard, stated, profit, revenueOrCosts))
                proven = ReportedStatementKind.Equity;
        }
        return StatesPartOf(named, lines) ? null : proven;
    }

    /// <summary>Whether the statement holds a standard line of the given kind.</summary>
    public static bool StatesPartOf(ReportedStatementKind kind, ReportedStatementPayload payload)
    {
        var lines = payload
            .Rows.Where(row =>
                row is { IsAbstract: false, Concept: not null, Taxonomy: "us-gaap" or "ifrs-full" }
            )
            .Select(row => row.Concept)
            .ToHashSet(StringComparer.Ordinal);
        return kind == ReportedStatementKind.Equity
            ? lines.Overlaps(EquityBalances) || lines.Overlaps(EquityChanges)
            : StatesPartOf(kind, lines);
    }

    // Some filers put several statements under one title. The one the title names comes first, so
    // its own lines keep the title standing. An equity statement states no line only it may state.
    private static bool StatesPartOf(ReportedStatementKind named, HashSet<string> lines) =>
        named switch
        {
            ReportedStatementKind.Income => lines.Any(line =>
                StartsWithAny(line, RevenueAndCosts) || line.StartsWith("ComprehensiveIncome")
            ),
            ReportedStatementKind.ComprehensiveIncome => lines.Any(line =>
                line.StartsWith("ComprehensiveIncome")
            ),
            ReportedStatementKind.BalanceSheet => lines.Overlaps(BalanceSheetParts)
                || lines.Overlaps(BalancingTotals),
            ReportedStatementKind.CashFlow => lines.Any(line =>
                StartsWithAny(line, CashFlowSubtotals)
            ),
            _ => false,
        };

    private static ReportedStatementKind IncomeKind(
        HashSet<string> lines,
        ReportedStatementKind named
    )
    {
        if (named is ReportedStatementKind.Income or ReportedStatementKind.ComprehensiveIncome)
            return named;
        return lines.Any(line => StartsWithAny(line, ComprehensiveTotals))
            ? ReportedStatementKind.ComprehensiveIncome
            : ReportedStatementKind.Income;
    }

    private static bool RollsEquityForward(
        ReportedStatementPayload payload,
        List<ReportedStatementRow> standard,
        List<ReportedStatementRow> stated,
        bool profit,
        bool revenueOrCosts
    )
    {
        if (standard.Any(row => row.IsAbstract && EquityRollForwards.Contains(row.Concept)))
            return true;
        if (stated.Any(row => EquityChanges.Contains(row.Concept)) && profit)
            return true;
        // A statement of a moment repeats an equity balance without moving it.
        if (payload.Columns.Count > 0 && payload.Columns.All(column => column.IsInstant))
            return false;
        var balances = stated.Count(row => EquityBalances.Contains(row.Concept));
        var ownerFlow = stated.Any(row => OwnerFlows.Any(flow => row.Concept.Contains(flow)));
        // A fund's schedule of investments repeats its net assets too, without anything moving them.
        if (balances > 1 && !revenueOrCosts && (profit || ownerFlow))
            return true;
        // An equity statement's columns are the parts of equity, which leaves it no period column.
        return profit && ownerFlow && (payload.Columns.Count == 0 || balances > 0);
    }

    private static bool StartsWithAny(string line, string[] starts) =>
        starts.Any(start => line.StartsWith(start, StringComparison.Ordinal));
}
