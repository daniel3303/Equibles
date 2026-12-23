namespace Equibles.Sec.HostedService.Models;

public sealed record SecArchiveStorageVerification(
    IReadOnlyList<string> StoredAccessions,
    IReadOnlyList<string> MissingAccessions
);
