using Equibles.Sec.Repositories.Models;

namespace Equibles.Sec.HostedService.Models;

/// <summary>Both identities are required, including the actual form and period of an ineligible end.</summary>
public sealed record ReportMove(Guid DocumentId, ReportKey Before, ReportKey After);
