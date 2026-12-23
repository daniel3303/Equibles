namespace Equibles.Integrations.Sec.Models;

/// <param name="Total">The exact number of hits SEC states for the whole query.</param>
/// <param name="Hits">This page's hits in SEC's order.</param>
public sealed record SecFullTextSearchPage(int Total, IReadOnlyList<SecFullTextSearchHit> Hits);
