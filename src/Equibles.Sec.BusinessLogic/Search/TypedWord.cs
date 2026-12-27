namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// One word of a query as it was typed, and the index's words in it: "10-K" is typed as one and
/// indexed as two, which a passage must then hold in a row.
/// </summary>
internal sealed record TypedWord(string Text, IReadOnlyList<string> Words);
