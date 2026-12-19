namespace Equibles.Sec.HostedService.Models;

public sealed record SecArchiveReplayResult(
    int Examined,
    int Sent,
    int Failed,
    string LastExaminedAccession
);
