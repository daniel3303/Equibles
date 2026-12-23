using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One stored statement of an annual report, as <see cref="LaterReportRevenue"/> reads it.</summary>
public sealed record PresentedIncomeStatement(
    string AccessionNumber,
    ReportedStatementKind Kind,
    int Position,
    ReportedStatementPayload Payload
);
