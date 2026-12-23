namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>One lower-cased word and where it stands in the text it was read from.</summary>
internal readonly record struct SearchWord(string Text, int Start, int End);
