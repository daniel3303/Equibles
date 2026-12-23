namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// One pass over stored notices an earlier reader left incomplete: how many it read, whether more
/// remain (<paramref name="MoreQueued"/>) and whether EDGAR stopped it (<paramref name="Stopped"/>).
/// </summary>
public sealed record StoredNoticeCompletion(int Read, bool MoreQueued, bool Stopped)
{
    public static readonly StoredNoticeCompletion None = new(0, false, false);
}
