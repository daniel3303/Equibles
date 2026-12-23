namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// An index row keyed by its reported accession. Fields from missing columns and
/// unparseable dates are null. Size is the byte count reported for the whole filing.
/// </summary>
public sealed record SecSubmissionFiling(
    string AccessionNumber,
    DateOnly? FilingDate,
    DateOnly? ReportDate,
    string Form,
    string PrimaryDocument,
    string Description,
    string Items,
    string FileNumber,
    long? SizeBytes
);
