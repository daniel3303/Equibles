using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>What copies of one European report have in common: its company, form and period.</summary>
public record ReportKey(Guid EquityIssuerId, DocumentType DocumentType, DateOnly ReportingForDate)
{
    /// <summary>Null for a document whose copies are never matched: another form, or no stated period.</summary>
    public static ReportKey Of(
        Guid equityIssuerId,
        DocumentType documentType,
        DateOnly reportingForDate
    ) =>
        documentType?.IsEsef() == true && reportingForDate != DateOnly.MinValue
            ? new ReportKey(equityIssuerId, documentType, reportingForDate)
            : null;
}
