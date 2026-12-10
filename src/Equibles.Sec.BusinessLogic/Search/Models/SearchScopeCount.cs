namespace Equibles.Sec.BusinessLogic.Search.Models;

/// <summary>
/// The documents a filtered text search covers for one filer: Matching inside the filters, the Unindexed share of
/// them whose text is not yet chunked for search, and Unfiltered for the filer with no filters at all.
/// </summary>
public sealed record SearchScopeCount(int Matching, int Unindexed, int Unfiltered);
