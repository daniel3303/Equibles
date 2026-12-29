namespace Equibles.Sec.FinancialFacts.Mcp.Captures;

// Which report an earliest available value comes from. ReportPeriodEnd is the end of the period that report covers,
// null while Unconfirmed.
public sealed record SourceReport(SourceReportKind Kind, DateOnly? ReportPeriodEnd = null)
{
    public static readonly SourceReport Unconfirmed = new(SourceReportKind.Unconfirmed);
}
