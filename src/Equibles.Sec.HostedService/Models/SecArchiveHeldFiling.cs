namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// A filing whose content is held: whether its text is chunked, and whether its stored item codes
/// meet the selection they were checked against.
/// </summary>
internal sealed record SecArchiveHeldFiling(bool IsChunked, bool ItemsAgree);
