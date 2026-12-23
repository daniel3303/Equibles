using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Models;

public sealed record SecArchiveStorageResult(
    SecArchiveRunResult Enumeration,
    SecArchiveStorageVerification Storage
);
