namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// One filer's 13F rollup presence in a quarter, read inside <c>IX_InstitutionalFiling_Quarter13F</c>:
/// <see cref="HasFiledEvidence"/> is true when the rollup records stored positions or a
/// source-verified zero-holdings restatement.
/// </summary>
public sealed class QuarterFilingEvidence
{
    public DateOnly ReportDate { get; init; }
    public Guid InstitutionalHolderId { get; init; }
    public bool HasFiledEvidence { get; init; }
}
