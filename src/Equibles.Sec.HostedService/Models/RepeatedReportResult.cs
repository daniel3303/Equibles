namespace Equibles.Sec.HostedService.Models;

/// <summary>What one look at the copies of a report found.</summary>
/// <param name="Repeated">Documents another copy stands for.</param>
/// <param name="SentToRebuild">Documents whose text an earlier converter wrote, sent to be written again.</param>
/// <param name="LeftApart">Copies with the line count of another copy and a text of their own.</param>
public record RepeatedReportResult(int Repeated, int SentToRebuild, IReadOnlyList<Guid> LeftApart);
