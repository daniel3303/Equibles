using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One stored statement of an annual report, as <see cref="LaterReportRevenue"/> reads it. One filing can
/// cover several registrants, and a statement speaks only for its own.
/// </summary>
public sealed record PresentedIncomeStatement(
    Guid EquityIssuerId,
    string AccessionNumber,
    ReportedStatementKind Kind,
    int Position,
    ReportedStatementPayload Payload
);
