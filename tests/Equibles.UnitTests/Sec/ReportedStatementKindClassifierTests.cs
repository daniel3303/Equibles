using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementKindClassifierTests
{
    // A statement without lines is classified by SEC's own role title. Order matters: comprehensive
    // income must not be swallowed by the plain-income arm, nor an equity statement by income.
    [Theory]
    [InlineData("CONSOLIDATED STATEMENTS OF OPERATIONS", ReportedStatementKind.Income)]
    [InlineData("CONSOLIDATED STATEMENTS OF INCOME", ReportedStatementKind.Income)]
    [InlineData(
        "CONSOLIDATED STATEMENTS OF COMPREHENSIVE INCOME",
        ReportedStatementKind.ComprehensiveIncome
    )]
    [InlineData("CONSOLIDATED BALANCE SHEETS", ReportedStatementKind.BalanceSheet)]
    [InlineData(
        "CONSOLIDATED STATEMENTS OF FINANCIAL POSITION",
        ReportedStatementKind.BalanceSheet
    )]
    [InlineData("CONSOLIDATED STATEMENTS OF CASH FLOWS", ReportedStatementKind.CashFlow)]
    [InlineData("CONSOLIDATED STATEMENTS OF SHAREHOLDERS' EQUITY", ReportedStatementKind.Equity)]
    [InlineData("CONSOLIDATED STATEMENTS OF STOCKHOLDERS' EQUITY", ReportedStatementKind.Equity)]
    [InlineData("CONSOLIDATED STATEMENTS OF OPERATING RESULTS", ReportedStatementKind.Income)]
    [InlineData(
        "UNAUDITED INTERIM CONDENSED CONSOLIDATED STATEMENTS OF OPERATING RESULTS",
        ReportedStatementKind.Income
    )]
    [InlineData("Regulatory Capital Schedule", ReportedStatementKind.Other)]
    public void Classify_FromRoleTitle_PicksTheRightKind(
        string shortName,
        ReportedStatementKind expected
    )
    {
        ReportedStatementKindClassifier.Classify(shortName, null).Should().Be(expected);
    }

    [Theory]
    [InlineData("CONSOLIDATED BALANCE SHEETS (Parenthetical)", true)]
    [InlineData("CONSOLIDATED BALANCE SHEETS", false)]
    public void IsParenthetical_DetectsParentheticalCompanions(string shortName, bool expected)
    {
        ReportedStatementKindClassifier.IsParenthetical(shortName).Should().Be(expected);
    }

    [Theory]
    [InlineData(
        "CONSOLIDATED STATEMENTS OF CONDITION",
        "Assets Liabilities StockholdersEquity LiabilitiesAndStockholdersEquity",
        ReportedStatementKind.BalanceSheet
    )]
    [InlineData(
        "Consolidated assets and capitalization",
        "ifrs-full:Assets ifrs-full:Liabilities ifrs-full:EquityAndLiabilities",
        ReportedStatementKind.BalanceSheet
    )]
    [InlineData(
        "Statements of Net Assets",
        "Assets Liabilities AssetsNet",
        ReportedStatementKind.BalanceSheet
    )]
    [InlineData(
        "Statements of Cash Receipts and Payments",
        "NetCashProvidedByUsedInOperatingActivities CashAndCashEquivalentsPeriodIncreaseDecrease",
        ReportedStatementKind.CashFlow
    )]
    [InlineData(
        "Statements of Capital",
        "#IncreaseDecreaseInPartnersCapitalRollForward PartnersCapital NetIncomeLoss PartnersCapital",
        ReportedStatementKind.Equity
    )]
    [InlineData(
        "Statements of Consolidated Results",
        "Revenues CostOfRevenue NetIncomeLoss EarningsPerShareBasic",
        ReportedStatementKind.Income
    )]
    [InlineData(
        "Statements of Consolidated Results",
        "Revenues NetIncomeLoss EarningsPerShareBasic ComprehensiveIncomeNetOfTax",
        ReportedStatementKind.ComprehensiveIncome
    )]
    public void Classify_UnderATitleThatNamesNoKind_ReadsTheKindFromItsLines(
        string title,
        string lines,
        ReportedStatementKind expected
    )
    {
        ReportedStatementKindClassifier.Classify(title, Statement(lines)).Should().Be(expected);
    }

    [Theory]
    [InlineData(
        "Statements of Income and Shareholders' Equity",
        "Revenues NetIncomeLoss EarningsPerShareBasic StockholdersEquity",
        ReportedStatementKind.Income
    )]
    [InlineData(
        "Statements of Equity and Accumulated Other Comprehensive Income",
        "StockholdersEquity NetIncomeLoss DividendsCommonStockCash StockholdersEquity",
        ReportedStatementKind.Equity
    )]
    [InlineData(
        "Condensed Statements of Operations",
        "Assets Liabilities StockholdersEquity",
        ReportedStatementKind.BalanceSheet
    )]
    public void Classify_WhenTheLinesAndTheTitleDisagree_FollowsTheLines(
        string title,
        string lines,
        ReportedStatementKind expected
    )
    {
        ReportedStatementKindClassifier.Classify(title, Statement(lines)).Should().Be(expected);
    }

    // Filers copy a template's root element, name lines of their own, break totals down by section
    // and put a second statement under the first one's title; SEC lists notes among the
    // statements. None of these may overrule a title or decide without one.
    [Theory]
    [InlineData(
        "Statements of Operations",
        "#StatementOfFinancialPositionAbstract Revenues NetIncomeLoss",
        ReportedStatementKind.Income
    )]
    [InlineData(
        "Reconciliation of Cash",
        "#StatementOfFinancialPositionAbstract CashAndCashEquivalentsAtCarryingValue",
        ReportedStatementKind.Other
    )]
    [InlineData(
        "Schedule of Investments",
        "InvestmentOwnedAtFairValue AssetsNet InvestmentOwnedAtFairValue AssetsNet",
        ReportedStatementKind.Other
    )]
    [InlineData(
        "Statements of Operations",
        "Revenues NetIncomeLoss Assets Liabilities StockholdersEquity",
        ReportedStatementKind.Income
    )]
    [InlineData(
        "Selected Quarterly Financial Data",
        "Revenues CostOfRevenue NetIncomeLoss EarningsPerShareBasic",
        ReportedStatementKind.Other
    )]
    [InlineData(
        "Statement Information (Details)",
        "Assets Liabilities StockholdersEquity",
        ReportedStatementKind.Other
    )]
    [InlineData(
        "Statements of Condition",
        "own:Assets own:Liabilities own:LiabilitiesAndStockholdersEquity",
        ReportedStatementKind.Other
    )]
    [InlineData(
        "Statements of Segments",
        "Assets@ Liabilities@ LiabilitiesAndStockholdersEquity@",
        ReportedStatementKind.Other
    )]
    public void Classify_WhenTheLinesProveNoKind_FollowsTheTitle(
        string title,
        string lines,
        ReportedStatementKind expected
    )
    {
        ReportedStatementKindClassifier.Classify(title, Statement(lines)).Should().Be(expected);
    }

    [Theory]
    [InlineData("Statements of Condition (Parenthetical)", ReportedStatementKind.BalanceSheet)]
    [InlineData("Statements of Operations (Parenthetical)", ReportedStatementKind.Income)]
    public void Classify_AParentheticalUnderAnUnknownTitle_FollowsItsRootElement(
        string title,
        ReportedStatementKind expected
    )
    {
        var statement = Statement(
            "#StatementOfFinancialPositionAbstract CommonStockSharesAuthorized"
        );

        ReportedStatementKindClassifier.Classify(title, statement).Should().Be(expected);
    }

    // One row per word, us-gaap unless it names another taxonomy: "#" marks a heading and a
    // trailing "@" a row broken down by a section.
    private static ReportedStatementPayload Statement(string lines) =>
        new()
        {
            Columns = [new ReportedStatementColumn { IsInstant = false }],
            Rows = lines
                .Split(' ')
                .Select(line =>
                {
                    var name = line.Trim('#', '@').Split(':');
                    return new ReportedStatementRow
                    {
                        Taxonomy = name.Length > 1 ? name[0] : "us-gaap",
                        Concept = name[^1],
                        IsAbstract = line.StartsWith('#'),
                        PresentationContext = line.EndsWith('@') ? "Segment" : null,
                    };
                })
                .ToList(),
        };
}
