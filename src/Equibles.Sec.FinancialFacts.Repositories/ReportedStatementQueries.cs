using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public static class ReportedStatementQueries
{
    /// <summary>
    /// The statements that speak for the whole company: one of limited scope gives way to a
    /// statement of its kind and date in any filing of <paramref name="statements"/>, and stays
    /// where it is the only one. Every reader that means the company's own statement starts here.
    /// </summary>
    public static IQueryable<ReportedFinancialStatement> OfTheCompany(
        this IQueryable<ReportedFinancialStatement> statements
    ) =>
        statements.Where(statement =>
            !statement.IsLimitedScope
            || !statements.Any(whole =>
                whole.EquityIssuerId == statement.EquityIssuerId
                && whole.PrimaryPeriodEnd == statement.PrimaryPeriodEnd
                && !whole.IsLimitedScope
                && !whole.IsParenthetical
                && (
                    whole.Kind == statement.Kind
                    // A filer states its profit in one statement or in two.
                    || (
                        (
                            whole.Kind == ReportedStatementKind.Income
                            || whole.Kind == ReportedStatementKind.ComprehensiveIncome
                        )
                        && (
                            statement.Kind == ReportedStatementKind.Income
                            || statement.Kind == ReportedStatementKind.ComprehensiveIncome
                        )
                    )
                )
            )
        );
}
