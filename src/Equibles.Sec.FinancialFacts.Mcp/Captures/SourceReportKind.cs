namespace Equibles.Sec.FinancialFacts.Mcp.Captures;

// What the filing behind an earliest available value is to the period it states.
public enum SourceReportKind
{
    // The filing's own period is not on record, or does not settle it: an earlier report may state another figure.
    Unconfirmed,

    // The report on this very period.
    OwnPeriod,

    // An amendment of the report on this very period, so an earlier version of it was filed.
    OwnPeriodAmended,

    // A report on a later period, which repeats this one beside its own.
    LaterReport,
}
