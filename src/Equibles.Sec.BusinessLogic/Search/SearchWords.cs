using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The words of a query and of a passage as the keyword index sees them: lower-cased runs of
/// letters and digits. Used to say which query words a passage holds, never to classify data.
/// </summary>
internal static class SearchWords
{
    private static readonly Regex WordPattern = new(
        @"[\p{L}\p{M}\p{N}]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    public static List<SearchWord> In(string text) =>
        WordPattern
            .Matches(text ?? string.Empty)
            .Select(match => new SearchWord(
                match.Value.ToLowerInvariant(),
                match.Index,
                match.Index + match.Length
            ))
            .ToList();

    // A query of nothing but stop words still means those words.
    public static HashSet<string> Telling(IReadOnlyCollection<SearchWord> query)
    {
        var telling = query
            .Select(word => word.Text)
            .Where(word => !Bm25QueryReducer.IsStopWord(word))
            .ToHashSet();
        return telling.Count > 0 ? telling : query.Select(word => word.Text).ToHashSet();
    }

    public static int CountHeld(HashSet<string> words, string passage) =>
        In(passage).Select(word => word.Text).Where(words.Contains).Distinct().Count();
}
