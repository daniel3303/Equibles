using System.Globalization;
using System.Text;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Reads a query of plain words as the keyword index's query parser does. Whatever the parser gives
/// a meaning of its own (quotes, brackets, operators, a field name, an id) is its to read.
/// </summary>
internal static class PlainQuery
{
    private static readonly HashSet<string> Operators = ["AND", "OR", "NOT", "IN", "TO"];

    // The parser takes these names for a field of the index when a colon follows.
    private static readonly HashSet<string> Fields =
    [
        nameof(Chunk.Id),
        nameof(Chunk.Content),
        nameof(Chunk.DocumentType),
        nameof(Chunk.DocumentId),
        nameof(Chunk.Ticker),
        nameof(Chunk.ReportingDate),
        "ctid",
    ];

    // Signs the parser reads as part of a word, the second set only behind its first character.
    private const string Signs = ".,;?!%$#@=&_–—‘’“”…•§€£¥°×®™©";
    private const string InnerSigns = "-+/'";

    /// <summary>The words of the query, each spelling once; null when only the index can read it.</summary>
    public static List<TypedWord> Read(string query)
    {
        if (query == null || query.Length > ChunkRepository.MaxSearchTextLength)
            return null;

        var words = new List<TypedWord>();
        foreach (var typed in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Read as people mean them. The parser finds nothing for a lone "&", excludes the word
            // behind a lone "-" and takes "1A:" in "Item 1A: Risk Factors" for a field.
            if (typed is "&" or "-")
                continue;
            var text = typed.EndsWith(':') ? typed[..^1] : typed;

            if (
                Operators.Contains(text)
                || (text != typed && Fields.Contains(text))
                || !IsPlain(text)
                || Guid.TryParse(text, out _)
            )
                return null;
            var indexed = IndexWords.Of(text).ToList();
            if (indexed.Count == 0)
                return null;
            words.Add(new TypedWord(text, indexed));
        }
        return words.Count == 0 ? null : words.DistinctBy(word => word.Text).ToList();
    }

    private static bool IsPlain(string word)
    {
        var position = 0;
        foreach (var rune in word.EnumerateRunes())
        {
            // Letters, marks and numbers are the categories before the separators.
            var plain =
                Rune.GetUnicodeCategory(rune) < UnicodeCategory.SpaceSeparator
                || rune.IsBmp
                    && (
                        Signs.Contains((char)rune.Value)
                        || position > 0 && InnerSigns.Contains((char)rune.Value)
                    );
            if (!plain)
                return false;
            position++;
        }
        return true;
    }
}
