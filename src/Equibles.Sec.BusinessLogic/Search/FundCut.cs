using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>Passages of a search about one fund, cut to that fund.</summary>
/// <param name="Kept">The passages with only the fund's own text, in the order they were found.</param>
/// <param name="Dropped">The ids of those left out: they matched in another fund's part alone, or were not read.</param>
/// <param name="Unread">Whether one was left out because its document's text was not read, so it may match.</param>
public sealed record FundCut(List<Chunk> Kept, List<Guid> Dropped, bool Unread);
