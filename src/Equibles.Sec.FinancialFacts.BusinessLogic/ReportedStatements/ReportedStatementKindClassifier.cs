using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;

/// <summary>
/// Classifies a statement into a <see cref="ReportedStatementKind"/> tab. The standard lines it
/// states decide first (<see cref="ReportedStatementContent"/>), then its FilingSummary role title,
/// then the standard root element it opens with. The root comes last because filers copy it from a
/// template: where it contradicts a title, the title is almost always right.
/// </summary>
public static partial class ReportedStatementKindClassifier
{
    /// <summary>
    /// Stamped on <c>ReportedFinancialStatement.KindVersion</c>. Bump it after a rule change: every
    /// stored statement below it is classified again from its stored title and payload.
    /// </summary>
    public const int CurrentVersion = 1;

    private static readonly Dictionary<string, ReportedStatementKind> RootElements = new(
        StringComparer.Ordinal
    )
    {
        ["StatementOfFinancialPositionAbstract"] = ReportedStatementKind.BalanceSheet,
        ["StatementOfStockholdersEquityAbstract"] = ReportedStatementKind.Equity,
        ["StatementOfPartnersCapitalAbstract"] = ReportedStatementKind.Equity,
        ["StatementOfChangesInEquityAbstract"] = ReportedStatementKind.Equity,
        ["IncomeStatementAbstract"] = ReportedStatementKind.Income,
        ["StatementOfIncomeAndComprehensiveIncomeAbstract"] =
            ReportedStatementKind.ComprehensiveIncome,
        ["StatementOfOtherComprehensiveIncomeAbstract"] = ReportedStatementKind.ComprehensiveIncome,
        ["StatementOfComprehensiveIncomeAbstract"] = ReportedStatementKind.ComprehensiveIncome,
        ["StatementOfCashFlowsAbstract"] = ReportedStatementKind.CashFlow,
    };

    // SEC lists some notes among the statements: a table of quarterly results or a pro forma states
    // a statement's lines without being the filer's statement.
    [GeneratedRegex(
        @"DETAIL|PRO[ -]?FORMA|QUARTERLY (CONSOLIDATED )?(FINANCIAL|RESULTS|INFORMATION)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex NoteTitle();

    [GeneratedRegex(
        @"SUPPLEMENT|GUARANTOR|SEGMENT|CONSOLIDATING|UNCONSOLIDATED|SUMMARIZED|\bVIES?\b|VARIABLE INTEREST|SCHEDULE I+\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex PartOfTheCompanyTitle();

    [GeneratedRegex(
        @"PARENT[ -]*(COMPANY|ONLY|CORP)|OF (THE )?(REGISTRANT|PARENT)|COMPANY[ -]ONLY",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ParentTitle();

    /// <summary>
    /// The kind a statement states, where <paramref name="named"/> is the kind its titles name
    /// (<see cref="ClassifyTitle"/>). A statement nothing here decides keeps that kind.
    /// </summary>
    public static ReportedStatementKind Classify(
        ReportedStatementKind named,
        string shortName,
        ReportedStatementPayload payload
    )
    {
        // A parenthetical companion carries no totals; only its root says what an unknown title is.
        if (IsParenthetical(shortName))
            return
                named == ReportedStatementKind.Other
                && RootKind(payload)
                    is { } companionOf
                        and (ReportedStatementKind.BalanceSheet or ReportedStatementKind.Equity)
                ? companionOf
                : named;
        if (NoteTitle().IsMatch(shortName ?? string.Empty))
            return named;
        if (ReportedStatementContent.Kind(payload, named) is { } proven)
            return proven;
        return
            named == ReportedStatementKind.Other
            && RootKind(payload) is { } root
            && ReportedStatementContent.StatesPartOf(root, payload)
            ? root
            : named;
    }

    /// <summary>
    /// True for a statement of part of the company, such as its parent alone, its guarantors or a
    /// variable interest entity, and for a supplement or note that repeats a statement's lines. A
    /// title that calls the parent's statement consolidated means the whole company.
    /// </summary>
    public static bool IsLimitedScope(string shortName)
    {
        var title = shortName ?? string.Empty;
        return NoteTitle().IsMatch(title)
            || PartOfTheCompanyTitle().IsMatch(title)
            || (
                ParentTitle().IsMatch(title)
                && !title
                    .Split([' ', '-', '(', ')', ','])
                    .Contains("CONSOLIDATED", StringComparer.OrdinalIgnoreCase)
            );
    }

    private static ReportedStatementKind? RootKind(ReportedStatementPayload payload) =>
        payload?.Rows.FirstOrDefault()
            is { IsAbstract: true, Concept: { } concept, Taxonomy: "us-gaap" or "ifrs-full" }
        && RootElements.TryGetValue(concept, out var kind)
            ? kind
            : null;

    /// <summary>
    /// The kind the FilingSummary titles name, the short and the long one together. A stored
    /// statement keeps only the short one, so this kind is stored beside it.
    /// </summary>
    public static ReportedStatementKind ClassifyTitle(string shortName, string longName)
    {
        var text = $"{shortName} {longName}".ToUpperInvariant();

        // Order matters: comprehensive income before plain income, and equity before income.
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
