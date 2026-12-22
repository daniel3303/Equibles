using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;

/// <summary>
/// Classifies a statement into a <see cref="ReportedStatementKind"/> tab. What the statement states
/// decides first (<see cref="ReportedStatementContent"/>); its FilingSummary role title decides
/// where the lines prove no kind, since a filer words a title as it likes.
/// </summary>
public static class ReportedStatementKindClassifier
{
    /// <summary>
    /// Stamped on <c>ReportedFinancialStatement.KindVersion</c>. Bump it after a rule change: every
    /// stored statement below it is classified again from its stored title and payload.
    /// </summary>
    public const int CurrentVersion = 1;

    // Filers copy a template's root element onto other statements, so it never overrules a title, and
    // the income and cash flow roots, found on every sort of companion, are not read at all.
    private static readonly Dictionary<string, ReportedStatementKind> RootElements = new(
        StringComparer.Ordinal
    )
    {
        ["StatementOfFinancialPositionAbstract"] = ReportedStatementKind.BalanceSheet,
        ["StatementOfStockholdersEquityAbstract"] = ReportedStatementKind.Equity,
        ["StatementOfPartnersCapitalAbstract"] = ReportedStatementKind.Equity,
        ["StatementOfChangesInEquityAbstract"] = ReportedStatementKind.Equity,
    };

    private static readonly string[] StatementWords =
    [
        "STATEMENT",
        "SHEET",
        "CASHFLOW",
        "EQUITY",
        "CAPITAL",
        "DEFICIT",
    ];

    public static ReportedStatementKind Classify(string shortName, ReportedStatementPayload payload)
    {
        var named = ClassifyTitle(shortName);
        if (!IsParenthetical(shortName))
        {
            return PresentsAStatement(shortName, named)
                ? ReportedStatementContent.Kind(payload, named) ?? named
                : named;
        }
        // A parenthetical companion carries no totals; only its root says what an unknown title is.
        return named == ReportedStatementKind.Other ? RootKind(payload) : named;
    }

    // SEC lists some notes among the statements, and a table of quarterly results or a pro forma
    // states the same lines as the statement itself.
    private static bool PresentsAStatement(string shortName, ReportedStatementKind named)
    {
        var text = (shortName ?? string.Empty).ToUpperInvariant();
        return !text.Contains("DETAIL")
            && (named != ReportedStatementKind.Other || StatementWords.Any(text.Contains));
    }

    private static ReportedStatementKind RootKind(ReportedStatementPayload payload)
    {
        var root = payload?.Rows.FirstOrDefault();
        return root is { IsAbstract: true, Concept: not null, Taxonomy: "us-gaap" or "ifrs-full" }
            ? RootElements.GetValueOrDefault(root.Concept, ReportedStatementKind.Other)
            : ReportedStatementKind.Other;
    }

    // Order matters: comprehensive income before plain income, and equity before income.
    private static ReportedStatementKind ClassifyTitle(string shortName)
    {
        var text = (shortName ?? string.Empty).ToUpperInvariant();

        if (text.Contains("COMPREHENSIVE INCOME") || text.Contains("COMPREHENSIVE LOSS"))
        {
            return ReportedStatementKind.ComprehensiveIncome;
        }
        if (text.Contains("CASH FLOW"))
        {
            return ReportedStatementKind.CashFlow;
        }
        if (
            text.Contains("STOCKHOLDERS")
            || text.Contains("SHAREHOLDERS")
            || text.Contains("CHANGES IN EQUITY")
            || text.Contains("STATEMENT OF EQUITY")
            || text.Contains("STATEMENTS OF EQUITY")
        )
        {
            return ReportedStatementKind.Equity;
        }
        if (
            text.Contains("BALANCE SHEET")
            || text.Contains("FINANCIAL POSITION")
            || text.Contains("FINANCIAL CONDITION")
        )
        {
            return ReportedStatementKind.BalanceSheet;
        }
        // "Statements of Operating Results" is Brookfield Infrastructure's and Brookfield Business's income statement.
        if (
            text.Contains("OPERATIONS")
            || text.Contains("OPERATING RESULTS")
            || text.Contains("INCOME")
            || text.Contains("EARNINGS")
            || text.Contains("LOSS")
        )
        {
            return ReportedStatementKind.Income;
        }
        return ReportedStatementKind.Other;
    }

    /// <summary>A parenthetical companion statement (per-share / shares-authorized detail), from the role title.</summary>
    public static bool IsParenthetical(string shortName) =>
        (shortName ?? string.Empty).Contains("Parenthetical", StringComparison.OrdinalIgnoreCase);
}
