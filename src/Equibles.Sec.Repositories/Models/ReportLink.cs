namespace Equibles.Sec.Repositories.Models;

/// <summary>A mark and the current identities of both ends, including documents that left the report.</summary>
public sealed record ReportLink(
    Guid DocumentId,
    Guid StandingDocumentId,
    int ContentVersion,
    ReportKey Copy,
    ReportKey Standing,
    bool StandingMarked
)
{
    public bool Valid =>
        DocumentId != StandingDocumentId
        && Copy?.Eligible == true
        && Copy == Standing
        && !StandingMarked;
}
