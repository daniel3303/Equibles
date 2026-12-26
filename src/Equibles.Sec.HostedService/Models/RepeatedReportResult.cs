using Equibles.Sec.Repositories.Models;

namespace Equibles.Sec.HostedService.Models;

/// <summary>Only the daily comparison returns candidates for retained-source replay after commit.</summary>
public record RepeatedReportResult(int Repeated, int LeftApart, IReadOnlyList<ReportCopy> Rebuilds);
